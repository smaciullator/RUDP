//! Peer di interoperabilita': si confronta con `interop_cs` (che usa `RUDP.V2` C#).
//!
//! ```text
//! cargo run --release --example interop_peer -- serve 40100 [cartellaDownload] [byteAttesi]
//! cargo run --release --example interop_peer -- connect 127.0.0.1:40100 <npub> <byte> [file]
//! ```
//!
//! Stampa righe `chiave=valore`: `PAYLOAD_SHA` (cosa manda), `RESULT_DATA` (cosa e' arrivato, con
//! sha256) e `RESULT_FILE` (file ricevuto + verifica). Confrontando i due lati si dimostra che i due
//! stack si parlano.

use rudp_core::{Endpoint, EndpointConfig, Event};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::io::Write;
use std::sync::mpsc::RecvTimeoutError;
use std::time::{Duration, Instant};

fn hex(b: &[u8]) -> String {
    b.iter().map(|x| format!("{x:02x}")).collect()
}

fn sha256(data: &[u8]) -> String {
    hex(&Sha256::digest(data))
}

fn random_bytes(n: usize) -> Vec<u8> {
    let mut out = vec![0u8; n];
    rand::RngCore::fill_bytes(&mut rand::thread_rng(), &mut out);
    out
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mode = args.get(1).map(String::as_str).unwrap_or("serve");

    match mode {
        "serve" => serve(&args),
        "connect" => connect(&args),
        other => {
            eprintln!("modalita' sconosciuta: {other} (serve|connect)");
            std::process::exit(2);
        }
    }
}

fn serve(args: &[String]) {
    let port: u16 = args.get(2).and_then(|v| v.parse().ok()).unwrap_or(40100);
    let dir = args.get(3).cloned().unwrap_or_else(|| {
        std::env::temp_dir()
            .join("rudp_interop_dl")
            .display()
            .to_string()
    });
    let expected: usize = args
        .get(4)
        .and_then(|v| v.parse().ok())
        .unwrap_or(2 * 1024 * 1024);

    let ep = Endpoint::bind(
        EndpointConfig::new(port)
            .with_max_mtu(1500)
            .with_download_dir(&dir),
    )
    .expect("bind");
    let events = ep.start().expect("start");
    let addr = ep.local_addr().expect("addr");

    println!("NPUB={}", ep.npub());
    println!("ADDR=127.0.0.1:{}", addr.port());
    std::io::stdout().flush().ok();

    let started = Instant::now();
    let mut acc: HashMap<u32, Vec<u8>> = HashMap::new();
    let mut file_done = false;

    while started.elapsed() < Duration::from_secs(90) {
        match events.recv_timeout(Duration::from_millis(500)) {
            Ok(Event::Connected(conn)) => {
                println!(
                    "CONNECTED remote={} id={:#x}",
                    conn.remote_npub()
                        .map(|n| n.to_string())
                        .unwrap_or_default(),
                    conn.id()
                );
                std::io::stdout().flush().ok();
            }
            Ok(Event::Data(d)) => {
                let buf = acc.entry(d.stream).or_default();
                buf.extend_from_slice(&d.data);
                if buf.len() >= expected {
                    println!("RESULT_DATA bytes={} sha256={}", buf.len(), sha256(buf));
                    std::io::stdout().flush().ok();
                    buf.clear();
                }
            }
            Ok(Event::FileReceived(f)) => {
                println!(
                    "RESULT_FILE path={} size={} verified={} exists={}",
                    f.path.display(),
                    f.size,
                    f.hash_verified,
                    f.path.exists()
                );
                std::io::stdout().flush().ok();
                file_done = true;
            }
            Ok(Event::Closed { reason, .. }) => {
                println!("CLOSED reason={reason}");
                std::io::stdout().flush().ok();
            }
            Ok(_) => {}
            Err(RecvTimeoutError::Timeout) => {
                if file_done {
                    break;
                }
            }
            Err(RecvTimeoutError::Disconnected) => break,
        }
    }

    println!("SERVER_STOP");
    ep.shutdown();
}

fn connect(args: &[String]) {
    let addr: std::net::SocketAddr = args
        .get(2)
        .and_then(|v| v.parse().ok())
        .expect("addr ip:porta");
    let npub =
        rudp_core::Npub::from_bech32(args.get(3).map(String::as_str).unwrap_or("")).expect("npub");
    let bytes: usize = args
        .get(4)
        .and_then(|v| v.parse().ok())
        .unwrap_or(2 * 1024 * 1024);
    let file = args.get(5).cloned();

    let ep = Endpoint::bind(EndpointConfig::new(0).with_max_mtu(1500)).expect("bind");
    let events = ep.start().expect("start");
    println!("NPUB={}", ep.npub());

    let conn = ep
        .connect(addr, Some(npub), Duration::from_secs(8))
        .expect("connect");
    println!("CONNECTED mtu={}", conn.path_mtu());

    let payload = random_bytes(bytes);
    println!("PAYLOAD_SHA={}", sha256(&payload));

    let stream = conn.open_stream(true).expect("stream");
    let start = Instant::now();
    assert!(conn.send(stream, &payload), "send");
    conn.close_stream(stream);

    if let Some(path) = file {
        let name = std::path::Path::new(&path)
            .file_name()
            .map(|n| n.to_string_lossy().to_string())
            .unwrap_or_else(|| "file.bin".to_string());
        let mut file_bytes = Vec::new();
        std::io::Read::read_to_end(
            &mut std::fs::File::open(&path).expect("open file"),
            &mut file_bytes,
        )
        .expect("read");
        conn.send_file(&path, Some(&name)).expect("send_file");
        println!(
            "FILE_QUEUED bytes={} sha={}",
            file_bytes.len(),
            sha256(&file_bytes)
        );
    }

    // Attende che i byte siano confermati (in volo zero) e lascia arrivare l'ultimo ACK del file.
    while start.elapsed() < Duration::from_secs(40) {
        let st = conn.stats();
        if st.bytes_in_flight <= 0.0 && st.packets_in_memory == 0 {
            break;
        }
        std::thread::sleep(Duration::from_millis(20));
    }
    if let Ok(ev) = events.recv_timeout(Duration::from_secs(3)) {
        println!("LAST_EVENT={ev:?}");
    }
    std::thread::sleep(Duration::from_millis(1500));

    let st = conn.stats();
    println!("SENT packets={} bytes={}", st.packets_sent, st.bytes_sent);
    conn.close("interop done");
    std::thread::sleep(Duration::from_millis(300));
    ep.shutdown();
}
