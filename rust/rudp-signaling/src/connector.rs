//! Connettore peer: "conosco l'npub di B" -> "sono connesso a B".
//!
//! 1. recupera (o attende) l'annuncio di B;
//! 2. pubblica il proprio annuncio verso B, cosi' anche B apre il proprio NAT;
//! 3. fora su tutti i candidati con PUNCH, ripetuto ogni 300 ms per 6 s;
//! 4. tenta l'handshake in sequenza sui candidati (con predizione delle porte per i NAT simmetrici);
//! 5. tiene la prima connessione e risolve le connessioni simultanee con l'id minore.

use crate::client::SignalingClient;
use crate::session::Session;
use rudp_core::nat::expand_candidates;
use rudp_core::signaling::envelope::EndpointCandidate;
use rudp_core::{Connection, Event, Npub};
use std::collections::{HashMap, HashSet};
use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, Weak};
use std::time::{Duration, Instant};

pub const PUNCH_INTERVAL: Duration = Duration::from_millis(300);
pub const PUNCH_WINDOW: Duration = Duration::from_secs(6);
pub const ANNOUNCE_WAIT: Duration = Duration::from_millis(2500);
const PER_CANDIDATE_TIMEOUT: Duration = Duration::from_millis(1500);

pub type ConnectionHook = Arc<dyn Fn(&Connection) + Send + Sync>;
pub type LogHook = Arc<dyn Fn(&str) + Send + Sync>;

#[derive(Debug, Clone)]
pub struct KnownPeer {
    pub npub: Npub,
    pub candidates: Vec<EndpointCandidate>,
    pub counter: u64,
    pub updated_at_ms: u64,
}

pub struct PeerConnector {
    session: Arc<Session>,
    client: SignalingClient,
    peers: Mutex<HashMap<Npub, Connection>>,
    known: Mutex<HashMap<Npub, KnownPeer>>,
    punching: Mutex<HashSet<Npub>>,
    established: Mutex<Vec<ConnectionHook>>,
    logs: Mutex<Vec<LogHook>>,
}

impl PeerConnector {
    /// Registra gli hook su annunci e connessioni in ingresso.
    pub fn new(session: Arc<Session>, client: SignalingClient) -> Arc<Self> {
        let connector = Arc::new(Self {
            session,
            client: client.clone(),
            peers: Mutex::new(HashMap::new()),
            known: Mutex::new(HashMap::new()),
            punching: Mutex::new(HashSet::new()),
            established: Mutex::new(Vec::new()),
            logs: Mutex::new(Vec::new()),
        });

        let weak: Weak<PeerConnector> = Arc::downgrade(&connector);
        client.on_announcement(move |announcement| {
            if let Some(this) = weak.upgrade() {
                this.on_announcement(announcement);
            }
        });

        let weak: Weak<PeerConnector> = Arc::downgrade(&connector);
        connector.session.on_event(move |event| {
            if let Event::Connected(conn) = event {
                if let Some(this) = weak.upgrade() {
                    this.on_incoming(conn);
                }
            }
        });

        connector
    }

    fn log(&self, message: impl Into<String>) {
        let message = message.into();
        for hook in self.logs.lock().unwrap_or_else(|e| e.into_inner()).iter() {
            hook(&message);
        }
    }

    pub fn on_log<F>(&self, hook: F)
    where
        F: Fn(&str) + Send + Sync + 'static,
    {
        self.logs
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    pub fn on_connection_established<F>(&self, hook: F)
    where
        F: Fn(&Connection) + Send + Sync + 'static,
    {
        self.established
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    fn fire_established(&self, conn: &Connection) {
        let hooks = self
            .established
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        for hook in hooks {
            hook(conn);
        }
    }

    pub fn connections(&self) -> Vec<Connection> {
        self.peers
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .values()
            .cloned()
            .collect()
    }

    pub fn known_peers(&self) -> Vec<KnownPeer> {
        self.known
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .values()
            .cloned()
            .collect()
    }

    pub fn get(&self, npub: Npub) -> Option<Connection> {
        self.peers
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(&npub)
            .filter(|c| c.established())
            .cloned()
    }

    // ------------------------------------------------------------ annunci

    fn on_announcement(self: &Arc<Self>, a: &rudp_core::signaling::envelope::Announcement) {
        if a.revoked {
            self.known
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .remove(&a.from);
            return;
        }

        {
            let mut known = self.known.lock().unwrap_or_else(|e| e.into_inner());
            match known.get_mut(&a.from) {
                Some(existing) => {
                    if a.counter > existing.counter {
                        existing.candidates = a.endpoints.clone();
                        existing.counter = a.counter;
                        existing.updated_at_ms = a.created_at_ms;
                    }
                }
                None => {
                    known.insert(
                        a.from,
                        KnownPeer {
                            npub: a.from,
                            candidates: a.endpoints.clone(),
                            counter: a.counter,
                            updated_at_ms: a.created_at_ms,
                        },
                    );
                }
            }
        }

        // Solo un annuncio *pair* rivolto a me significa "voglio che ti connetta": un annuncio
        // pubblico non deve poterci far mandare pacchetti verso indirizzi arbitrari.
        let mine = self.session.npub();
        if a.to == Some(mine) && !a.endpoints.is_empty() {
            self.start_punch_window(a.from, &a.endpoints);
        }
    }

    fn start_punch_window(self: &Arc<Self>, peer: Npub, candidates: &[EndpointCandidate]) {
        if !self
            .punching
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(peer)
        {
            return;
        }

        let targets: Vec<SocketAddr> = candidates
            .iter()
            .filter_map(|c| parse_socket(c.endpoint.as_str()))
            .collect();

        let this = Arc::clone(self);
        std::thread::spawn(move || {
            let deadline = Instant::now() + PUNCH_WINDOW;
            while Instant::now() < deadline {
                for target in &targets {
                    this.session.send_punch(*target);
                }
                std::thread::sleep(PUNCH_INTERVAL);
            }
            this.punching
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .remove(&peer);
        });
    }

    // ------------------------------------------------------------ in ingresso

    fn on_incoming(&self, conn: &Connection) {
        if self.session.is_link(conn.id()) {
            return; // connessione di servizio (signaling): non e' un peer
        }
        let Some(npub) = conn.remote_npub() else {
            return;
        };

        {
            let mut peers = self.peers.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(existing) = peers.get(&npub) {
                if existing.established() && existing.id() != conn.id() {
                    // Connessione simultanea dai due lati: entrambi tengono l'id minore.
                    if existing.id() < conn.id() {
                        drop(peers);
                        conn.close_silent("duplicate connection");
                        self.log(format!(
                            "doppia connessione con {npub}: tengo quella esistente"
                        ));
                        return;
                    }
                    let replaced = existing.clone();
                    peers.insert(npub, conn.clone());
                    drop(peers);
                    replaced.close_silent("replaced by lower conn id");
                    self.log(format!("doppia connessione con {npub}: tengo l'id minore"));
                    self.fire_established(conn);
                    return;
                }
            }
            peers.insert(npub, conn.clone());
        }

        self.log(format!(
            "peer connesso (in ingresso): {} da {}",
            short(npub),
            conn.remote_addr()
        ));
        self.fire_established(conn);
    }

    // ------------------------------------------------------------ in uscita

    /// Bloccante: ritorna la connessione stabilita o l'errore finale.
    pub fn connect(&self, peer: Npub, timeout: Duration) -> Result<Connection, String> {
        if let Some(existing) = self.get(peer) {
            return Ok(existing);
        }

        let started = Instant::now();
        let mut candidates = self
            .known
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(&peer)
            .map(|p| p.candidates.clone())
            .unwrap_or_default();

        if candidates.is_empty() {
            self.client.request(&[peer]);
            let deadline = Instant::now() + ANNOUNCE_WAIT;
            while Instant::now() < deadline {
                candidates = self
                    .known
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .get(&peer)
                    .map(|p| p.candidates.clone())
                    .unwrap_or_default();
                if !candidates.is_empty() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(100));
            }
        }

        if candidates.is_empty() {
            return Err(format!("nessun annuncio valido per {}", short(peer)));
        }

        // Dico al peer che voglio connettermi: lui aprira' il proprio NAT verso di me.
        self.client.grant(peer);

        let targets = expand_candidates(
            &candidates
                .iter()
                .filter_map(|c| parse_socket(c.endpoint.as_str()))
                .collect::<Vec<_>>(),
        );
        self.log(format!(
            "connessione a {} su {} candidati",
            short(peer),
            targets.len()
        ));

        let punch_stop = Arc::new(AtomicBool::new(false));
        let punch = {
            let stop = Arc::clone(&punch_stop);
            let session = Arc::clone(&self.session);
            let targets = targets.clone();
            std::thread::spawn(move || {
                while !stop.load(Ordering::Relaxed) {
                    for target in &targets {
                        session.send_punch(*target);
                    }
                    std::thread::sleep(PUNCH_INTERVAL);
                }
            })
        };

        let mut last_error = String::new();
        for target in targets {
            let remaining = timeout.saturating_sub(started.elapsed());
            if remaining <= Duration::from_millis(200) {
                break;
            }
            let per_attempt = remaining.min(PER_CANDIDATE_TIMEOUT);

            match self.session.connect(target, Some(peer), per_attempt) {
                Ok(conn) => {
                    punch_stop.store(true, Ordering::SeqCst);
                    let _ = punch.join();

                    self.peers
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .insert(peer, conn.clone());
                    self.log(format!(
                        "connesso a {} via {target} in {} ms",
                        short(peer),
                        started.elapsed().as_millis()
                    ));
                    self.fire_established(&conn);
                    return Ok(conn);
                }
                Err(e) => {
                    last_error = e;
                    self.log(format!("candidato {target} non risponde: {last_error}"));
                }
            }
        }

        punch_stop.store(true, Ordering::SeqCst);
        let _ = punch.join();

        Err(format!(
            "impossibile connettersi a {} (ultimo: {})",
            short(peer),
            if last_error.is_empty() {
                "nessun candidato"
            } else {
                last_error.as_str()
            }
        ))
    }
}

/// `ip:porta` -> SocketAddr (IPv4 numerico, come nel signaling).
pub fn parse_socket(text: &str) -> Option<SocketAddr> {
    let idx = text.rfind(':')?;
    if idx == 0 || idx == text.len() - 1 {
        return None;
    }
    let ip: std::net::Ipv4Addr = text[..idx].parse().ok()?;
    let port: u16 = text[idx + 1..].parse().ok()?;
    if port == 0 {
        return None;
    }
    Some(SocketAddr::from((ip, port)))
}

fn short(npub: Npub) -> String {
    let s = npub.to_string();
    s.chars().take(12).collect()
}
