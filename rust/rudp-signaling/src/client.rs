//! Client di signaling: PROBE per i propri endpoint pubblici, pubblicazione degli annunci
//! (firmati, cifrati quando destinati a un singolo peer) e ricezione di quelli indirizzati a noi.

use crate::session::{MessageHandler, Session};
use rudp_core::signaling::envelope::{
    self, Announcement, EndpointCandidate, KIND_ANNOUNCE, KIND_REVOKE,
};
use rudp_core::signaling::messages::{self, SigMsg};
use rudp_core::signaling::ServerRef;
use rudp_core::{Connection, Event, Npub, Nsec};
use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Sender};
use std::sync::{Arc, Mutex, Weak};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const REFRESH_INTERVAL: Duration = Duration::from_secs(30);
pub const ANNOUNCE_TTL_MS: u64 = 90_000;
const MAX_SERVERS: usize = 3;
const PROBE_TIMEOUT: Duration = Duration::from_millis(1000);

pub type AnnouncementHook = Arc<dyn Fn(&Announcement) + Send + Sync>;
pub type PublishHook = Arc<dyn Fn(&[u8; 32], bool) + Send + Sync>;
pub type LogHook = Arc<dyn Fn(&str) + Send + Sync>;

#[derive(Clone)]
struct Link {
    server: ServerRef,
    conn: Connection,
}

#[derive(Default)]
struct ClientState {
    grants: HashSet<Npub>,
    send_counters: HashMap<String, u64>,
    seen_counters: HashMap<String, u64>,
    observed: Vec<String>,
}

struct ClientInner {
    session: Arc<Session>,
    nsec: Nsec,
    npub: Npub,
    servers: Vec<ServerRef>,
    publish_public: bool,
    state: Mutex<ClientState>,
    links: Mutex<Vec<Link>>,
    probe_waiters: Mutex<HashMap<u64, (u64, Sender<String>)>>,
    announce_hooks: Mutex<Vec<AnnouncementHook>>,
    publish_hooks: Mutex<Vec<PublishHook>>,
    log_hooks: Mutex<Vec<LogHook>>,
    stop: AtomicBool,
}

impl ClientInner {
    fn log(&self, message: impl Into<String>) {
        let message = message.into();
        for hook in self
            .log_hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .iter()
        {
            hook(&message);
        }
    }

    fn on_link_message(&self, conn: u64, kind: SigMsg, payload: &[u8]) {
        match kind {
            SigMsg::ProbeAck => {
                let Some(ack) = messages::parse_probe_ack(payload) else {
                    return;
                };
                let waiters = self.probe_waiters.lock().unwrap_or_else(|e| e.into_inner());
                if let Some((nonce, tx)) = waiters.get(&conn) {
                    if *nonce == ack.nonce {
                        let _ = tx.send(ack.endpoint.to_string());
                    }
                }
            }

            SigMsg::AnnounceAck => {
                let Some((id, ok, reason)) = messages::parse_announce_ack(payload) else {
                    return;
                };
                if !ok {
                    self.log(format!("annuncio rifiutato dal server (motivo {reason})"));
                }
                for hook in self
                    .publish_hooks
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .iter()
                {
                    hook(&id, ok);
                }
            }

            SigMsg::Deliver => {
                // Firma + cifratura + binding: se non si apre, non e' per noi o e' manomesso.
                let Some(announcement) = envelope::open(payload, &self.nsec) else {
                    self.log("annuncio ricevuto non valido (firma o cifratura)");
                    return;
                };
                if !self.accept_freshness(&announcement) {
                    self.log("annuncio scartato: replay o troppo vecchio");
                    return;
                }
                let hooks = self
                    .announce_hooks
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .clone();
                for hook in hooks {
                    hook(&announcement);
                }
            }

            _ => {}
        }
    }

    /// Timestamp entro TTL + contatore monotono per coppia (blocca replay e riordini).
    fn accept_freshness(&self, a: &Announcement) -> bool {
        let now = now_ms();
        if a.created_at_ms > now + 60_000 {
            return false;
        }
        if now.saturating_sub(a.created_at_ms) > ANNOUNCE_TTL_MS {
            return false;
        }

        let key = format!(
            "{}|{}",
            a.from,
            a.to.map(|t| t.to_string()).unwrap_or_else(|| "*".into())
        );
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(last) = state.seen_counters.get(&key) {
            if a.counter <= *last {
                return false;
            }
        }
        state.seen_counters.insert(key, a.counter);
        true
    }

    fn send_all(&self, frame: &[u8]) {
        let links = self.links.lock().unwrap_or_else(|e| e.into_inner()).clone();
        for link in links {
            if !link.conn.send(0, frame) {
                self.log(format!(
                    "invio signaling fallito verso {}",
                    link.server.endpoint
                ));
            }
        }
    }

    fn current_candidates(&self, mtu: usize) -> Vec<EndpointCandidate> {
        let mut out: Vec<EndpointCandidate> = self
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .observed
            .iter()
            .map(|ep| EndpointCandidate::new(ep.clone(), 1400, false))
            .collect();

        if let Some(ip) = rudp_core::endpoint::local_ipv4_hint() {
            let local = format!("{ip}:{}", self.session.port());
            if !out.iter().any(|c| c.endpoint == local) {
                out.push(EndpointCandidate::new(local, mtu as u16, true));
            }
        }
        out
    }

    fn announce(&self, to: Option<Npub>, kind: u8) {
        let key = to.map(|t| t.to_string()).unwrap_or_else(|| "*".to_string());
        let counter = {
            let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
            let counter = state.send_counters.get(&key).copied().unwrap_or(0) + 1;
            state.send_counters.insert(key, counter);
            counter
        };

        let mtu = self.session.endpoint().max_mtu();
        let candidates = if kind == KIND_REVOKE {
            Vec::new()
        } else {
            self.current_candidates(mtu)
        };

        let Some((env, _id)) = envelope::create(
            &self.nsec,
            to.as_ref(),
            kind,
            counter,
            &candidates,
            now_ms(),
        ) else {
            self.log("creazione envelope fallita");
            return;
        };
        self.send_all(&messages::announce(&env));
    }

    fn probe_all(&self) {
        let links = self.links.lock().unwrap_or_else(|e| e.into_inner()).clone();
        if links.is_empty() {
            return;
        }

        let (tx, rx) = mpsc::channel::<String>();
        for link in &links {
            let nonce = rand::random::<u64>();
            self.probe_waiters
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .insert(link.conn.id(), (nonce, tx.clone()));
            link.conn.send(0, &messages::probe(nonce));
        }

        let deadline = Instant::now() + PROBE_TIMEOUT;
        let mut observed: Vec<String> = Vec::new();
        while let Some(remaining) = deadline.checked_duration_since(Instant::now()) {
            match rx.recv_timeout(remaining) {
                Ok(ep) => {
                    if !observed.contains(&ep) {
                        observed.push(ep);
                    }
                }
                Err(_) => break,
            }
        }

        for link in &links {
            self.probe_waiters
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .remove(&link.conn.id());
        }
        self.state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .observed = observed;
    }
}

/// Client di signaling v2.
#[derive(Clone)]
pub struct SignalingClient {
    inner: Arc<ClientInner>,
    /// Il JoinHandle e' dentro un Arc: `SignalingClient` resta clonabile (i cloni condividono il
    /// thread di refresh, che e' uno solo).
    refresh: Arc<Mutex<Option<std::thread::JoinHandle<()>>>>,
}

impl SignalingClient {
    pub fn new(session: Arc<Session>, servers: Vec<ServerRef>, publish_public: bool) -> Self {
        let nsec = session.nsec();
        let npub = session.npub();
        let inner = Arc::new(ClientInner {
            session,
            nsec,
            npub,
            servers,
            publish_public,
            state: Mutex::new(ClientState::default()),
            links: Mutex::new(Vec::new()),
            probe_waiters: Mutex::new(HashMap::new()),
            announce_hooks: Mutex::new(Vec::new()),
            publish_hooks: Mutex::new(Vec::new()),
            log_hooks: Mutex::new(Vec::new()),
            stop: AtomicBool::new(false),
        });

        // Rimuove il link quando il server chiude la connessione.
        let weak = Arc::downgrade(&inner);
        inner.session.on_event(move |event| {
            let Event::Closed { conn, reason } = event else {
                return;
            };
            let (conn, reason) = (*conn, reason.clone());
            let Some(inner) = weak.upgrade() else {
                return;
            };
            let mut links = inner.links.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(pos) = links.iter().position(|l| l.conn.id() == conn) {
                let removed = links.remove(pos);
                drop(links);
                inner.log(format!(
                    "server {} disconnesso: {reason}",
                    removed.server.endpoint
                ));
            }
        });

        Self {
            inner,
            refresh: Arc::new(Mutex::new(None)),
        }
    }

    pub fn npub(&self) -> Npub {
        self.inner.npub
    }

    pub fn on_announcement<F>(&self, hook: F)
    where
        F: Fn(&Announcement) + Send + Sync + 'static,
    {
        self.inner
            .announce_hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    pub fn on_publish_result<F>(&self, hook: F)
    where
        F: Fn(&[u8; 32], bool) + Send + Sync + 'static,
    {
        self.inner
            .publish_hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    pub fn on_log<F>(&self, hook: F)
    where
        F: Fn(&str) + Send + Sync + 'static,
    {
        self.inner
            .log_hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    pub fn observed_endpoints(&self) -> Vec<String> {
        self.inner
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .observed
            .clone()
    }

    /// Connessione ai server, PROBE, prima pubblicazione e thread di refresh.
    pub fn start(&self) -> Result<(), String> {
        if self.inner.servers.is_empty() {
            return Err("nessun signaling server configurato".into());
        }
        if self.inner.servers.len() > MAX_SERVERS {
            return Err(format!("massimo {MAX_SERVERS} signaling server per peer"));
        }

        for server in self.inner.servers.clone() {
            self.connect_link(server)?;
        }

        self.inner.probe_all();
        self.publish_all();

        let weak: Weak<ClientInner> = Arc::downgrade(&self.inner);
        let handle = std::thread::Builder::new()
            .name("rudp-signaling-refresh".into())
            .spawn(move || {
                while let Some(inner) = weak.upgrade() {
                    let deadline = Instant::now() + REFRESH_INTERVAL;
                    while Instant::now() < deadline {
                        if inner.stop.load(Ordering::Relaxed) {
                            return;
                        }
                        std::thread::sleep(Duration::from_millis(100));
                    }
                    inner.probe_all();
                    inner.publish_all_now();
                }
            })
            .map_err(|e| e.to_string())?;
        *self.refresh.lock().unwrap_or_else(|e| e.into_inner()) = Some(handle);
        Ok(())
    }

    fn connect_link(&self, server: ServerRef) -> Result<(), String> {
        let conn = self
            .inner
            .session
            .connect(server.endpoint, Some(server.npub), Duration::from_secs(5))
            .map_err(|e| format!("connessione a {} fallita: {e}", server.endpoint))?;

        let weak: Weak<ClientInner> = Arc::downgrade(&self.inner);
        let handler: MessageHandler = Arc::new(move |conn, kind, payload| {
            if let Some(inner) = weak.upgrade() {
                inner.on_link_message(conn, kind, payload);
            }
        });
        self.inner.session.bind_link(conn.id(), handler);

        self.inner
            .links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Link {
                server: server.clone(),
                conn: conn.clone(),
            });

        // Recupera subito cio' che il server ha gia' per noi (pair) e gli annunci pubblici.
        conn.send(0, &messages::fetch(&[]));
        self.inner.log(format!("connesso a {}", server.endpoint));
        Ok(())
    }

    pub fn grant(&self, peer: Npub) {
        self.inner
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .grants
            .insert(peer);
        self.inner.announce(Some(peer), KIND_ANNOUNCE);
    }

    pub fn revoke(&self, peer: Npub) {
        self.inner
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .grants
            .remove(&peer);
        self.inner.announce(Some(peer), KIND_REVOKE);
    }

    pub fn publish_all(&self) {
        self.inner.publish_all_now();
    }

    /// Chiede al server gli annunci pubblici degli autori indicati (vuoto = tutti).
    pub fn request(&self, authors: &[Npub]) {
        self.inner.send_all(&messages::fetch(authors));
    }

    pub fn shut_down(&self) {
        self.inner.stop.store(true, Ordering::SeqCst);
        if let Some(handle) = self
            .refresh
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .take()
        {
            let _ = handle.join();
        }
        let links: Vec<Link> = {
            let mut links = self.inner.links.lock().unwrap_or_else(|e| e.into_inner());
            links.drain(..).collect()
        };
        for link in links {
            self.inner.session.unbind_link(link.conn.id());
            link.conn.close("signaling client stopped");
        }
    }
}

impl ClientInner {
    fn publish_all_now(&self) {
        if self.publish_public {
            self.announce(None, KIND_ANNOUNCE);
        }
        let grants: Vec<Npub> = self
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .grants
            .iter()
            .copied()
            .collect();
        for grant in grants {
            self.announce(Some(grant), KIND_ANNOUNCE);
        }
    }
}

pub fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}
