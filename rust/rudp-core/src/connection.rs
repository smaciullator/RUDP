//! La connessione: handshake firmato (Schnorr) con chiavi effimere, poi SOLO AEAD per pacchetto.
//!
//! Un lock per connessione: il percorso caldo e' dominato da AEAD e syscall, e il packetizer
//! (ACK, ritrasmissioni, stream, file, pacing) gira sotto lo stesso lock per non avere stati
//! parziali. Gli eventi escono dal lock e vengono consegnati al chiamante, che li inoltra sul
//! canale dell'endpoint.

use crate::crypto::{
    clone_and_rekey, derive_session_keys, sha256, AntiReplayWindow, Keyset, TAG_SIZE,
};
use crate::endpoint::EndpointInner;
use crate::events::{DataEvent, Event, FileEvent, FileSentEvent};
use crate::files::{FileRecvState, FileSendState};
use crate::keys::{verify_payload, Npub, Nsec};
use crate::transport::{
    CongestionControl, RecvStream, Segment, SendStream, SentPacket, FLOW_WINDOW, MAX_PENDING,
};
use crate::wire::{
    read_header, write_header, FrameCursor, FrameType, FrameWriter, HEADER_SIZE, MAX_MTU, OVERHEAD,
    TYPE_DATA, TYPE_HANDSHAKE, VERSION,
};
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet, VecDeque};
use std::fmt;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::Sender;
use std::sync::{Arc, Condvar, Mutex, Weak};
use std::time::{Duration, Instant};

/// Epoch di rekey dedotto dal packet number: entrambi i lati ruotano agli stessi punti.
pub const REKEY_PACKETS: u32 = 1 << 24;
/// Timeout massimo dell'handshake in uscita.
pub const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);
const HELLO_RETRY: Duration = Duration::from_millis(300);
const DELAYED_ACK: Duration = Duration::from_millis(10);

/// Identita' dell'endpoint (condivisa da tutte le sue connessioni).
pub(crate) struct Identity {
    pub nsec: Nsec,
    pub npub: Npub,
}

impl Identity {
    pub fn new(nsec: Nsec) -> Self {
        let npub = nsec.npub();
        Self { nsec, npub }
    }
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Stats {
    pub packets_sent: u64,
    pub packets_received: u64,
    pub bytes_sent: u64,
    pub bytes_received: u64,
    pub cwnd: f64,
    pub bytes_in_flight: f64,
    pub srtt_ms: f64,
    pub path_mtu: usize,
    pub packets_in_memory: usize,
}

pub(crate) struct ConnShared {
    endpoint: Weak<EndpointInner>,
    state: Mutex<ConnState>,
    hs_lock: Mutex<Option<Result<(), String>>>,
    hs_cv: Condvar,
    events: Sender<Event>,
    identity: Arc<Identity>,
    announced: AtomicBool,
}

/// Handle clonabile a una connessione.
#[derive(Clone)]
pub struct Connection {
    inner: Arc<ConnShared>,
}

impl fmt::Debug for Connection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "Connection({:#x})", self.id())
    }
}

impl Connection {
    pub(crate) fn new(
        endpoint: Weak<EndpointInner>,
        identity: Arc<Identity>,
        is_client: bool,
        remote: SocketAddr,
        conn_id: u64,
        events: Sender<Event>,
    ) -> Self {
        Self {
            inner: Arc::new(ConnShared {
                endpoint,
                state: Mutex::new(ConnState::new(is_client, remote, conn_id)),
                hs_lock: Mutex::new(None),
                hs_cv: Condvar::new(),
                events,
                identity,
                announced: AtomicBool::new(false),
            }),
        }
    }

    fn endpoint(&self) -> Option<Arc<EndpointInner>> {
        self.inner.endpoint.upgrade()
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, ConnState> {
        self.inner.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub(crate) fn emit(&self, event: Event) {
        let _ = self.inner.events.send(event);
    }

    pub fn id(&self) -> u64 {
        self.lock().conn_id
    }

    pub fn is_client(&self) -> bool {
        self.lock().is_client
    }

    pub fn remote_addr(&self) -> SocketAddr {
        self.lock().remote
    }

    pub fn remote_npub(&self) -> Option<Npub> {
        self.lock().remote_npub
    }

    /// npub locale: comodo per le app che mostrano "chi sono".
    pub fn local_npub(&self) -> Npub {
        self.inner.identity.npub
    }

    pub fn established(&self) -> bool {
        self.lock().established
    }

    pub fn closed(&self) -> bool {
        self.lock().closed
    }

    pub fn path_mtu(&self) -> usize {
        self.lock().path_mtu
    }

    pub fn mss(&self) -> usize {
        self.lock().mss()
    }

    pub fn stats(&self) -> Stats {
        let st = self.lock();
        Stats {
            packets_sent: st.packets_sent,
            packets_received: st.packets_received,
            bytes_sent: st.bytes_sent,
            bytes_received: st.bytes_received,
            cwnd: st.cc.cwnd,
            bytes_in_flight: st.cc.in_flight as f64,
            srtt_ms: st.cc.srtt_ms,
            path_mtu: st.path_mtu,
            packets_in_memory: st.sent.len(),
        }
    }

    /// Stato interno compatto per la diagnostica dei test.
    pub fn debug_state(&self) -> String {
        self.lock().debug_state()
    }

    pub(crate) fn is_announced(&self) -> bool {
        self.inner.announced.load(Ordering::Relaxed)
    }

    pub(crate) fn mark_announced(&self) {
        self.inner.announced.store(true, Ordering::Relaxed);
    }

    pub(crate) fn set_download_dir(&self, dir: PathBuf) {
        self.lock().download_dir = dir;
    }

    pub(crate) fn set_auto_accept_files(&self, v: bool) {
        self.lock().auto_accept_files = v;
    }

    /// Lato server: accetta solo questo npub (in aggiunta al filtro dell'endpoint).
    pub fn require_peer(&self, npub: Npub) {
        self.lock().require_peer = Some(npub);
    }

    pub(crate) fn set_simulated_rx_loss(&self, rate: f64) {
        self.lock().simulated_rx_loss = rate;
    }

    // ---------------------------------------------------------------- handshake

    pub(crate) fn start_handshake(&self, expected: Option<Npub>) {
        let Some(ep) = self.endpoint() else { return };
        self.lock().start_handshake(&ep, expected);
    }

    pub(crate) fn probe_path_mtu(&self, max_mtu: usize) {
        let Some(ep) = self.endpoint() else { return };
        self.lock().probe_path_mtu(&ep, max_mtu);
    }

    pub(crate) fn wait_handshake(&self, timeout: Duration) -> Result<(), String> {
        let mut guard = self.inner.hs_lock.lock().unwrap_or_else(|e| e.into_inner());
        if guard.is_none() {
            let (g, _) = self
                .inner
                .hs_cv
                .wait_timeout(guard, timeout)
                .unwrap_or_else(|e| e.into_inner());
            guard = g;
        }
        match guard.as_ref() {
            Some(Ok(())) => Ok(()),
            Some(Err(e)) => Err(e.clone()),
            None => Err("handshake timeout".to_string()),
        }
    }

    fn notify_handshake(&self, result: Result<(), String>) {
        let mut guard = self.inner.hs_lock.lock().unwrap_or_else(|e| e.into_inner());
        if guard.is_none() {
            *guard = Some(result);
            self.inner.hs_cv.notify_all();
        }
        drop(guard);
    }

    // ---------------------------------------------------------------- API applicativa

    pub fn open_stream(&self, reliable: bool) -> Option<u32> {
        self.lock().open_stream(reliable)
    }

    pub fn send(&self, stream_id: u32, data: &[u8]) -> bool {
        let Some(ep) = self.endpoint() else {
            return false;
        };
        self.lock().send(&ep, stream_id, data)
    }

    pub fn send_unreliable(&self, stream_id: u32, data: &[u8]) -> bool {
        let Some(ep) = self.endpoint() else {
            return false;
        };
        self.lock().send_unreliable(&ep, stream_id, data)
    }

    pub fn close_stream(&self, stream_id: u32) {
        if let Some(ep) = self.endpoint() {
            self.lock().close_stream(&ep, stream_id);
        }
    }

    /// Accoda un file come stream affidabile. Il completamento arriva come `Event::FileSent`.
    pub fn send_file(
        &self,
        local_path: impl AsRef<Path>,
        remote_name: Option<&str>,
    ) -> std::io::Result<u32> {
        let Some(ep) = self.endpoint() else {
            return Err(std::io::Error::new(
                std::io::ErrorKind::NotConnected,
                "endpoint non disponibile",
            ));
        };
        self.lock().send_file(&ep, local_path.as_ref(), remote_name)
    }

    /// Chiude senza avvisare il peer: serve a scartare la connessione duplicata quando entrambi
    /// i lati aprono nello stesso istante (il peer tiene la sua, non va disturbato).
    pub fn close_silent(&self, reason: &str) {
        let Some(ep) = self.endpoint() else { return };
        let mut st = self.lock();
        st.terminate(&ep, reason, false);
        let id = st.conn_id;
        drop(st);
        ep.remove_connection(id);
    }

    pub fn close(&self, reason: &str) {
        let Some(ep) = self.endpoint() else { return };
        let mut st = self.lock();
        st.terminate(&ep, reason, true);
        drop(st);
        self.emit(Event::Closed {
            conn: self.id(),
            reason: reason.to_string(),
        });
        ep.remove_connection(self.id());
    }

    // ---------------------------------------------------------------- percorso di rete

    pub(crate) fn on_datagram(&self, data: &[u8], from: SocketAddr) -> Vec<Event> {
        let Some(header) = read_header(data) else {
            return Vec::new();
        };
        let Some(ep) = self.endpoint() else {
            return Vec::new();
        };

        let mut st = self.lock();
        if header.version != VERSION {
            ep.send_version_negotiation(from);
            return Vec::new();
        }
        if header.conn_id != st.conn_id {
            return Vec::new();
        }

        if header.typ == TYPE_HANDSHAKE {
            if data.len() > HEADER_SIZE {
                st.handle_handshake(&ep, &data[HEADER_SIZE..], from);
            }
            if st.established {
                self.notify_handshake(Ok(()));
            }
            return Vec::new();
        }
        if header.typ != TYPE_DATA {
            return Vec::new();
        }

        let events = st.on_data(&ep, data, from, header.pn);
        let closed_reason = if st.closed {
            st.close_reason.clone()
        } else {
            None
        };
        drop(st);

        let mut out = events;
        if let Some(reason) = closed_reason {
            self.notify_handshake(Err(reason.clone()));
            out.push(Event::Closed {
                conn: self.id(),
                reason,
            });
            ep.remove_connection(self.id());
        }
        out
    }

    pub(crate) fn tick(&self, now: Instant) -> Vec<Event> {
        let Some(ep) = self.endpoint() else {
            return Vec::new();
        };
        let mut st = self.lock();
        if st.closed {
            return Vec::new();
        }
        let mut events = st.tick(&ep, now);
        let closed_reason = if st.closed {
            st.close_reason.clone()
        } else {
            None
        };
        drop(st);

        if let Some(reason) = closed_reason {
            self.notify_handshake(Err(reason.clone()));
            events.push(Event::Closed {
                conn: self.id(),
                reason,
            });
            ep.remove_connection(self.id());
        }
        events
    }
}

// ==================================================================== stato

struct AckFrame {
    largest: u64,
    delay_micros: u64,
    ranges: Vec<(u64, u64)>,
}

pub(crate) struct ConnState {
    is_client: bool,
    conn_id: u64,
    remote: SocketAddr,
    remote_npub: Option<Npub>,
    established: bool,
    closed: bool,
    close_reason: Option<String>,
    path_mtu: usize,

    eph: Option<Nsec>,
    client_random: [u8; 16],
    server_random: [u8; 16],
    hello_bytes: Vec<u8>,
    accept_bytes: Vec<u8>,
    accept_sent: bool,
    handshake_done_queued: bool,
    expected_peer: Option<Npub>,
    require_peer: Option<Npub>,
    hs_started: Instant,
    last_hello: Instant,

    send_keys: Option<Keyset>,
    recv_keys: Option<Keyset>,
    recv_prev_keys: Option<Keyset>,
    send_epoch: u32,
    recv_epoch: u32,

    send_streams: HashMap<u32, SendStream>,
    recv_streams: HashMap<u32, RecvStream>,
    files_out: HashMap<u32, FileSendState>,
    files_in: HashMap<u32, FileRecvState>,
    closed_recv_streams: HashSet<u32>,
    closed_recv_order: VecDeque<u32>,
    next_stream_id: u32,

    sent: BTreeMap<u32, SentPacket>,
    control: VecDeque<Vec<u8>>,

    dbg_lost: u64,
    dbg_rtx: u64,
    dbg_drop: u64,
    received: BTreeSet<u32>,
    largest_recv_pn: u32,
    has_received: bool,
    largest_recv_at: Instant,
    ack_pending: bool,
    anti_replay: AntiReplayWindow,

    send_pn: u32,
    packets_sent: u64,
    packets_received: u64,
    bytes_sent: u64,
    bytes_received: u64,
    pto_backoff: f64,
    cc: CongestionControl,

    auto_accept_files: bool,
    download_dir: PathBuf,
    simulated_rx_loss: f64,
}

impl ConnState {
    fn new(is_client: bool, remote: SocketAddr, conn_id: u64) -> Self {
        let now = Instant::now();
        Self {
            is_client,
            conn_id,
            remote,
            remote_npub: None,
            established: false,
            closed: false,
            close_reason: None,
            path_mtu: crate::wire::DEFAULT_MTU,
            eph: None,
            client_random: [0u8; 16],
            server_random: [0u8; 16],
            hello_bytes: Vec::new(),
            accept_bytes: Vec::new(),
            accept_sent: false,
            handshake_done_queued: false,
            expected_peer: None,
            require_peer: None,
            hs_started: now,
            last_hello: now,
            send_keys: None,
            recv_keys: None,
            recv_prev_keys: None,
            send_epoch: 0,
            recv_epoch: 0,
            send_streams: HashMap::new(),
            recv_streams: HashMap::new(),
            files_out: HashMap::new(),
            files_in: HashMap::new(),
            closed_recv_streams: HashSet::new(),
            closed_recv_order: VecDeque::new(),
            next_stream_id: 0,
            sent: BTreeMap::new(),
            control: VecDeque::new(),
            dbg_lost: 0,
            dbg_rtx: 0,
            dbg_drop: 0,
            received: BTreeSet::new(),
            largest_recv_pn: 0,
            has_received: false,
            largest_recv_at: now,
            ack_pending: false,
            anti_replay: AntiReplayWindow::new(),
            send_pn: 0,
            packets_sent: 0,
            packets_received: 0,
            bytes_sent: 0,
            bytes_received: 0,
            pto_backoff: 1.0,
            cc: CongestionControl::new(crate::transport::MSS_DEFAULT),
            auto_accept_files: true,
            download_dir: std::env::temp_dir().join("RUDP_V2_DOWNLOAD"),
            simulated_rx_loss: 0.0,
        }
    }

    pub fn mss(&self) -> usize {
        (self.path_mtu.saturating_sub(OVERHEAD + 16)).max(256)
    }

    fn debug_state(&self) -> String {
        let recv: Vec<String> = self
            .recv_streams
            .values()
            .map(|r| {
                format!(
                    "{}:{}/{}{}",
                    r.id,
                    r.next_offset,
                    r.pending.len(),
                    if r.fin_received { "/FIN" } else { "" }
                )
            })
            .collect();
        let send: Vec<String> = self
            .send_streams
            .values()
            .map(|s| {
                format!(
                    "{}:{}/{}{}",
                    s.id,
                    s.next_offset,
                    s.queued,
                    if s.fin_acked {
                        "/FA"
                    } else if s.fin_queued {
                        "/FQ"
                    } else {
                        ""
                    }
                )
            })
            .collect();
        format!(
            "lost={} rtx={} drop={} filesIn={} filesOut={} q={} recv=[{}] send=[{}]",
            self.dbg_lost,
            self.dbg_rtx,
            self.dbg_drop,
            self.files_in.len(),
            self.files_out.len(),
            self.control.len(),
            recv.join(","),
            send.join(",")
        )
    }

    // ------------------------------------------------------------ handshake

    fn start_handshake(&mut self, ep: &EndpointInner, expected: Option<Npub>) {
        let eph = Nsec::generate_ephemeral();
        let mut client_random = [0u8; 16];
        rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut client_random);

        self.eph = Some(eph.clone());
        self.client_random = client_random;
        self.hs_started = Instant::now();
        self.last_hello = self.hs_started;
        self.expected_peer = expected;

        let mut w = FrameWriter::new(256);
        w.byte(crate::wire::HS_HELLO);
        w.byte(VERSION);
        w.bytes(&ep.identity.npub.to_bytes());
        w.bytes(&expected.map(|n| n.to_bytes()).unwrap_or([0u8; 32]));
        w.bytes(&client_random);
        w.bytes(&eph.npub().to_bytes());

        let body = w.into_vec();
        let sig = ep.identity.nsec.sign_payload(&body);
        let mut hello = body;
        hello.extend_from_slice(&sig);
        self.hello_bytes = hello;

        self.send_handshake_packet(ep, &self.hello_bytes.clone());
    }

    fn handle_handshake(&mut self, ep: &EndpointInner, payload: &[u8], from: SocketAddr) {
        let Some(first) = payload.first().copied() else {
            return;
        };
        match first {
            crate::wire::HS_HELLO => self.handle_hello(ep, payload, from),
            crate::wire::HS_ACCEPT => self.handle_accept(ep, payload, from),
            _ => {}
        }
    }

    fn handle_hello(&mut self, ep: &EndpointInner, payload: &[u8], from: SocketAddr) {
        const FIXED: usize = 2 + 32 + 32 + 16 + 32;
        if payload.len() != FIXED + 64 {
            return;
        }
        let npub_bytes: [u8; 32] = payload[2..34].try_into().unwrap();
        let target_bytes: [u8; 32] = payload[34..66].try_into().unwrap();
        let client_random: [u8; 16] = payload[66..82].try_into().unwrap();
        let eph_bytes: [u8; 32] = payload[82..114].try_into().unwrap();
        let sig = &payload[114..178];
        let signed = &payload[..FIXED];

        let Ok(client_npub) = Npub::from_bytes(&npub_bytes) else {
            return;
        };
        if !verify_payload(&client_npub, signed, sig) {
            return;
        }

        // Il client deve volere NOI: un signaling server compromesso non puo' dirottarci.
        if target_bytes != [0u8; 32] {
            let Ok(target) = Npub::from_bytes(&target_bytes) else {
                return;
            };
            if target != ep.identity.npub {
                return;
            }
        }
        if let Some(required) = self.require_peer {
            if required != client_npub {
                return;
            }
        }
        // Whitelist applicativa: vale per TUTTE le connessioni in ingresso.
        if !ep.accept_peer(&client_npub) {
            return;
        }

        if self.accept_sent {
            // HELLO duplicato: rimanda lo stesso ACCEPT (chiavi gia' derivate)
            let accept = self.accept_bytes.clone();
            self.send_handshake_packet(ep, &accept);
            return;
        }

        let eph = Nsec::generate_ephemeral();
        let mut server_random = [0u8; 16];
        rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut server_random);
        self.eph = Some(eph.clone());
        self.server_random = server_random;
        self.client_random = client_random;
        self.hello_bytes = payload.to_vec();
        self.remote_npub = Some(client_npub);
        self.remote = from;

        let mut w = FrameWriter::new(256);
        w.byte(crate::wire::HS_ACCEPT);
        w.byte(VERSION);
        w.bytes(&ep.identity.npub.to_bytes());
        w.bytes(&server_random);
        w.bytes(&eph.npub().to_bytes());
        w.bytes(&sha256(&self.hello_bytes));

        let body = w.into_vec();
        let sig = ep.identity.nsec.sign_payload(&body);
        let mut accept = body;
        accept.extend_from_slice(&sig);
        self.accept_bytes = accept;

        self.derive_keys(&eph_bytes);
        self.accept_sent = true;
        self.established = true;
        let accept = self.accept_bytes.clone();
        self.send_handshake_packet(ep, &accept);
    }

    fn handle_accept(&mut self, ep: &EndpointInner, payload: &[u8], from: SocketAddr) {
        const FIXED: usize = 2 + 32 + 16 + 32 + 32;
        if payload.len() != FIXED + 64 {
            return;
        }
        let npub_bytes: [u8; 32] = payload[2..34].try_into().unwrap();
        let server_random: [u8; 16] = payload[34..50].try_into().unwrap();
        let eph_bytes: [u8; 32] = payload[50..82].try_into().unwrap();
        let hello_hash: [u8; 32] = payload[82..114].try_into().unwrap();
        let sig = &payload[114..178];
        let signed = &payload[..FIXED];

        if sha256(&self.hello_bytes) != hello_hash {
            return;
        }
        let Ok(server_npub) = Npub::from_bytes(&npub_bytes) else {
            return;
        };
        if !verify_payload(&server_npub, signed, sig) {
            return;
        }
        // Binding dell'identita' attesa: se risponde un altro npub la connessione e' rifiutata.
        if let Some(expected) = self.expected_peer {
            if expected != server_npub {
                return;
            }
        }

        self.server_random = server_random;
        self.remote_npub = Some(server_npub);
        self.remote = from;
        self.derive_keys(&eph_bytes);
        self.established = true;

        if !self.handshake_done_queued {
            self.handshake_done_queued = true;
            let mut w = FrameWriter::new(8);
            w.byte(FrameType::HandshakeDone as u8);
            self.control.push_back(w.into_vec());
        }
        self.flush_send(ep);
    }

    fn derive_keys(&mut self, peer_eph_x: &[u8; 32]) {
        let Ok(peer_eph) = Npub::from_bytes(peer_eph_x) else {
            return;
        };
        let Some(eph) = self.eph.as_ref() else { return };
        let shared = eph.shared_x(&peer_eph);
        let mut salt = [0u8; 32];
        salt[..16].copy_from_slice(&self.client_random);
        salt[16..].copy_from_slice(&self.server_random);

        let (c2s, s2c) = derive_session_keys(shared, &salt);
        if self.is_client {
            self.send_keys = Some(c2s);
            self.recv_keys = Some(s2c);
        } else {
            self.send_keys = Some(s2c);
            self.recv_keys = Some(c2s);
        }
        self.cc = CongestionControl::new(self.mss());
    }

    fn send_handshake_packet(&mut self, ep: &EndpointInner, payload: &[u8]) {
        let mut pkt = vec![0u8; HEADER_SIZE];
        write_header(&mut pkt[..HEADER_SIZE], TYPE_HANDSHAKE, 0, self.conn_id, 0);
        pkt.extend_from_slice(payload);
        ep.send_raw(self.remote, &pkt);
    }

    // ------------------------------------------------------------ API applicativa

    fn open_stream(&mut self, reliable: bool) -> Option<u32> {
        if !self.established {
            return None;
        }
        // Salta gli id gia' usati: `send()` crea implicitamente lo stream 0 per i dati
        // applicativi, quindi il primo `open_stream` non deve tornare 0 (collisione fra testo
        // e file sullo stesso stream).
        let mut id = self.next_stream_id;
        while self.send_streams.contains_key(&id) || self.recv_streams.contains_key(&id) {
            id = id.wrapping_add(4);
            if id == self.next_stream_id {
                return None;
            }
        }
        self.next_stream_id = id.wrapping_add(4);
        self.send_streams.insert(id, SendStream::new(id, reliable));
        self.recv_streams
            .insert(id, RecvStream::new(id, reliable, 0));
        Some(id)
    }

    fn send(&mut self, ep: &EndpointInner, stream_id: u32, data: &[u8]) -> bool {
        if data.is_empty() {
            return true;
        }
        if !self.established || self.closed {
            return false;
        }
        self.send_streams
            .entry(stream_id)
            .or_insert_with(|| SendStream::new(stream_id, true));
        let seg_size = (self.mss() - 16).max(64);
        let stream = self
            .send_streams
            .get_mut(&stream_id)
            .expect("appena inserito");
        for chunk in data.chunks(seg_size) {
            let offset = stream.next_offset;
            stream.queue(offset, chunk.to_vec());
        }
        // Dati accodati dopo una chiusura: il FIN si sposta in fondo.
        if stream.fin_queued || stream.fin_acked {
            stream.fin_queued = true;
            stream.fin_offset = stream.next_offset;
        }
        self.flush_send(ep);
        true
    }

    fn send_unreliable(&mut self, ep: &EndpointInner, stream_id: u32, data: &[u8]) -> bool {
        if !self.established || self.closed {
            return false;
        }
        self.send_streams
            .entry(stream_id)
            .or_insert_with(|| SendStream::new(stream_id, false));
        let seg_size = (self.mss() - 16).max(64);
        let stream = self
            .send_streams
            .get_mut(&stream_id)
            .expect("appena inserito");
        for chunk in data.chunks(seg_size) {
            let offset = stream.next_offset;
            stream.queue(offset, chunk.to_vec());
        }
        self.flush_send(ep);
        true
    }

    fn close_stream(&mut self, ep: &EndpointInner, stream_id: u32) {
        let Some(s) = self.send_streams.get_mut(&stream_id) else {
            return;
        };
        s.fin_queued = true;
        s.fin_offset = s.next_offset;
        self.flush_send(ep);
    }

    fn send_file(
        &mut self,
        ep: &EndpointInner,
        local_path: &Path,
        remote_name: Option<&str>,
    ) -> std::io::Result<u32> {
        if !self.established || self.closed {
            return Err(std::io::Error::new(
                std::io::ErrorKind::NotConnected,
                "connessione non stabilita",
            ));
        }
        let name = remote_name
            .map(|s| s.to_string())
            .or_else(|| {
                local_path
                    .file_name()
                    .map(|n| n.to_string_lossy().to_string())
            })
            .unwrap_or_else(|| "file.bin".to_string());

        let stream_id = self.open_stream(true).ok_or_else(|| {
            std::io::Error::new(std::io::ErrorKind::NotConnected, "stream non apribile")
        })?;
        let state = FileSendState::open(local_path, &name, stream_id)?;

        let mut w = FrameWriter::new(300);
        w.byte(FrameType::FileOffer as u8);
        w.var(stream_id as u64);
        w.var(state.size);
        w.bytes(&state.hash);
        let name_bytes = name.as_bytes();
        w.var(name_bytes.len() as u64);
        w.bytes(name_bytes);
        self.control.push_back(w.into_vec());
        self.files_out.insert(stream_id, state);
        self.flush_send(ep);
        Ok(stream_id)
    }

    // ------------------------------------------------------------ invio

    fn has_app_work(&self) -> bool {
        !self.control.is_empty() || self.send_streams.values().any(|s| s.has_data())
    }

    fn flush_send(&mut self, ep: &EndpointInner) {
        if !self.established || self.closed || self.send_keys.is_none() {
            return;
        }
        let now = Instant::now();

        // Gli ACK non consumano cwnd: bloccarli bloccherebbe anche la liberazione della finestra.
        if self.ack_pending && !self.has_app_work() {
            self.send_ack_only(ep, now);
            return;
        }

        let mss = self.mss();
        let mut budget = 64;
        while budget > 0 {
            if !self.cc.can_send(mss, now) {
                break;
            }
            let Some((packet, pn, tracked, ack_eliciting)) = self.build_data_packet(now) else {
                break;
            };
            ep.send_raw(self.remote, &packet);
            self.packets_sent += 1;
            self.bytes_sent += packet.len() as u64;

            if ack_eliciting {
                if let Some(mut t) = tracked {
                    t.size = packet.len();
                    t.sent_at = now;
                    self.sent.insert(pn, t);
                    self.cc.on_sent(packet.len());
                }
            }
            budget -= 1;
        }

        if self.ack_pending {
            self.send_ack_only(ep, now);
        }
    }

    fn send_ack_only(&mut self, ep: &EndpointInner, now: Instant) {
        let mut body = FrameWriter::new(64);
        self.write_ack_frame(&mut body, now);
        self.ack_pending = false;
        if body.is_empty() {
            return;
        }
        let (packet, _) = self.seal_packet(&body, now);
        ep.send_raw(self.remote, &packet);
        self.packets_sent += 1;
        self.bytes_sent += packet.len() as u64;
    }

    /// Costruisce un pacchetto con i frame disponibili. Ritorna (pacchetto, pn, tracking, ack-eliciting).
    fn build_data_packet(
        &mut self,
        now: Instant,
    ) -> Option<(Vec<u8>, u32, Option<SentPacket>, bool)> {
        let mss = self.mss();
        let mut body = FrameWriter::new(mss);
        let mut has_content = false;
        let mut ack_eliciting = false;
        let mut tracked: Option<SentPacket> = None;

        if self.ack_pending {
            self.ack_pending = false;
            self.write_ack_frame(&mut body, now);
            has_content = true;
        }

        while let Some(frame) = self.control.front() {
            if body.len() + frame.len() > mss {
                break;
            }
            let frame = self.control.pop_front().expect("front verificato");
            body.bytes(&frame);
            tracked
                .get_or_insert_with(SentPacket::new)
                .frames
                .push(frame);
            has_content = true;
            ack_eliciting = true;
        }

        for s in self.send_streams.values_mut() {
            if body.len() >= mss {
                break;
            }

            if !s.reliable {
                while let Some(seg) = s.unsent.front() {
                    if body.len() + seg.len() + 12 > mss {
                        break;
                    }
                    let seg = s.unsent.pop_front().expect("front verificato");
                    write_stream_frame(&mut body, s.id, &seg);
                    has_content = true;
                    ack_eliciting = true;
                }
                continue;
            }

            while let Some(seg) = s.retransmit.front() {
                if body.len() + seg.len() + 12 > mss || seg.offset + seg.len() as u64 > s.max_offset
                {
                    break;
                }
                let seg = s.retransmit.pop_front().expect("front verificato");
                self.dbg_rtx += 1;
                s.in_flight.insert(seg.offset, seg.clone());
                write_stream_frame(&mut body, s.id, &seg);
                tracked
                    .get_or_insert_with(SentPacket::new)
                    .segments
                    .push(seg);
                has_content = true;
                ack_eliciting = true;
            }

            while let Some(seg) = s.unsent.front() {
                if body.len() + seg.len() + 12 > mss {
                    break;
                }
                let seg = s.unsent.pop_front().expect("front verificato");
                s.in_flight.insert(seg.offset, seg.clone());
                write_stream_frame(&mut body, s.id, &seg);
                tracked
                    .get_or_insert_with(SentPacket::new)
                    .segments
                    .push(seg);
                has_content = true;
                ack_eliciting = true;
            }

            let all_data_sent =
                s.unsent.is_empty() && s.retransmit.is_empty() && s.next_offset >= s.fin_offset;
            if s.fin_queued && !s.fin_acked && all_data_sent && body.len() + 16 <= mss {
                s.fin_queued = false;
                let mut fin = FrameWriter::new(16);
                fin.byte(FrameType::StreamFin as u8);
                fin.var(s.id as u64);
                fin.var(s.fin_offset);
                let frame = fin.into_vec();
                body.bytes(&frame);
                tracked
                    .get_or_insert_with(SentPacket::new)
                    .frames
                    .push(frame);
                has_content = true;
                ack_eliciting = true;
            }
        }

        if !has_content {
            return None;
        }

        let (packet, pn) = self.seal_packet(&body, now);
        if let Some(t) = tracked.as_mut() {
            t.ack_eliciting = ack_eliciting;
        }
        Some((packet, pn, tracked, ack_eliciting))
    }

    fn seal_packet(&mut self, body: &FrameWriter, _now: Instant) -> (Vec<u8>, u32) {
        let epoch = self.send_pn / REKEY_PACKETS;
        while self.send_epoch < epoch {
            if let Some(keys) = self.send_keys.as_mut() {
                keys.rekey();
            }
            self.send_epoch += 1;
        }

        let pn = self.send_pn;
        self.send_pn = self.send_pn.wrapping_add(1);

        let mut header = [0u8; HEADER_SIZE];
        write_header(&mut header, TYPE_DATA, 0, self.conn_id, pn);

        let mut packet = Vec::with_capacity(HEADER_SIZE + body.len() + TAG_SIZE);
        packet.extend_from_slice(&header);
        if let Some(keys) = self.send_keys.as_ref() {
            keys.seal(pn, &header, body.as_slice(), &mut packet);
        }
        (packet, pn)
    }

    // ------------------------------------------------------------ ricezione

    fn on_data(
        &mut self,
        ep: &EndpointInner,
        data: &[u8],
        from: SocketAddr,
        pn: u32,
    ) -> Vec<Event> {
        if !self.established || self.closed || self.recv_keys.is_none() {
            return Vec::new();
        }
        if self.simulated_rx_loss > 0.0
            && rand::Rng::gen_bool(&mut rand::thread_rng(), self.simulated_rx_loss)
        {
            return Vec::new();
        }

        let mut events = Vec::new();
        let cipher_len = data.len() - HEADER_SIZE;
        if cipher_len < TAG_SIZE {
            return events;
        }

        // Rotazione delle chiavi dedotta dal packet number: entrambi i lati ruotano allo stesso punto.
        let epoch = pn / REKEY_PACKETS;
        while self.recv_epoch < epoch {
            self.recv_prev_keys = self.recv_keys.take().inspect(|k| {
                let next = clone_and_rekey(k);
                self.recv_keys = Some(next);
            });
            self.recv_epoch += 1;
        }

        let aad = &data[..HEADER_SIZE];
        let cipher = &data[HEADER_SIZE..];
        let mut plain = match self
            .recv_keys
            .as_ref()
            .and_then(|k| k.open(pn, aad, cipher))
        {
            Some(p) => p,
            None => match self
                .recv_prev_keys
                .as_ref()
                .and_then(|k| k.open(pn, aad, cipher))
            {
                Some(p) => p,
                None => return events,
            },
        };

        if !self.anti_replay.check(pn as u64) {
            return events;
        }

        self.packets_received += 1;
        self.bytes_received += data.len() as u64;

        if from != self.remote {
            // Path migration: il conn id resta valido, l'endpoint cambia.
            self.remote = from;
        }

        if !self.has_received || pn > self.largest_recv_pn {
            self.largest_recv_pn = pn;
            self.largest_recv_at = Instant::now();
            self.has_received = true;
        }
        self.received.insert(pn);
        if self.received.len() > 4096 {
            self.prune_received();
        }

        if self.process_frames(&mut plain, &mut events) {
            self.ack_pending = true;
        }

        self.flush_send(ep);
        events
    }

    fn prune_received(&mut self) {
        let floor = self.largest_recv_pn.saturating_sub(1024);
        while self.received.len() > 1024 {
            let Some(&first) = self.received.iter().next() else {
                break;
            };
            if first >= floor {
                break;
            }
            self.received.remove(&first);
        }
    }

    /// Ritorna `true` se il pacchetto era ack-eliciting.
    fn process_frames(&mut self, plain: &mut [u8], events: &mut Vec<Event>) -> bool {
        let mut cursor = FrameCursor::new(plain);
        let mut ack_eliciting = false;
        let mut ack: Option<AckFrame> = None;

        while !cursor.done() {
            let Some(t) = cursor.byte() else { break };
            let Some(ft) = FrameType::from_u8(t) else {
                return ack_eliciting;
            };

            match ft {
                FrameType::Pad => {
                    let Some(pad) = cursor.var() else {
                        return ack_eliciting;
                    };
                    if cursor.take(pad as usize).is_none() {
                        return ack_eliciting;
                    }
                }

                FrameType::StreamData => {
                    ack_eliciting = true;
                    let (Some(sid), Some(off), Some(len)) =
                        (cursor.var(), cursor.var(), cursor.var())
                    else {
                        return ack_eliciting;
                    };
                    let Some(payload) = cursor.take(len as usize) else {
                        return ack_eliciting;
                    };
                    self.handle_stream_data(sid as u32, off, payload, events);
                }

                FrameType::StreamFin => {
                    ack_eliciting = true;
                    let (Some(sid), Some(final_size)) = (cursor.var(), cursor.var()) else {
                        return ack_eliciting;
                    };
                    self.handle_stream_fin(sid as u32, final_size, events);
                }

                FrameType::Ack => {
                    let (Some(largest), Some(delay), Some(count)) =
                        (cursor.var(), cursor.var(), cursor.var())
                    else {
                        return ack_eliciting;
                    };
                    let Some(first_len) = cursor.var() else {
                        return ack_eliciting;
                    };
                    let mut frame = AckFrame {
                        largest,
                        delay_micros: delay,
                        ranges: Vec::new(),
                    };
                    let first_low = largest.saturating_sub(first_len);
                    frame.ranges.push((first_low, largest));
                    let mut prev_low = first_low;
                    for _ in 0..count.min(8) {
                        let (Some(gap), Some(len)) = (cursor.var(), cursor.var()) else {
                            break;
                        };
                        let high = prev_low.saturating_sub(gap).saturating_sub(2);
                        let low = high.saturating_sub(len);
                        if high >= low {
                            frame.ranges.push((low, high));
                        }
                        prev_low = low;
                    }
                    ack = Some(frame);
                }

                FrameType::MaxStreamData => {
                    let (Some(msid), Some(max)) = (cursor.var(), cursor.var()) else {
                        break;
                    };
                    if let Some(s) = self.send_streams.get_mut(&(msid as u32)) {
                        // Monotona: un annuncio ritrasmesso e arrivato in ritardo non deve
                        // stringere la finestra (bloccava il trasferimento)
                        if max > s.max_offset {
                            s.max_offset = max;
                        }
                    }
                }

                FrameType::Ping => {
                    ack_eliciting = true;
                    if cursor.var().is_none() {
                        break;
                    }
                    let mut w = FrameWriter::new(16);
                    w.byte(FrameType::PingAck as u8);
                    w.var((plain.len() + HEADER_SIZE + TAG_SIZE) as u64);
                    self.control.push_back(w.into_vec());
                }

                FrameType::PingAck => {
                    let Some(seen) = cursor.var() else { break };
                    if seen > self.path_mtu as u64 && seen <= MAX_MTU as u64 {
                        self.path_mtu = seen as usize;
                        self.cc.mss = self.mss();
                    }
                }

                FrameType::HandshakeDone => {
                    ack_eliciting = true;
                }

                FrameType::Close => {
                    ack_eliciting = true;
                    self.terminate_from_peer("peer close");
                    return ack_eliciting;
                }

                FrameType::FileOffer => {
                    ack_eliciting = true;
                    let (Some(sid), Some(size)) = (cursor.var(), cursor.var()) else {
                        return ack_eliciting;
                    };
                    let Some(hash) = cursor.take(32) else {
                        return ack_eliciting;
                    };
                    let Some(name_len) = cursor.var() else {
                        return ack_eliciting;
                    };
                    let Some(name) = cursor.take(name_len as usize) else {
                        return ack_eliciting;
                    };
                    let hash_arr: [u8; 32] = hash.try_into().unwrap();
                    let name = String::from_utf8_lossy(name).to_string();
                    self.handle_file_offer(sid as u32, size, hash_arr, &name);
                }

                FrameType::FileAccept => {
                    ack_eliciting = true;
                    let (Some(sid), Some(off)) = (cursor.var(), cursor.var()) else {
                        return ack_eliciting;
                    };
                    self.handle_file_accept(sid as u32, off);
                }

                FrameType::StreamReset => {
                    // Definito dal protocollo ma non ancora cablato: ignorato.
                }
            }
        }

        if let Some(frame) = ack {
            self.process_ack(frame);
        }
        ack_eliciting
    }

    fn handle_stream_data(
        &mut self,
        stream_id: u32,
        offset: u64,
        payload: &[u8],
        events: &mut Vec<Event>,
    ) {
        if self.closed_recv_streams.contains(&stream_id) {
            return; // stream gia' chiuso: duplicato tardivo
        }
        self.recv_streams
            .entry(stream_id)
            .or_insert_with(|| RecvStream::new(stream_id, true, 0));
        let rs = self
            .recv_streams
            .get_mut(&stream_id)
            .expect("appena creato");

        if !rs.reliable {
            events.push(Event::Data(DataEvent {
                conn: self.conn_id,
                stream: stream_id,
                offset,
                data: payload.to_vec(),
            }));
            return;
        }

        let end = offset + payload.len() as u64;
        if end > rs.advertised_max + FLOW_WINDOW {
            self.dbg_drop += 1;
            return; // oltre la tolleranza: si scarta per non far crescere la memoria
        }
        if end <= rs.next_offset {
            return; // duplicato
        }

        if offset > rs.next_offset {
            if rs.pending_bytes + payload.len() as u64 > MAX_PENDING {
                self.dbg_drop += 1;
                return; // pressione: il mittente ritrasmettera'
            }
            if let std::collections::btree_map::Entry::Vacant(e) = rs.pending.entry(offset) {
                e.insert(payload.to_vec());
                rs.pending_bytes += payload.len() as u64;
            }
        } else {
            self.deliver_ordered(stream_id, offset, payload.to_vec(), events);
            self.drain_pending(stream_id, events);
        }

        let mut new_max = None;
        if let Some(rs) = self.recv_streams.get_mut(&stream_id) {
            if rs.next_offset + FLOW_WINDOW / 2 > rs.advertised_max {
                rs.advertised_max = rs.next_offset + FLOW_WINDOW;
                new_max = Some(rs.advertised_max);
            }
        }
        if let Some(max) = new_max {
            self.enqueue_max_stream_data(stream_id, max);
        }
    }

    fn drain_pending(&mut self, stream_id: u32, events: &mut Vec<Event>) {
        loop {
            let next_offset = match self.recv_streams.get(&stream_id) {
                Some(rs) => rs.next_offset,
                None => return,
            };
            let first = match self.recv_streams.get_mut(&stream_id) {
                Some(rs) => match rs.pending.keys().next().copied() {
                    Some(k) if k <= next_offset => {
                        let data = rs.pending.remove(&k).expect("chiave presente");
                        rs.pending_bytes = rs.pending_bytes.saturating_sub(data.len() as u64);
                        Some((k, data))
                    }
                    _ => None,
                },
                None => None,
            };
            let Some((offset, data)) = first else { return };
            if offset + data.len() as u64 <= next_offset {
                continue;
            }
            self.deliver_ordered(stream_id, offset, data, events);
        }
    }

    fn deliver_ordered(
        &mut self,
        stream_id: u32,
        offset: u64,
        data: Vec<u8>,
        events: &mut Vec<Event>,
    ) {
        // File: si scrive su disco e non si emette un evento dati.
        if let Some((outcome_event, _)) = self.write_to_file(stream_id, &data) {
            if let Some(ev) = outcome_event {
                events.push(ev);
            }
            return;
        }

        if let Some(rs) = self.recv_streams.get_mut(&stream_id) {
            rs.next_offset = offset + data.len() as u64;
        }
        events.push(Event::Data(DataEvent {
            conn: self.conn_id,
            stream: stream_id,
            offset,
            data,
        }));
    }

    /// Se lo stream appartiene a un file in ricezione scrive i byte e ritorna l'evento di
    /// completamento (se il file e' finito).
    fn write_to_file(&mut self, stream_id: u32, data: &[u8]) -> Option<(Option<Event>, ())> {
        let has_file = self
            .files_in
            .get(&stream_id)
            .map(|f| f.file.is_some())
            .unwrap_or(false);
        if !has_file {
            return None;
        }

        let (written, final_size, fin_received) = {
            let fs = self.files_in.get_mut(&stream_id)?;
            if let Err(e) = fs.write(data) {
                return Some((
                    Some(Event::Warning(format!("scrittura file fallita: {e}"))),
                    (),
                ));
            }
            let written = fs.written;
            let rs = self.recv_streams.get(&stream_id);
            (
                written,
                rs.map(|r| r.final_size).unwrap_or(0),
                rs.map(|r| r.fin_received).unwrap_or(false),
            )
        };

        if let Some(rs) = self.recv_streams.get_mut(&stream_id) {
            rs.next_offset = written;
        }

        // Il FIN puo' arrivare prima dell'ultimo dato ritrasmesso: ricontrolla qui.
        if fin_received && written >= final_size {
            return Some((self.complete_file(stream_id), ()));
        }
        Some((None, ()))
    }

    fn handle_stream_fin(&mut self, stream_id: u32, final_size: u64, events: &mut Vec<Event>) {
        self.recv_streams
            .entry(stream_id)
            .or_insert_with(|| RecvStream::new(stream_id, true, 0));
        if let Some(rs) = self.recv_streams.get_mut(&stream_id) {
            rs.fin_received = true;
            rs.final_size = final_size;
        }

        let should_complete = self
            .files_in
            .get(&stream_id)
            .map(|fs| fs.written >= final_size)
            .unwrap_or(false);
        if should_complete {
            if let Some(ev) = self.complete_file(stream_id) {
                events.push(ev);
            }
        }
    }

    fn complete_file(&mut self, stream_id: u32) -> Option<Event> {
        let mut fs = self.files_in.remove(&stream_id)?;
        let outcome = fs.finish();
        Some(Event::FileReceived(FileEvent {
            conn: self.conn_id,
            stream: stream_id,
            path: outcome.path,
            size: outcome.size,
            hash_verified: outcome.hash_verified,
            resumed_from: outcome.resumed_from,
        }))
    }

    fn handle_file_offer(&mut self, stream_id: u32, size: u64, hash: [u8; 32], name: &str) {
        if !self.auto_accept_files {
            return;
        }
        let dir = self.download_dir.clone();
        match FileRecvState::prepare(stream_id, size, hash, name, &dir) {
            Ok(fs) => {
                let offset = fs.written;
                self.files_in.insert(stream_id, fs);
                self.recv_streams
                    .insert(stream_id, RecvStream::new(stream_id, true, offset));

                let mut w = FrameWriter::new(16);
                w.byte(FrameType::FileAccept as u8);
                w.var(stream_id as u64);
                w.var(offset);
                self.control.push_back(w.into_vec());
            }
            Err(_) => {
                // Senza ACCEPT il mittente non parte: l'offerta resta in attesa.
            }
        }
    }

    fn handle_file_accept(&mut self, stream_id: u32, offset: u64) {
        let Some(st) = self.files_out.get_mut(&stream_id) else {
            return;
        };
        st.accepted = true;
        st.offset = offset;
        st.file = std::fs::File::open(&st.path).ok();
        if let Some(f) = st.file.as_mut() {
            use std::io::{Seek, SeekFrom};
            let _ = f.seek(SeekFrom::Start(offset));
        }

        self.send_streams
            .entry(stream_id)
            .or_insert_with(|| SendStream::new(stream_id, true));
        if let Some(s) = self.send_streams.get_mut(&stream_id) {
            s.max_offset = offset + FLOW_WINDOW;
            s.next_offset = offset;
        }
    }

    // ------------------------------------------------------------ ack / loss

    fn process_ack(&mut self, frame: AckFrame) {
        let now = Instant::now();
        let mut acked_bytes = 0u64;
        let mut rtt_sample: Option<f64> = None;

        let mut to_ack: Vec<u32> = Vec::new();
        for (low, high) in &frame.ranges {
            let mut pn = *low;
            let mut guard = 0;
            while pn <= *high && guard < 4096 {
                to_ack.push(pn as u32);
                pn += 1;
                guard += 1;
            }
        }
        to_ack.sort_unstable();
        to_ack.dedup();

        for pn in to_ack {
            let Some(p) = self.sent.remove(&pn) else {
                continue;
            };
            acked_bytes += p.size as u64;

            for seg in &p.segments {
                if let Some(s) = self.send_streams.get_mut(&seg.stream_id) {
                    s.in_flight.remove(&seg.offset);
                    s.queued -= seg.data.len() as i64;
                    if seg.offset == s.acked_offset {
                        s.acked_offset = seg.offset + seg.data.len() as u64;
                    }
                }
            }

            for f in &p.frames {
                if f.first().copied() == Some(FrameType::StreamFin as u8) {
                    let mut c = FrameCursor::new(&f[1..]);
                    if let Some(sid) = c.var() {
                        if let Some(s) = self.send_streams.get_mut(&(sid as u32)) {
                            s.fin_acked = true;
                        }
                    }
                }
            }

            if rtt_sample.is_none() && pn as u64 == frame.largest {
                let sample = now.saturating_duration_since(p.sent_at).as_secs_f64() * 1000.0
                    - frame.delay_micros as f64 / 1000.0;
                if sample > 0.0 {
                    rtt_sample = Some(sample);
                }
            }
        }

        if acked_bytes > 0 {
            self.cc.on_ack(acked_bytes);
        }
        if let Some(sample) = rtt_sample {
            self.cc.on_rtt_sample(sample);
            self.pto_backoff = 1.0;
        }

        // Loss detection senza aspettare il timeout.
        let loss_delay = Duration::from_secs_f64((self.cc.srtt_ms.max(1.0) * 9.0 / 8.0) / 1000.0);
        let mut lost: Vec<u32> = Vec::new();
        for (&pn, p) in self.sent.iter() {
            if pn as u64 > frame.largest {
                continue;
            }
            if frame.largest - pn as u64 >= 3
                || now.saturating_duration_since(p.sent_at) > loss_delay
            {
                lost.push(pn);
            }
        }
        for pn in lost {
            self.handle_loss(pn, now);
        }
    }

    fn handle_loss(&mut self, pn: u32, now: Instant) {
        let Some(p) = self.sent.remove(&pn) else {
            return;
        };
        // I byte del pacchetto perso escono dalla finestra: senza, `in_flight` cresce
        // monotonicamente a ogni perdita e il mittente si blocca (bug visto con il 5% di loss).
        self.cc.in_flight = (self.cc.in_flight - p.size as i64).max(0);
        self.cc.on_loss(now);
        self.dbg_lost += 1;

        for seg in p.segments {
            if let Some(s) = self.send_streams.get_mut(&seg.stream_id) {
                s.in_flight.remove(&seg.offset);
                s.retransmit.push_back(seg);
            }
        }
        for f in p.frames {
            self.control.push_back(f);
        }
    }

    // ------------------------------------------------------------ timer

    fn probe_path_mtu(&mut self, ep: &EndpointInner, max_mtu: usize) {
        if !self.established || self.closed || self.send_keys.is_none() {
            return;
        }
        let mut targets = Vec::new();
        if max_mtu >= 1500 {
            targets.push(1500usize);
        }
        if max_mtu > 1500 {
            targets.push(max_mtu);
        }

        let now = Instant::now();
        for target in targets {
            if target <= self.path_mtu {
                continue;
            }
            let body_len = target.saturating_sub(OVERHEAD);
            if body_len < 8 {
                continue;
            }
            let mut w = FrameWriter::new(body_len);
            w.byte(FrameType::Ping as u8);
            w.var(1);
            // PAD da 2 byte: dimensione esatta, senza sforare l'MTU target di un byte.
            while body_len - w.len() >= 2 {
                w.byte(0);
                w.var(0);
            }
            let (packet, _) = self.seal_packet(&w, now);
            ep.send_raw(self.remote, &packet);
            self.packets_sent += 1;
            self.bytes_sent += packet.len() as u64;
        }
    }

    fn tick(&mut self, ep: &EndpointInner, now: Instant) -> Vec<Event> {
        let mut events = Vec::new();
        if !self.established {
            if !self.is_client {
                return events;
            }
            if now.duration_since(self.hs_started) > HANDSHAKE_TIMEOUT {
                self.terminate(ep, "handshake timeout", false);
                return events;
            }
            if now.duration_since(self.last_hello) > HELLO_RETRY {
                self.last_hello = now;
                let hello = self.hello_bytes.clone();
                self.send_handshake_packet(ep, &hello);
            }
            return events;
        }

        self.cleanup_streams();
        self.pump_files(&mut events);

        if let Some((oldest_pn, oldest_at)) = self
            .sent
            .iter()
            .map(|(pn, p)| (*pn, p.sent_at))
            .min_by_key(|(_, at)| *at)
        {
            let pto = self.cc.pto().mul_f64(self.pto_backoff);
            if now.duration_since(oldest_at) > pto {
                self.pto_backoff = (self.pto_backoff * 2.0).min(8.0);
                self.handle_loss(oldest_pn, now);
            }
        }

        if self.ack_pending && now.duration_since(self.largest_recv_at) > DELAYED_ACK {
            self.send_ack_only(ep, now);
        }

        self.refresh_windows_if_needed();
        self.flush_send(ep);
        events
    }

    fn cleanup_streams(&mut self) {
        let Self {
            send_streams,
            files_out,
            recv_streams,
            files_in,
            closed_recv_streams,
            closed_recv_order,
            ..
        } = self;

        let done: Vec<u32> = send_streams
            .values()
            .filter(|s| s.fin_acked && s.queued <= 0)
            .map(|s| s.id)
            .collect();
        for id in done {
            send_streams.remove(&id);
            files_out.remove(&id);
        }

        let done: Vec<u32> = recv_streams
            .values()
            .filter(|r| {
                r.fin_received
                    && r.next_offset >= r.final_size
                    && r.pending.is_empty()
                    && !files_in.contains_key(&r.id)
            })
            .map(|r| r.id)
            .collect();
        for id in done {
            recv_streams.remove(&id);
            closed_recv_streams.insert(id);
            closed_recv_order.push_back(id);
            while closed_recv_order.len() > 4096 {
                if let Some(old) = closed_recv_order.pop_front() {
                    closed_recv_streams.remove(&old);
                }
            }
        }
    }

    /// Riannuncia la finestra di ricezione quando si sta esaurendo: senza, se il mittente si
    /// ferma esattamente al limite non arriva piu' dato e nessuno sblocca nulla.
    fn refresh_windows_if_needed(&mut self) {
        let updates: Vec<(u32, u64)> = self
            .recv_streams
            .values()
            .filter(|rs| rs.advertised_max.saturating_sub(rs.next_offset) <= FLOW_WINDOW / 4)
            .map(|rs| (rs.id, rs.next_offset + FLOW_WINDOW))
            .collect();

        for (id, max) in updates {
            if let Some(rs) = self.recv_streams.get_mut(&id) {
                rs.advertised_max = max;
            }
            self.enqueue_max_stream_data(id, max);
        }
    }

    fn enqueue_max_stream_data(&mut self, stream_id: u32, max: u64) {
        let mut w = FrameWriter::new(16);
        w.byte(FrameType::MaxStreamData as u8);
        w.var(stream_id as u64);
        w.var(max);
        self.control.push_back(w.into_vec());
    }

    fn pump_files(&mut self, events: &mut Vec<Event>) {
        let self_mss = self.mss();
        let segment_size = (self_mss - 16).max(64);
        let Self {
            files_out,
            send_streams,
            conn_id,
            ..
        } = self;

        for st in files_out.values_mut() {
            if !st.accepted || st.file.is_none() || st.finished {
                continue;
            }
            let Some(s) = send_streams.get_mut(&st.stream_id) else {
                continue;
            };

            let mut budget = 256 * 1024usize;
            let mut buf = vec![0u8; segment_size];

            while budget > 0 && !s.fin_queued && (s.queued as u64) < FLOW_WINDOW {
                if s.next_offset + segment_size as u64 > s.max_offset {
                    break; // flow control del ricevente
                }
                let read = match st.file.as_mut() {
                    Some(f) => {
                        use std::io::Read;
                        f.read(&mut buf).unwrap_or(0)
                    }
                    None => 0,
                };
                if read == 0 {
                    s.fin_queued = true;
                    s.fin_offset = s.next_offset;
                    st.finished = true;
                    st.file = None;
                    events.push(Event::FileSent(FileSentEvent {
                        conn: *conn_id,
                        stream: st.stream_id,
                        bytes: s.next_offset - st.offset,
                    }));
                    break;
                }
                s.queue(s.next_offset, buf[..read].to_vec());
                budget = budget.saturating_sub(read);
            }
        }
    }

    fn terminate(&mut self, ep: &EndpointInner, reason: &str, notify_peer: bool) {
        if self.closed {
            return;
        }
        if notify_peer && self.established && self.send_keys.is_some() {
            let mut w = FrameWriter::new(2);
            w.byte(FrameType::Close as u8);
            self.control.push_back(w.into_vec());
            self.flush_send(ep);
        }
        self.closed = true;
        self.established = false;
        self.close_reason = Some(reason.to_string());
        self.files_out.clear();
        self.files_in.clear();
    }

    fn terminate_from_peer(&mut self, reason: &str) {
        if self.closed {
            return;
        }
        self.closed = true;
        self.established = false;
        self.close_reason = Some(reason.to_string());
        self.files_out.clear();
        self.files_in.clear();
    }

    // ------------------------------------------------------------ ACK frame

    fn write_ack_frame(&self, w: &mut FrameWriter, now: Instant) {
        if !self.has_received {
            return;
        }

        let mut ranges: Vec<(u64, u64)> = Vec::new();
        let mut high = self.largest_recv_pn as u64;
        let mut low = high;
        let mut first = true;

        for &pn in self.received.iter().rev() {
            let pn = pn as u64;
            if first {
                if pn != high {
                    continue;
                }
                first = false;
                continue;
            }
            if pn + 1 == low {
                low = pn;
                continue;
            }
            ranges.push((low, high));
            if ranges.len() >= 8 {
                break;
            }
            high = pn;
            low = pn;
        }
        ranges.push((low, high));

        let delay = now
            .saturating_duration_since(self.largest_recv_at)
            .as_micros() as u64;

        // Formato QUIC-like, con la **lunghezza del primo range**: senza, chi decodifica deve
        // indovinare dove finisce la testa (l'encoder C# la omette e il suo decoder legge i range
        // successivi spostati in alto di `len0`, ackando pacchetti mai ricevuti).
        w.byte(FrameType::Ack as u8);
        w.var(ranges[0].1);
        w.var(delay);
        w.var((ranges.len() - 1) as u64);
        w.var(ranges[0].1 - ranges[0].0);
        let mut prev_low = ranges[0].0;
        for r in &ranges[1..] {
            w.var(prev_low.saturating_sub(r.1).saturating_sub(2));
            w.var(r.1 - r.0);
            prev_low = r.0;
        }
    }
}

fn write_stream_frame(w: &mut FrameWriter, stream_id: u32, seg: &Segment) {
    w.byte(FrameType::StreamData as u8);
    w.var(stream_id as u64);
    w.var(seg.offset);
    w.var(seg.data.len() as u64);
    w.bytes(&seg.data);
}
