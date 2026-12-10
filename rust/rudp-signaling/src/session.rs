//! Endpoint condiviso: un solo socket UDP per signaling, punch e traffico peer.
//!
//! Condividere il socket non e' un dettaglio: il PROBE restituisce l'endpoint pubblico **di quel
//! socket** e i PUNCH escono dallo stesso mapping NAT, altrimenti si aprirebbe una porta diversa da
//! quella annunciata.
//!
//! La libreria core consegna gli eventi su un canale; qui un thread dispatcher li smista:
//! - stream 0 di una connessione registrata come "link di signaling" -> handler del link;
//! - tutto il resto -> canale applicativo e agli hook (`on_event`).

use rudp_core::signaling::messages::{SigFramer, SigMsg};
use rudp_core::{Connection, Endpoint, EndpointConfig, Event, Npub, Nsec};
use std::collections::HashMap;
use std::io;
use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;

/// Handler dei messaggi di signaling di un link (conn gia' autenticata).
pub type MessageHandler = Arc<dyn Fn(u64, SigMsg, &[u8]) + Send + Sync>;
/// Hook sugli eventi del trasporto (per server host, connettore, diagnostica).
pub type EventHook = Arc<dyn Fn(&Event) + Send + Sync>;

#[derive(Debug, Clone)]
pub struct SessionConfig {
    pub bind_addr: SocketAddr,
    pub nsec: Option<Nsec>,
    pub max_mtu: usize,
    pub download_dir: Option<PathBuf>,
}

impl Default for SessionConfig {
    fn default() -> Self {
        Self {
            bind_addr: SocketAddr::from(([0, 0, 0, 0], 0)),
            nsec: None,
            max_mtu: 9000,
            download_dir: None,
        }
    }
}

impl SessionConfig {
    pub fn new(port: u16) -> Self {
        Self {
            bind_addr: SocketAddr::from(([0, 0, 0, 0], port)),
            ..Default::default()
        }
    }

    pub fn with_nsec(mut self, nsec: Nsec) -> Self {
        self.nsec = Some(nsec);
        self
    }
}

struct LinkState {
    handler: MessageHandler,
    framer: SigFramer,
}

pub(crate) struct SessionInner {
    endpoint: Arc<Endpoint>,
    nsec: Nsec,
    app_tx: Mutex<Option<Sender<Event>>>,
    links: Mutex<HashMap<u64, LinkState>>,
    hooks: Mutex<Vec<EventHook>>,
    stop: AtomicBool,
}

impl SessionInner {
    fn dispatch(&self, rx: &Receiver<Event>) {
        loop {
            if self.stop.load(Ordering::Relaxed) {
                return;
            }
            match rx.recv_timeout(Duration::from_millis(200)) {
                Ok(event) => self.route(event),
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => return,
            }
        }
    }

    fn route(&self, event: Event) {
        // Gli hook girano PRIMA dell'inoltro: un hook puo' registrare il link della connessione
        // (server host) e allora l'evento non va all'applicazione come "peer".
        let hooks = self.hooks.lock().unwrap_or_else(|e| e.into_inner()).clone();
        for hook in &hooks {
            hook(&event);
        }

        match &event {
            Event::Data(d) if d.stream == 0 => {
                if self.handle_link_data(d.conn, &d.data) {
                    return;
                }
            }
            Event::Connected(conn) => {
                if self.is_link(conn.id()) {
                    return; // connessione di servizio: l'app non la vede come peer
                }
            }
            Event::Closed { conn, .. } => {
                self.links
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .remove(conn);
            }
            _ => {}
        }

        if let Some(tx) = self
            .app_tx
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .as_ref()
        {
            let _ = tx.send(event);
        }
    }

    /// Alimenta il framer del link e invoca il handler per ogni messaggio completo.
    fn handle_link_data(&self, conn: u64, data: &[u8]) -> bool {
        let mut messages: Vec<(SigMsg, Vec<u8>)> = Vec::new();
        let handler;
        {
            let mut links = self.links.lock().unwrap_or_else(|e| e.into_inner());
            let Some(link) = links.get_mut(&conn) else {
                return false;
            };
            link.framer.append(data);
            // Bounded: un peer che allaga lo stream 0 non deve far crescere la memoria all'infinito.
            let mut budget = 64;
            while let Some((kind, payload)) = link.framer.try_read() {
                messages.push((kind, payload));
                budget -= 1;
                if budget == 0 {
                    break;
                }
            }
            handler = Arc::clone(&link.handler);
        }
        for (kind, payload) in messages {
            handler(conn, kind, &payload);
        }
        true
    }

    fn is_link(&self, conn: u64) -> bool {
        self.links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .contains_key(&conn)
    }
}

/// Endpoint + dispatcher, condivisibile fra signaling, connettore e applicazione.
pub struct Session {
    inner: Arc<SessionInner>,
    dispatcher: Mutex<Option<JoinHandle<()>>>,
}

impl Session {
    pub fn new(cfg: SessionConfig) -> io::Result<Self> {
        let mut endpoint_cfg = EndpointConfig::new(cfg.bind_addr.port());
        endpoint_cfg.bind_addr = cfg.bind_addr;
        endpoint_cfg.nsec = cfg.nsec;
        endpoint_cfg.max_mtu = cfg.max_mtu;
        endpoint_cfg.download_dir = cfg.download_dir;

        let endpoint = Endpoint::bind(endpoint_cfg)?;
        let rx = endpoint.start()?;
        let nsec = endpoint.nsec();

        let app_tx = Mutex::new(None);
        let inner = Arc::new(SessionInner {
            endpoint: Arc::new(endpoint),
            nsec,
            app_tx,
            links: Mutex::new(HashMap::new()),
            hooks: Mutex::new(Vec::new()),
            stop: AtomicBool::new(false),
        });

        let me = Arc::clone(&inner);
        let handle = std::thread::Builder::new()
            .name("rudp-session".into())
            .spawn(move || me.dispatch(&rx))?;

        Ok(Self {
            inner,
            dispatcher: Mutex::new(Some(handle)),
        })
    }

    pub fn endpoint(&self) -> Arc<Endpoint> {
        Arc::clone(&self.inner.endpoint)
    }

    pub fn npub(&self) -> Npub {
        self.inner.endpoint.npub()
    }

    pub fn nsec(&self) -> Nsec {
        self.inner.nsec.clone()
    }

    pub fn local_addr(&self) -> io::Result<SocketAddr> {
        self.inner.endpoint.local_addr()
    }

    pub fn port(&self) -> u16 {
        self.local_addr().map(|a| a.port()).unwrap_or(0)
    }

    /// Canale applicativo: `mpsc` ha un solo consumatore, quindi va preso una volta sola.
    /// Se nessuno lo prende gli eventi vengono scartati (il server host non ne ha bisogno).
    pub fn events(&self) -> Option<Receiver<Event>> {
        let mut slot = self.inner.app_tx.lock().unwrap_or_else(|e| e.into_inner());
        if slot.is_some() {
            return None;
        }
        let (tx, rx) = mpsc::channel();
        *slot = Some(tx);
        Some(rx)
    }

    pub fn on_event<F>(&self, hook: F)
    where
        F: Fn(&Event) + Send + Sync + 'static,
    {
        self.inner
            .hooks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(Arc::new(hook));
    }

    /// Registra lo stream 0 di una connessione come link di signaling.
    pub fn bind_link(&self, conn_id: u64, handler: MessageHandler) {
        self.inner
            .links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .entry(conn_id)
            .or_insert_with(|| LinkState {
                handler,
                framer: SigFramer::new(),
            });
    }

    pub fn unbind_link(&self, conn_id: u64) {
        self.inner
            .links
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .remove(&conn_id);
    }

    pub fn is_link(&self, conn_id: u64) -> bool {
        self.inner.is_link(conn_id)
    }

    /// Filtro valutato PRIMA dell'handshake: un peer non in whitelist non entra nemmeno.
    pub fn set_peer_accept_filter<F>(&self, filter: F)
    where
        F: Fn(&Npub) -> bool + Send + Sync + 'static,
    {
        self.inner.endpoint.set_peer_accept_filter(Arc::new(filter));
    }

    pub fn send_punch(&self, to: SocketAddr) {
        self.inner.endpoint.send_punch(to);
    }

    pub fn connect(
        &self,
        addr: SocketAddr,
        expected: Option<Npub>,
        timeout: Duration,
    ) -> Result<Connection, String> {
        self.inner.endpoint.connect(addr, expected, timeout)
    }

    pub fn shutdown(&self) {
        self.inner.stop.store(true, Ordering::SeqCst);
        self.inner.endpoint.shutdown();
        if let Some(handle) = self
            .dispatcher
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .take()
        {
            let _ = handle.join();
        }
    }
}
