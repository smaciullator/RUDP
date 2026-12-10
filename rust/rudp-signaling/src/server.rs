//! Signaling server v2: autentica i peer con l'handshake, tiene una inbox di envelope firmati
//! (cifrati al destinatario) e federa solo con i server in whitelist.
//!
//! Il server **non puo' leggere ne' alterare gli endpoint**: verifica la firma dell'autore e inoltra.
//! La mesh di federazione e' completa (ogni server elenca tutti gli altri), quindi un envelope
//! arriva a tutti i server con un solo hop.

use crate::session::{MessageHandler, Session, SessionConfig};
use rudp_core::signaling::envelope::{self, EnvelopeHeader, KIND_REVOKE};
use rudp_core::signaling::messages::{self, SigMsg};
use rudp_core::signaling::ServerRef;
use rudp_core::{Connection, Event, Npub, Nsec};
use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, Weak};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

pub const ENVELOPE_TTL: Duration = Duration::from_secs(90);
pub const MAX_ENVELOPES_PER_RECIPIENT: usize = 128;
pub const MAX_FETCH_RESULTS: usize = 32;
const ANNOUNCE_BUDGET: u32 = 8;
const ANNOUNCE_WINDOW: Duration = Duration::from_secs(10);
const SWEEP_INTERVAL: Duration = Duration::from_secs(10);
const FEDERATION_RETRY: Duration = Duration::from_secs(1);

pub type LogHook = Arc<dyn Fn(&str) + Send + Sync>;

#[derive(Debug, Clone)]
pub struct ServerConfig {
    pub bind_addr: SocketAddr,
    pub nsec: Option<Nsec>,
    /// Server con cui federare: full mesh, ognuno elenca tutti gli altri.
    pub federation: Vec<ServerRef>,
    pub max_mtu: usize,
}

impl ServerConfig {
    pub fn new(port: u16) -> Self {
        Self {
            bind_addr: SocketAddr::from(([0, 0, 0, 0], port)),
            nsec: None,
            federation: Vec::new(),
            max_mtu: 9000,
        }
    }
}

struct InboxEntry {
    envelope: Vec<u8>,
    from: Npub,
    to: Option<Npub>,
    is_public: bool,
    kind: u8,
    created_at_ms: u64,
    expires_at: Instant,
}

struct Ctx {
    npub: Npub,
    federation: bool,
}

pub(crate) struct ServerState {
    npub: Npub,
    whitelist: Mutex<HashMap<Npub, ServerRef>>,
    conns: Mutex<HashMap<u64, (Connection, Ctx)>>,
    peers: Mutex<HashMap<Npub, Connection>>,
    federation_links: Mutex<HashMap<Npub, Connection>>,
    inbox: Mutex<HashMap<String, InboxEntry>>,
    budget: Mutex<HashMap<Npub, (Instant, u32)>>,
    log_hooks: Mutex<Vec<LogHook>>,
}

impl ServerState {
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

    fn register(self: &Arc<Self>, session: &Session, conn: Connection) {
        let Some(npub) = conn.remote_npub() else {
            return;
        };
        let federation = self
            .whitelist
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .contains_key(&npub);

        self.conns
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(conn.id(), (conn.clone(), Ctx { npub, federation }));

        if federation {
            self.federation_links
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .insert(npub, conn.clone());
        } else {
            self.peers
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .insert(npub, conn.clone());
        }

        let weak: Weak<ServerState> = Arc::downgrade(self);
        let handler: MessageHandler = Arc::new(move |conn, kind, payload| {
            if let Some(state) = weak.upgrade() {
                state.handle(conn, kind, payload);
            }
        });
        session.bind_link(conn.id(), handler);

        self.log(format!(
            "{} {:.12}.. connesso da {}",
            if federation { "federazione" } else { "peer" },
            npub.to_string(),
            conn.remote_addr()
        ));

        if federation {
            self.flush_inbox_to(&conn);
        }
    }

    fn unregister(&self, conn: u64) {
        let removed = self
            .conns
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .remove(&conn);
        if let Some((_, ctx)) = removed {
            if ctx.federation {
                self.federation_links
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .remove(&ctx.npub);
            } else {
                self.peers
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .remove(&ctx.npub);
            }
            self.log(format!("{:.12}.. disconnesso", ctx.npub.to_string()));
        }
    }

    fn flush_inbox_to(&self, fed: &Connection) {
        let now = Instant::now();
        let pending: Vec<Vec<u8>> = self
            .inbox
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .values()
            .filter(|e| e.expires_at >= now)
            .map(|e| e.envelope.clone())
            .collect();
        for env in pending {
            fed.send(0, &messages::fwd(&env));
        }
    }

    fn handle(&self, conn_id: u64, kind: SigMsg, payload: &[u8]) {
        let Some((conn, npub, federation)) = self
            .conns
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(&conn_id)
            .map(|(c, ctx)| (c.clone(), ctx.npub, ctx.federation))
        else {
            return;
        };

        match kind {
            SigMsg::Probe => {
                let Some(nonce) = payload
                    .get(..8)
                    .and_then(|b| b.try_into().ok())
                    .map(u64::from_le_bytes)
                else {
                    return;
                };
                let ep = conn.remote_addr().to_string();
                conn.send(
                    0,
                    &messages::probe_ack(nonce, &ep, ENVELOPE_TTL.as_secs() as u16),
                );
            }

            SigMsg::Announce => {
                if payload.len() > envelope::MAX_SIZE {
                    return;
                }
                let id = rudp_core::keys::sha256(payload);
                let Some(header) = envelope::verify_author(payload) else {
                    conn.send(0, &messages::announce_ack(&id, false, 1));
                    self.log(format!(
                        "annuncio rifiutato: firma non valida (da {:.12}..)",
                        npub.to_string()
                    ));
                    return;
                };
                // Autore != sessione: un client non puo' caricare envelope di altri.
                if header.from != npub.to_bytes() {
                    conn.send(0, &messages::announce_ack(&id, false, 3));
                    return;
                }
                if !self.rate_limit(npub) {
                    conn.send(0, &messages::announce_ack(&id, false, 2));
                    return;
                }
                self.store(&header, payload, !federation);
                conn.send(0, &messages::announce_ack(&id, true, 0));
            }

            SigMsg::Fwd => {
                if !federation || payload.len() > envelope::MAX_SIZE {
                    return;
                }
                let Some(header) = envelope::verify_author(payload) else {
                    self.log(format!(
                        "FWD rifiutato: firma non valida da {:.12}..",
                        npub.to_string()
                    ));
                    return;
                };
                self.store(&header, payload, false); // un solo hop: la mesh e' completa
            }

            SigMsg::Fetch => {
                let authors = messages::parse_fetch(payload).unwrap_or_default();
                let now = Instant::now();
                let results: Vec<Vec<u8>> = {
                    let inbox = self.inbox.lock().unwrap_or_else(|e| e.into_inner());
                    inbox
                        .values()
                        .filter(|e| e.expires_at >= now)
                        .filter(|e| {
                            let mine = !e.is_public && e.to == Some(npub);
                            let public_wanted =
                                e.is_public && (authors.is_empty() || authors.contains(&e.from));
                            mine || public_wanted
                        })
                        .take(MAX_FETCH_RESULTS)
                        .map(|e| e.envelope.clone())
                        .collect()
                };
                for env in results {
                    conn.send(0, &messages::deliver(&env));
                }
            }

            _ => {}
        }
    }

    fn store(&self, header: &EnvelopeHeader, payload: &[u8], forward: bool) {
        let Some(from) = header.from_npub() else {
            return;
        };
        let to = if header.is_public() {
            None
        } else {
            Npub::from_bytes(&header.to).ok()
        };
        if !header.is_public() && to.is_none() {
            return; // destinatario non valido: non si immagazzina nulla
        }
        let key = match to {
            Some(t) => format!("{from}|{t}"),
            None => format!("{from}|*"),
        };

        {
            let mut inbox = self.inbox.lock().unwrap_or_else(|e| e.into_inner());
            if header.kind == KIND_REVOKE {
                inbox.remove(&key);
            } else {
                inbox.insert(
                    key,
                    InboxEntry {
                        envelope: payload.to_vec(),
                        from,
                        to,
                        is_public: header.is_public(),
                        kind: header.kind,
                        created_at_ms: header.created_at_ms,
                        expires_at: Instant::now() + ENVELOPE_TTL,
                    },
                );
                let count = inbox.values().filter(|e| e.to == to).count();
                if count > MAX_ENVELOPES_PER_RECIPIENT {
                    evict_oldest(&mut inbox, to);
                }
            }
        }

        // Consegna immediata al destinatario se connesso.
        if let Some(target) = to {
            let peer = self
                .peers
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .get(&target)
                .cloned();
            if let Some(peer) = peer {
                peer.send(0, &messages::deliver(payload));
            }
        }

        if !forward {
            return;
        }
        let links: Vec<Connection> = self
            .federation_links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .values()
            .cloned()
            .collect();
        for fed in links {
            fed.send(0, &messages::fwd(payload));
        }
    }

    fn rate_limit(&self, npub: Npub) -> bool {
        let now = Instant::now();
        let mut budget = self.budget.lock().unwrap_or_else(|e| e.into_inner());
        match budget.get_mut(&npub) {
            Some((start, count)) if now.duration_since(*start) <= ANNOUNCE_WINDOW => {
                if *count >= ANNOUNCE_BUDGET {
                    return false;
                }
                *count += 1;
                true
            }
            _ => {
                budget.insert(npub, (now, 1));
                true
            }
        }
    }

    fn inbox_len(&self) -> usize {
        self.inbox.lock().unwrap_or_else(|e| e.into_inner()).len()
    }

    fn debug_inbox(&self) -> String {
        let inbox = self.inbox.lock().unwrap_or_else(|e| e.into_inner());
        inbox
            .values()
            .map(|e| {
                format!(
                    "{:.8}>{}:k{}",
                    e.from.to_string(),
                    e.to.map(|t| t.to_string()).unwrap_or_else(|| "pub".into()),
                    e.kind
                )
            })
            .collect::<Vec<_>>()
            .join(" ")
    }
}

fn evict_oldest(inbox: &mut HashMap<String, InboxEntry>, recipient: Option<Npub>) {
    let oldest = inbox
        .iter()
        .filter(|(_, e)| e.to == recipient)
        .min_by_key(|(_, e)| e.created_at_ms)
        .map(|(k, _)| k.clone());
    if let Some(key) = oldest {
        inbox.remove(&key);
    }
}

/// Signaling server v2 avviato.
pub struct SignalingServerHost {
    session: Arc<Session>,
    state: Arc<ServerState>,
    stop: Arc<AtomicBool>,
    threads: Mutex<Vec<JoinHandle<()>>>,
}

impl SignalingServerHost {
    pub fn start(cfg: ServerConfig) -> Result<Self, String> {
        let mut session_cfg = SessionConfig::new(cfg.bind_addr.port());
        session_cfg.bind_addr = cfg.bind_addr;
        session_cfg.nsec = cfg.nsec;
        session_cfg.max_mtu = cfg.max_mtu;

        let session = Arc::new(Session::new(session_cfg).map_err(|e| e.to_string())?);
        let nsec = session.nsec();
        let npub = session.npub();

        let mut whitelist = HashMap::new();
        for server in cfg.federation {
            if server.npub != npub {
                whitelist.insert(server.npub, server);
            }
        }

        let _ = nsec;
        let state = Arc::new(ServerState {
            npub,
            whitelist: Mutex::new(whitelist),
            conns: Mutex::new(HashMap::new()),
            peers: Mutex::new(HashMap::new()),
            federation_links: Mutex::new(HashMap::new()),
            inbox: Mutex::new(HashMap::new()),
            budget: Mutex::new(HashMap::new()),
            log_hooks: Mutex::new(Vec::new()),
        });

        // Connessioni in ingresso e chiusure: il server le consuma tutte, niente canale applicativo.
        let weak_state = Arc::downgrade(&state);
        let weak_session = Arc::downgrade(&session);
        session.on_event(move |event| {
            let (Some(state), Some(session)) = (weak_state.upgrade(), weak_session.upgrade())
            else {
                return;
            };
            match event {
                Event::Connected(conn) => state.register(&session, conn.clone()),
                Event::Closed { conn, reason } => {
                    state.log(format!("connessione {conn:#x} chiusa: {reason}"));
                    state.unregister(*conn);
                }
                _ => {}
            }
        });

        let stop = Arc::new(AtomicBool::new(false));
        let mut threads = Vec::new();

        // Heartbeat della federazione.
        {
            let state = Arc::clone(&state);
            let session = Arc::clone(&session);
            let stop = Arc::clone(&stop);
            threads.push(
                std::thread::Builder::new()
                    .name("rudp-fed".into())
                    .spawn(move || federation_loop(state, session, stop))
                    .map_err(|e| e.to_string())?,
            );
        }

        // Pulizia dell'inbox.
        {
            let state = Arc::clone(&state);
            let stop = Arc::clone(&stop);
            threads.push(
                std::thread::Builder::new()
                    .name("rudp-sweep".into())
                    .spawn(move || {
                        while !stop.load(Ordering::Relaxed) {
                            std::thread::sleep(SWEEP_INTERVAL);
                            let now = Instant::now();
                            let mut inbox = state.inbox.lock().unwrap_or_else(|e| e.into_inner());
                            inbox.retain(|_, e| e.expires_at >= now);
                        }
                    })
                    .map_err(|e| e.to_string())?,
            );
        }

        state.log(format!(
            "signaling server su {}, npub {:.12}..., whitelist {}",
            session
                .local_addr()
                .map(|a| a.to_string())
                .unwrap_or_default(),
            npub.to_string(),
            state
                .whitelist
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .len()
        ));

        Ok(Self {
            session,
            state,
            stop,
            threads: Mutex::new(threads),
        })
    }

    pub fn npub(&self) -> Npub {
        self.state.npub
    }

    pub fn port(&self) -> u16 {
        self.session.port()
    }

    pub fn inbox_count(&self) -> usize {
        self.state.inbox_len()
    }

    pub fn peer_count(&self) -> usize {
        self.state
            .peers
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .len()
    }

    pub fn federation_link_count(&self) -> usize {
        self.state
            .federation_links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .len()
    }

    pub fn debug_inbox(&self) -> String {
        self.state.debug_inbox()
    }

    /// Aggiunge un federato dopo l'avvio (utile quando i server si scoprono a vicenda).
    pub fn add_federation(&self, server: ServerRef) {
        if server.npub == self.state.npub {
            return;
        }
        self.state
            .whitelist
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(server.npub, server);
    }

    pub fn on_log<F>(&self, hook: F)
    where
        F: Fn(&str) + Send + Sync + 'static,
    {
        self.state
            .log_hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    pub fn shutdown(&self) {
        self.stop.store(true, Ordering::SeqCst);
        self.session.shutdown();
        let threads: Vec<JoinHandle<()>> = {
            let mut guard = self.threads.lock().unwrap_or_else(|e| e.into_inner());
            guard.drain(..).collect()
        };
        for t in threads {
            let _ = t.join();
        }
    }
}

impl Drop for SignalingServerHost {
    fn drop(&mut self) {
        self.shutdown();
    }
}

/// La mesh e' completa: apre la connessione solo il server con npub lessicograficamente minore,
/// cosi' non si creano due link per la stessa coppia.
fn federation_loop(state: Arc<ServerState>, session: Arc<Session>, stop: Arc<AtomicBool>) {
    while !stop.load(Ordering::Relaxed) {
        let peers: Vec<(Npub, ServerRef)> = state
            .whitelist
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .iter()
            .map(|(k, v)| (*k, v.clone()))
            .collect();
        for (peer_npub, server) in peers {
            if stop.load(Ordering::Relaxed) {
                return;
            }
            if state
                .federation_links
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .contains_key(&peer_npub)
            {
                continue;
            }
            // La apre il minore: se il nostro npub e' >= del loro restiamo in attesa.
            if state.npub.to_bytes() >= peer_npub.to_bytes() {
                continue;
            }

            match session.connect(server.endpoint, Some(peer_npub), Duration::from_secs(3)) {
                Ok(conn) => {
                    state.register(&session, conn);
                    state.log(format!("federazione stabilita con {}", server.endpoint));
                }
                Err(_) => {
                    // riprova al giro successivo
                }
            }
        }

        let deadline = Instant::now() + FEDERATION_RETRY;
        while Instant::now() < deadline {
            if stop.load(Ordering::Relaxed) {
                return;
            }
            std::thread::sleep(Duration::from_millis(100));
        }
    }
}
