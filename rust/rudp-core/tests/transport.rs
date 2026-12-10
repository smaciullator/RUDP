//! Verifica di integrazione su loopback: integrita' byte-per-byte, perdita simulata, modalita'
//! stream, trasferimento file con ripresa, rifiuto dell'identita' attesa.
//!
//! E' la stessa suite che la libreria C# usa come gate (`RUDPV2Probe` / `RUDPV2FileProbe`), ridotta
//! a quello che il trasporto deve garantire: se questi test passano, il protocollo consegna i byte.

use rudp_core::{Connection, Endpoint, EndpointConfig, Event, Npub, Nsec};
use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::mpsc::Receiver;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const CONNECT_TIMEOUT: Duration = Duration::from_secs(5);

#[derive(Default)]
struct Collected {
    data: HashMap<u32, Vec<u8>>,
    offsets: HashMap<u32, Vec<u64>>,
    files: Vec<ReceivedFile>,
    connected: Vec<Connection>,
    closed: Vec<String>,
}

#[derive(Debug, Clone)]
#[allow(dead_code)]
struct ReceivedFile {
    stream: u32,
    path: PathBuf,
    size: u64,
    verified: bool,
    resumed_from: u64,
}

fn spawn_collector(rx: Receiver<Event>) -> Arc<Mutex<Collected>> {
    let shared = Arc::new(Mutex::new(Collected::default()));
    let sink = Arc::clone(&shared);
    std::thread::spawn(move || {
        for event in rx {
            let mut c = sink.lock().unwrap();
            match event {
                Event::Connected(conn) => c.connected.push(conn),
                Event::Data(d) => {
                    assert_eq!(
                        d.offset,
                        c.data.entry(d.stream).or_default().len() as u64,
                        "consegna affidabile in ordine"
                    );
                    c.offsets.entry(d.stream).or_default().push(d.offset);
                    c.data
                        .get_mut(&d.stream)
                        .unwrap()
                        .extend_from_slice(&d.data);
                }
                Event::FileReceived(f) => c.files.push(ReceivedFile {
                    stream: f.stream,
                    path: f.path,
                    size: f.size,
                    verified: f.hash_verified,
                    resumed_from: f.resumed_from,
                }),
                Event::Closed { reason, .. } => c.closed.push(reason),
                _ => {}
            }
        }
    });
    shared
}

fn wait_until<F: FnMut() -> bool>(timeout: Duration, mut condition: F) -> bool {
    let deadline = Instant::now() + timeout;
    while Instant::now() < deadline {
        if condition() {
            return true;
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    condition()
}

fn payload(size: usize, seed: u8) -> Vec<u8> {
    let mut out = Vec::with_capacity(size);
    let mut x = seed as u32 | 1;
    for _ in 0..size {
        x = x.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
        out.push((x >> 16) as u8);
    }
    out
}

#[allow(dead_code)]
struct Pair {
    server: Endpoint,
    client: Endpoint,
    server_events: Arc<Mutex<Collected>>,
    client_events: Arc<Mutex<Collected>>,
    conn: Connection,
    server_addr: SocketAddr,
}

/// Il socket e' bound su 0.0.0.0: la destinazione dei test e' il loopback esplicito.
fn loopback(ep: &Endpoint) -> SocketAddr {
    SocketAddr::from(([127, 0, 0, 1], ep.local_addr().expect("local addr").port()))
}

fn connect_pair(server_cfg: EndpointConfig) -> Pair {
    let server = Endpoint::bind(server_cfg).expect("bind server");
    let server_addr = loopback(&server);
    let server_events = spawn_collector(server.start().expect("start server"));

    let client = Endpoint::bind(EndpointConfig::new(0)).expect("bind client");
    let client_events = spawn_collector(client.start().expect("start client"));

    let conn = client
        .connect(server_addr, Some(server.npub()), CONNECT_TIMEOUT)
        .expect("handshake");

    Pair {
        server,
        client,
        server_events,
        client_events,
        conn,
        server_addr,
    }
}

#[test]
fn reliable_stream_is_byte_exact_for_several_sizes() {
    let pair = connect_pair(EndpointConfig::new(0).with_max_mtu(9000));
    assert_eq!(pair.conn.remote_npub(), Some(pair.server.npub()));

    for (size, seed) in [(1usize, 1u8), (100 * 1024, 2), (5 * 1024 * 1024, 3)] {
        let data = payload(size, seed);
        let stream = pair.conn.open_stream(true).expect("stream");
        assert!(pair.conn.send(stream, &data), "send {size} B");
        pair.conn.close_stream(stream);

        let sink = Arc::clone(&pair.server_events);
        let ok = wait_until(Duration::from_secs(60), || {
            let c = sink.lock().unwrap();
            c.data.get(&stream).map(|b| b.len()).unwrap_or(0) >= size
        });
        assert!(
            ok,
            "timeout ricevendo {size} byte (stato: {})",
            pair.conn.debug_state()
        );

        let got = pair.server_events.lock().unwrap();
        assert_eq!(
            got.data.get(&stream).unwrap(),
            &data,
            "contenuto identico a {size} B"
        );
    }

    let stats = pair.conn.stats();
    assert!(stats.packets_sent > 0 && stats.bytes_sent > 0);
    println!(
        "reliable: {} pkt inviati, {} B, mtu {}",
        stats.packets_sent, stats.bytes_sent, stats.path_mtu
    );
}

#[test]
fn survives_simulated_receive_loss() {
    // Il ricevente scarta il 5% dei datagrammi: la ritrasmissione deve recuperarli tutti.
    let mut cfg = EndpointConfig::new(0).with_max_mtu(1500);
    cfg.simulated_rx_loss = 0.05;
    let pair = connect_pair(cfg);

    let data = payload(1024 * 1024, 7);
    let stream = pair.conn.open_stream(true).expect("stream");
    assert!(pair.conn.send(stream, &data));
    pair.conn.close_stream(stream);

    let sink = Arc::clone(&pair.server_events);
    let ok = wait_until(Duration::from_secs(60), || {
        let c = sink.lock().unwrap();
        c.data.get(&stream).map(|b| b.len()).unwrap_or(0) >= data.len()
    });
    assert!(
        ok,
        "con il 5% di perdita il trasferimento non si e' completato: {}",
        pair.conn.debug_state()
    );
    assert_eq!(
        pair.server_events
            .lock()
            .unwrap()
            .data
            .get(&stream)
            .unwrap(),
        &data,
        "integrita' con perdita simulata"
    );
}

#[test]
fn stream_mode_delivers_with_offsets() {
    let pair = connect_pair(EndpointConfig::new(0));
    let data = payload(64 * 1024, 11);

    // Stream 1 dichiarato senza ack anche in ricezione (il filo non porta il flag).
    let stream = pair.conn.open_stream(false).expect("stream");
    assert!(pair.conn.send_unreliable(stream, &data));

    let sink = Arc::clone(&pair.server_events);
    let ok = wait_until(Duration::from_secs(10), || {
        let c = sink.lock().unwrap();
        c.data.get(&stream).map(|b| b.len()).unwrap_or(0) >= data.len()
    });
    assert!(ok, "stream mode incompleto: {}", pair.conn.debug_state());

    let got = pair.server_events.lock().unwrap();
    assert_eq!(got.data.get(&stream).unwrap(), &data);
    assert!(got
        .offsets
        .get(&stream)
        .map(|o| o.len() > 1)
        .unwrap_or(false));
}

#[test]
fn rejects_unexpected_identity() {
    let server = Endpoint::bind(EndpointConfig::new(0)).expect("bind");
    let addr = loopback(&server);
    let _events = server.start().unwrap();

    let client = Endpoint::bind(EndpointConfig::new(0)).expect("bind");
    let _client_events = client.start().unwrap();

    let wrong = Nsec::generate().npub();
    let started = Instant::now();
    let result = client.connect(addr, Some(wrong), Duration::from_secs(2));
    assert!(result.is_err(), "un ACCEPT con npub diverso va rifiutato");
    assert!(started.elapsed() >= Duration::from_millis(500));

    // con l'identita' giusta la stessa connessione funziona
    let conn = client
        .connect(addr, Some(server.npub()), CONNECT_TIMEOUT)
        .expect("connessione con npub corretto");
    assert_eq!(conn.remote_npub(), Some(server.npub()));
}

#[test]
fn file_transfer_and_resume() {
    let dir = std::env::temp_dir().join(format!("rudp_it_files_{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let size = 1024 * 1024;
    let data = payload(size, 21);
    let source = dir.join("sorgente.bin");
    std::fs::write(&source, &data).unwrap();
    let hash = sha256(&data);

    let download = dir.join("download");
    let pair = connect_pair(EndpointConfig::new(0).with_download_dir(&download));

    pair.conn
        .send_file(&source, Some("ricevuto.bin"))
        .expect("send_file");

    let sink = Arc::clone(&pair.server_events);
    assert!(
        wait_until(Duration::from_secs(60), || !sink
            .lock()
            .unwrap()
            .files
            .is_empty()),
        "file non ricevuto: {}",
        pair.conn.debug_state()
    );
    let received = pair.server_events.lock().unwrap().files[0].clone();
    assert!(received.verified, "sha256 verificato");
    assert_eq!(received.size, size as u64, "dimensione ricevuta");
    assert_eq!(received.resumed_from, 0);
    assert_eq!(std::fs::read(&received.path).unwrap(), data);

    // ---- ripresa: si pre-seminano i primi 500 KB e i metadati corretti
    let resume_from = 500_000usize;
    let final_path = download.join("ripreso.bin");
    let part = PathBuf::from(format!("{}.part", final_path.display()));
    let meta = PathBuf::from(format!("{}.meta", part.display()));
    std::fs::remove_file(&received.path).ok();
    std::fs::write(&part, &data[..resume_from]).unwrap();
    std::fs::write(
        &meta,
        format!("size={size}\nsha256={}\n", hex::encode(hash)),
    )
    .unwrap();

    pair.conn
        .send_file(&source, Some("ripreso.bin"))
        .expect("send_file");

    let sink = Arc::clone(&pair.server_events);
    assert!(
        wait_until(Duration::from_secs(60), || sink.lock().unwrap().files.len()
            >= 2),
        "secondo file non ricevuto: {}",
        pair.conn.debug_state()
    );
    let resumed = pair.server_events.lock().unwrap().files[1].clone();
    assert_eq!(
        resumed.resumed_from, resume_from as u64,
        "ripreso dal .part"
    );
    assert!(resumed.verified, "sha256 verificato dopo la ripresa");
    assert_eq!(std::fs::read(&resumed.path).unwrap(), data);

    // ---- un `.part` di un altro file non deve essere ripreso
    let other_part = PathBuf::from(format!("{}.part", download.join("altro.bin").display()));
    let other_meta = PathBuf::from(format!("{}.meta", other_part.display()));
    std::fs::write(&other_part, b"spazzatura di un altro trasferimento").unwrap();
    std::fs::write(&other_meta, "size=999\nsha256=00\n").unwrap();

    pair.conn
        .send_file(&source, Some("altro.bin"))
        .expect("send_file");
    let sink = Arc::clone(&pair.server_events);
    assert!(
        wait_until(Duration::from_secs(60), || sink.lock().unwrap().files.len()
            >= 3),
        "terzo file non ricevuto: {}",
        pair.conn.debug_state()
    );
    let fresh = pair.server_events.lock().unwrap().files[2].clone();
    assert_eq!(fresh.resumed_from, 0, "metadati non coerenti -> da zero");
    assert!(fresh.verified);
    assert_eq!(std::fs::read(&fresh.path).unwrap(), data);

    pair.server.shutdown();
    pair.client.shutdown();
    std::fs::remove_dir_all(&dir).ok();
}

#[test]
fn close_is_reported_to_the_peer() {
    let pair = connect_pair(EndpointConfig::new(0));
    let id = pair.conn.id();
    pair.conn.close("test done");

    let sink = Arc::clone(&pair.server_events);
    let ok = wait_until(Duration::from_secs(5), || {
        let c = sink.lock().unwrap();
        c.closed.iter().any(|r| r.contains("peer close"))
    });
    assert!(ok, "il peer non ha visto la chiusura ({id:#x})");
    assert!(pair.conn.closed());
}

fn sha256(data: &[u8]) -> [u8; 32] {
    use sha2::{Digest, Sha256};
    Sha256::digest(data).into()
}

#[test]
fn npub_helpers_are_interchangeable() {
    let nsec = Nsec::generate();
    let as_hex = nsec.npub().to_hex();
    let from_hex = Npub::from_hex(&as_hex).unwrap();
    assert_eq!(from_hex, nsec.npub());
    assert!(from_hex.to_bech32().starts_with("npub1"));
}
