//! Endpoint v2: socket UDP, demux per connection id, thread di ricezione e thread di tick.
//!
//! L'endpoint possiede il socket e la mappa delle connessioni; la logica di protocollo vive nella
//! connessione. Gli eventi escono su un canale `std::sync::mpsc` restituito da `start()`: nessun
//! callback viene invocato mentre lo stato e' bloccato.

use crate::connection::{Connection, Identity};
use crate::events::Event;
use crate::keys::{Npub, Nsec};
use crate::wire::{
    read_header, write_header, HEADER_SIZE, MAX_MTU, MIN_MTU, TYPE_HANDSHAKE, TYPE_PUNCH,
    TYPE_VERSION_NEGOTIATION, VERSION,
};
use socket2::{Domain, Protocol, Socket, Type};
use std::collections::HashMap;
use std::io;
use std::net::{SocketAddr, UdpSocket};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex, RwLock};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

const TICK_INTERVAL: Duration = Duration::from_millis(2);
const RX_POLL_TIMEOUT: Duration = Duration::from_millis(100);
/// Buffer di ricezione: un datagramma puo' arrivare fino al MTU massimo supportato.
const RX_BUFFER: usize = MAX_MTU;

/// Filtro applicativo valutato PRIMA di completare l'handshake in ingresso: se ritorna `false`
/// il peer non viene accettato (nessun ACCEPT, nessuna sessione).
pub type PeerAcceptFilter = Arc<dyn Fn(&Npub) -> bool + Send + Sync>;

pub struct EndpointConfig {
    /// Indirizzo di bind; la porta 0 fa scegliere al sistema.
    pub bind_addr: SocketAddr,
    /// Identita' dell'endpoint; `None` = generata a ogni avvio.
    pub nsec: Option<Nsec>,
    /// MTU massima da sondare (1200..9000).
    pub max_mtu: usize,
    /// Perdita simulata in trasmissione (diagnostica dei test).
    pub simulated_tx_loss: f64,
    /// Perdita simulata in ricezione applicata a ogni connessione.
    pub simulated_rx_loss: f64,
    /// Cartella in cui salvare i file ricevuti.
    pub download_dir: Option<PathBuf>,
    /// Se `false` gli `FILE_OFFER` non vengono accettati automaticamente.
    pub auto_accept_files: bool,
}

impl Default for EndpointConfig {
    fn default() -> Self {
        Self {
            bind_addr: SocketAddr::from(([0, 0, 0, 0], 0)),
            nsec: None,
            max_mtu: 1500,
            simulated_tx_loss: 0.0,
            simulated_rx_loss: 0.0,
            download_dir: None,
            auto_accept_files: true,
        }
    }
}

impl EndpointConfig {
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

    pub fn with_max_mtu(mut self, mtu: usize) -> Self {
        self.max_mtu = mtu;
        self
    }

    pub fn with_download_dir(mut self, dir: impl Into<PathBuf>) -> Self {
        self.download_dir = Some(dir.into());
        self
    }
}

pub(crate) struct EndpointInner {
    socket: UdpSocket,
    pub(crate) identity: Arc<Identity>,
    connections: Mutex<HashMap<u64, Connection>>,
    accept_filter: RwLock<Option<PeerAcceptFilter>>,
    pub(crate) max_mtu: usize,
    simulated_tx_loss: AtomicU64,
    shutdown: AtomicBool,
    pub(crate) events: Sender<Event>,
    download_dir: PathBuf,
    auto_accept_files: AtomicBool,
    simulated_rx_loss: f64,
}

impl EndpointInner {
    pub(crate) fn send_raw(&self, to: SocketAddr, data: &[u8]) {
        let loss = f64::from_bits(self.simulated_tx_loss.load(Ordering::Relaxed));
        if loss > 0.0 && rand::Rng::gen_bool(&mut rand::thread_rng(), loss) {
            return;
        }
        let _ = self.socket.send_to(data, to);
    }

    /// Datagramma di punch: esce dal socket dati e serve solo ad aprire il mapping NAT verso il
    /// destinatario. Nessuna risposta, nessuno stato, nessun payload.
    pub(crate) fn send_punch(&self, to: SocketAddr) {
        let mut pkt = [0u8; HEADER_SIZE];
        write_header(&mut pkt, TYPE_PUNCH, 0, 0, 0);
        self.send_raw(to, &pkt);
    }

    pub(crate) fn send_version_negotiation(&self, to: SocketAddr) {
        let mut pkt = [0u8; HEADER_SIZE];
        write_header(&mut pkt, TYPE_VERSION_NEGOTIATION, 0, 0, 0);
        self.send_raw(to, &pkt);
    }

    pub(crate) fn accept_peer(&self, npub: &Npub) -> bool {
        match self
            .accept_filter
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .as_ref()
        {
            Some(f) => f(npub),
            None => true,
        }
    }

    pub(crate) fn remove_connection(&self, id: u64) {
        let mut map = self.connections.lock().unwrap_or_else(|e| e.into_inner());
        map.remove(&id);
    }

    fn connection(&self, id: u64) -> Option<Connection> {
        let map = self.connections.lock().unwrap_or_else(|e| e.into_inner());
        map.get(&id).cloned()
    }

    fn snapshot(&self) -> Vec<Connection> {
        let map = self.connections.lock().unwrap_or_else(|e| e.into_inner());
        map.values().cloned().collect()
    }

    fn insert(&self, conn: Connection) {
        let mut map = self.connections.lock().unwrap_or_else(|e| e.into_inner());
        map.insert(conn.id(), conn);
    }

    fn emit(&self, event: Event) {
        let _ = self.events.send(event);
    }

    fn prepare_connection(&self, conn: &Connection) {
        if let Some(dir) = Some(self.download_dir.clone()) {
            conn.set_download_dir(dir);
        }
        conn.set_auto_accept_files(self.auto_accept_files.load(Ordering::Relaxed));
        if self.simulated_rx_loss > 0.0 {
            conn.set_simulated_rx_loss(self.simulated_rx_loss);
        }
    }
}

/// Endpoint RUDP: socket UDP + connessioni, ricezione e timer.
/// IPv4 sorgente usata dal sistema per uscire: serve a pubblicare un candidato "locale" accanto
/// agli endpoint osservati dal server. Nessun pacchetto viene inviato (`connect` su UDP e' locale).
pub fn local_ipv4_hint() -> Option<std::net::Ipv4Addr> {
    let s = UdpSocket::bind("0.0.0.0:0").ok()?;
    s.connect("8.8.8.8:53").ok()?;
    match s.local_addr().ok()?.ip() {
        std::net::IpAddr::V4(v4) => Some(v4),
        _ => None,
    }
}

pub struct Endpoint {
    inner: Arc<EndpointInner>,
    rx: Mutex<Option<Receiver<Event>>>,
    threads: Mutex<Vec<JoinHandle<()>>>,
    started: AtomicBool,
}

impl Endpoint {
    /// Crea il socket e si mette in ascolto; le thread partono con [`Endpoint::start`].
    pub fn bind(config: EndpointConfig) -> io::Result<Self> {
        let identity = Identity::new(config.nsec.unwrap_or_else(Nsec::generate));
        let socket = create_socket(config.bind_addr)?;

        let (tx, rx) = mpsc::channel();
        let inner = Arc::new(EndpointInner {
            socket,
            identity: Arc::new(identity),
            connections: Mutex::new(HashMap::new()),
            accept_filter: RwLock::new(None),
            max_mtu: config.max_mtu.clamp(MIN_MTU, MAX_MTU),
            simulated_tx_loss: AtomicU64::new(config.simulated_tx_loss.to_bits()),
            shutdown: AtomicBool::new(false),
            events: tx,
            download_dir: config
                .download_dir
                .unwrap_or_else(|| std::env::temp_dir().join("RUDP_V2_DOWNLOAD")),
            auto_accept_files: AtomicBool::new(config.auto_accept_files),
            simulated_rx_loss: config.simulated_rx_loss,
        });

        Ok(Self {
            inner,
            rx: Mutex::new(Some(rx)),
            threads: Mutex::new(Vec::new()),
            started: AtomicBool::new(false),
        })
    }

    /// Comodo per i test e per le app: bind su `0.0.0.0:port`.
    pub fn bind_port(port: u16) -> io::Result<Self> {
        Self::bind(EndpointConfig::new(port))
    }

    /// Avvia ricezione e timer; ritorna il canale degli eventi (un solo consumatore).
    pub fn start(&self) -> io::Result<Receiver<Event>> {
        if self.started.swap(true, Ordering::SeqCst) {
            return Err(io::Error::new(
                io::ErrorKind::AlreadyExists,
                "endpoint gia' avviato",
            ));
        }
        let rx = self
            .rx
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .take()
            .ok_or_else(|| io::Error::other("canale eventi gia' preso"))?;

        let mut threads = self.threads.lock().unwrap_or_else(|e| e.into_inner());

        let rx_inner = Arc::clone(&self.inner);
        threads.push(
            std::thread::Builder::new()
                .name("rudp-rx".into())
                .spawn(move || receive_loop(rx_inner))?,
        );

        let tick_inner = Arc::clone(&self.inner);
        threads.push(
            std::thread::Builder::new()
                .name("rudp-tick".into())
                .spawn(move || tick_loop(tick_inner))?,
        );

        Ok(rx)
    }

    pub fn local_addr(&self) -> io::Result<SocketAddr> {
        self.inner.socket.local_addr()
    }

    pub fn npub(&self) -> Npub {
        self.inner.identity.npub
    }

    pub fn nsec(&self) -> Nsec {
        self.inner.identity.nsec.clone()
    }

    pub fn max_mtu(&self) -> usize {
        self.inner.max_mtu
    }

    pub fn set_peer_accept_filter(&self, filter: PeerAcceptFilter) {
        *self
            .inner
            .accept_filter
            .write()
            .unwrap_or_else(|e| e.into_inner()) = Some(filter);
    }

    pub fn set_simulated_tx_loss(&self, rate: f64) {
        self.inner
            .simulated_tx_loss
            .store(rate.to_bits(), Ordering::Relaxed);
    }

    /// Vale per le connessioni create dopo questa chiamata.
    pub fn set_auto_accept_files(&self, v: bool) {
        self.inner.auto_accept_files.store(v, Ordering::Relaxed);
    }

    pub fn connections(&self) -> Vec<Connection> {
        self.inner.snapshot()
    }

    /// Connessione in uscita. Blocca fino al completamento dell'handshake o al timeout.
    pub fn connect(
        &self,
        remote: SocketAddr,
        expected: Option<Npub>,
        timeout: Duration,
    ) -> Result<Connection, String> {
        if !self.started.load(Ordering::SeqCst) {
            return Err("endpoint non avviato".to_string());
        }

        let mut bytes = [0u8; 8];
        rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut bytes);
        let conn_id = u64::from_le_bytes(bytes);

        let conn = Connection::new(
            Arc::downgrade(&self.inner),
            Arc::clone(&self.inner.identity),
            true,
            remote,
            conn_id,
            self.inner.events.clone(),
        );
        self.inner.prepare_connection(&conn);
        self.inner.insert(conn.clone());
        conn.start_handshake(expected);

        match conn.wait_handshake(timeout) {
            Ok(()) => {
                conn.probe_path_mtu(self.inner.max_mtu);
                Ok(conn)
            }
            Err(e) => {
                conn.close("connect failed");
                Err(e)
            }
        }
    }

    pub fn send_punch(&self, to: SocketAddr) {
        self.inner.send_punch(to);
    }

    /// Chiude l'endpoint: ferma le thread, chiude le connessioni, drena il canale.
    pub fn shutdown(&self) {
        if !self.started.swap(false, Ordering::SeqCst) {
            return;
        }
        self.inner.shutdown.store(true, Ordering::SeqCst);
        for conn in self.inner.snapshot() {
            conn.close("endpoint stopped");
        }
        let threads: Vec<JoinHandle<()>> = {
            let mut guard = self.threads.lock().unwrap_or_else(|e| e.into_inner());
            guard.drain(..).collect()
        };
        for t in threads {
            let _ = t.join();
        }
    }
}

impl Drop for Endpoint {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn create_socket(bind: SocketAddr) -> io::Result<UdpSocket> {
    let socket = Socket::new(Domain::IPV4, Type::DGRAM, Some(Protocol::UDP))?;
    socket.set_reuse_address(true)?;
    socket.set_send_buffer_size(4 * 1024 * 1024)?;
    socket.set_recv_buffer_size(4 * 1024 * 1024)?;
    socket.bind(&bind.into())?;
    let socket: UdpSocket = socket.into();
    socket.set_read_timeout(Some(RX_POLL_TIMEOUT))?;
    Ok(socket)
}

fn receive_loop(inner: Arc<EndpointInner>) {
    let mut buffer = vec![0u8; RX_BUFFER];

    while !inner.shutdown.load(Ordering::Relaxed) {
        let (len, from) = match inner.socket.recv_from(&mut buffer) {
            Ok(v) => v,
            Err(e)
                if matches!(
                    e.kind(),
                    io::ErrorKind::WouldBlock
                        | io::ErrorKind::TimedOut
                        | io::ErrorKind::Interrupted
                ) =>
            {
                continue
            }
            Err(_) => {
                if inner.shutdown.load(Ordering::Relaxed) {
                    return;
                }
                continue;
            }
        };
        if len < HEADER_SIZE {
            continue;
        }
        dispatch(&inner, &buffer[..len], from);
    }
}

fn dispatch(inner: &Arc<EndpointInner>, data: &[u8], from: SocketAddr) {
    let Some(header) = read_header(data) else {
        return;
    };

    if let Some(conn) = inner.connection(header.conn_id) {
        for event in conn.on_datagram(data, from) {
            inner.emit(event);
        }
        return;
    }

    // Handshake in ingresso: crea la connessione lato server.
    if header.version != VERSION || header.typ != TYPE_HANDSHAKE || data.len() <= HEADER_SIZE + 1 {
        return;
    }
    if data[HEADER_SIZE] != crate::wire::HS_HELLO {
        return;
    }

    let conn = Connection::new(
        Arc::downgrade(inner),
        Arc::clone(&inner.identity),
        false,
        from,
        header.conn_id,
        inner.events.clone(),
    );
    inner.prepare_connection(&conn);
    inner.insert(conn.clone());

    for event in conn.on_datagram(data, from) {
        inner.emit(event);
    }

    if conn.established() && !conn.is_client() && !conn.is_announced() {
        conn.mark_announced();
        inner.emit(Event::Connected(conn));
    }
}

fn tick_loop(inner: Arc<EndpointInner>) {
    let next = Arc::new(Mutex::new(Instant::now()));
    while !inner.shutdown.load(Ordering::Relaxed) {
        let now = Instant::now();
        for conn in inner.snapshot() {
            for event in conn.tick(now) {
                inner.emit(event);
            }
        }

        // Dorme il resto dell'intervallo senza drift accumulato.
        let mut guard = next.lock().unwrap_or_else(|e| e.into_inner());
        let deadline = *guard + TICK_INTERVAL;
        let sleep_for = deadline.saturating_duration_since(Instant::now());
        if !sleep_for.is_zero() {
            std::thread::sleep(sleep_for);
        }
        *guard = Instant::now();
    }
}
