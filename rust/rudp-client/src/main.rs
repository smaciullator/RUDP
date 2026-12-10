//! Client console RUDP v2.
//!
//! ```text
//! rudp-client --run-server <porta> [--nsec <nsec>] [--federate <npub@ip:porta>]
//! rudp-client --nsec <nsec> --server <npub@ip:porta> [--server ...] [--port <porta>]
//!             [--grant <npub>] [--peer <npub>] [--send "testo"] [--file <percorso>]
//! ```
//!
//! Se `--nsec` manca l'identita' e' effimera e cambia a ogni avvio: in produzione va fissata.

use rudp_core::signaling::server_ref;
use rudp_core::signaling::ServerRef;
use rudp_core::{Event, Npub, Nsec};
use rudp_signaling::{
    PeerSession, PeerSessionConfig, ServerConfig, SessionConfig, SignalingServerHost,
};
use std::time::Duration;

fn main() {
    if let Err(e) = run() {
        eprintln!("errore: {e}");
        std::process::exit(1);
    }
}

fn usage() -> String {
    "uso: rudp-client --nsec <nsec> --server <npub@ip:porta> [--port <porta>] \
     [--grant <npub>] [--peer <npub>] [--send <testo>] [--file <percorso>]\n     \
     rudp-client --run-server <porta> [--nsec <nsec>] [--federate <npub@ip:porta>]"
        .to_string()
}

fn run() -> Result<(), String> {
    let args: Vec<String> = std::env::args().skip(1).collect();

    // `--npub <nsec>`: deriva l'npub e esce (utile per configurare gli altri peer).
    if let Some(pos) = args.iter().position(|a| a == "--npub") {
        let text = args
            .get(pos + 1)
            .ok_or_else(|| "--npub: manca l'nsec".to_string())?;
        let nsec = Nsec::from_bech32(text).map_err(|e| format!("--npub: nsec non valido: {e}"))?;
        println!("{}", nsec.npub());
        return Ok(());
    }

    let mut nsec_text: Option<String> = None;
    let mut servers: Vec<ServerRef> = Vec::new();
    let mut federate: Vec<ServerRef> = Vec::new();
    let mut grant: Option<String> = None;
    let mut peer: Option<String> = None;
    let mut send_text: Option<String> = None;
    let mut file: Option<String> = None;
    let mut local_port: u16 = 0;
    let mut run_server: Option<u16> = None;

    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        let next = |i: &mut usize| -> Result<String, String> {
            *i += 1;
            args.get(*i)
                .cloned()
                .ok_or_else(|| format!("{arg}: manca il valore"))
        };
        match arg {
            "--nsec" => nsec_text = Some(next(&mut i)?),
            "--server" => servers.push(
                server_ref::parse(&next(&mut i)?)?
                    .ok_or_else(|| "--server: valore vuoto".to_string())?,
            ),
            "--federate" => federate.push(
                server_ref::parse(&next(&mut i)?)?
                    .ok_or_else(|| "--federate: valore vuoto".to_string())?,
            ),
            "--grant" => grant = Some(next(&mut i)?),
            "--peer" => peer = Some(next(&mut i)?),
            "--send" => send_text = Some(next(&mut i)?),
            "--file" => file = Some(next(&mut i)?),
            "--port" => local_port = next(&mut i)?.parse().map_err(|_| "porta non valida")?,
            "--run-server" => {
                run_server = Some(next(&mut i)?.parse().map_err(|_| "porta non valida")?)
            }
            "--help" | "-h" => {
                println!("{}", usage());
                return Ok(());
            }
            other => return Err(format!("argomento sconosciuto: {other}\n{}", usage())),
        }
        i += 1;
    }

    let nsec = match &nsec_text {
        Some(text) => Nsec::from_bech32(text).map_err(|e| format!("--nsec non valido: {e}"))?,
        None => {
            let nsec = Nsec::generate();
            println!("[identita'] effimera: {}", nsec.to_bech32());
            nsec
        }
    };

    // ------------------------------------------------------------- signaling server
    if let Some(port) = run_server {
        let mut cfg = ServerConfig::new(port);
        cfg.nsec = Some(nsec);
        cfg.federation = federate;
        let host = SignalingServerHost::start(cfg)?;
        let host_npub = host.npub();
        host.on_log(|m| println!("[server] {m}"));
        println!(
            "signaling v2 in ascolto sulla porta {}, npub {host_npub}",
            host.port()
        );
        loop {
            std::thread::sleep(Duration::from_secs(3600));
        }
    }

    if servers.is_empty() {
        return Err(format!(
            "serve almeno un --server <npub@ip:porta>\n{}",
            usage()
        ));
    }

    // ------------------------------------------------------------- peer
    let mut session_cfg = SessionConfig::new(local_port);
    session_cfg.nsec = Some(nsec.clone());
    let session = PeerSession::start(PeerSessionConfig {
        session: session_cfg,
        servers,
        publish_public: true,
    })?;

    let me = session.npub();
    println!("npub locale: {me}");
    println!("endpoint locale: 0.0.0.0:{}", session.port());
    println!(
        "endpoint osservati: {:?}",
        session.signaling.observed_endpoints()
    );

    session.signaling.on_log(|m| println!("[signaling] {m}"));
    session.connector.on_log(|m| println!("[connector] {m}"));
    session.connector.on_connection_established(|conn| {
        println!(
            "[peer] connesso: {} da {} mtu={}",
            conn.remote_npub()
                .map(|n| n.to_string())
                .unwrap_or_default(),
            conn.remote_addr(),
            conn.path_mtu()
        )
    });

    if let Some(text) = grant {
        let npub = Npub::from_bech32(&text).map_err(|e| format!("--grant non valido: {e}"))?;
        session.grant(npub);
        println!("[grant] connessione concessa a {npub}");
    }

    if let Some(text) = peer {
        let npub = Npub::from_bech32(&text).map_err(|e| format!("--peer non valido: {e}"))?;
        match session.connect(npub, Duration::from_secs(20)) {
            Ok(conn) => {
                println!("[peer] connesso a {npub} ({})", conn.remote_addr());
                if let Some(text) = send_text {
                    let ok = session.send(&conn, text.as_bytes());
                    println!(
                        "[send] {} byte {}",
                        text.len(),
                        if ok { "inviati" } else { "rifiutati" }
                    );
                }
                if let Some(path) = file {
                    let name = std::path::Path::new(&path)
                        .file_name()
                        .map(|n| n.to_string_lossy().to_string());
                    match conn.send_file(&path, name.as_deref()) {
                        Ok(stream) => println!("[send] file {path} accodato sullo stream {stream}"),
                        Err(e) => println!("[send] file fallito: {e}"),
                    }
                }
            }
            Err(e) => println!("[peer] connessione fallita: {e}"),
        }
    }

    println!("in ascolto (Ctrl+C per uscire)");
    loop {
        match session.recv_timeout(Duration::from_millis(500)) {
            Some(Event::Data(d)) => {
                let preview =
                    String::from_utf8_lossy(&d.data[..d.data.len().min(120)]).replace('\n', " ");
                println!(
                    "[data] stream {} offset {}: {} byte | {preview}",
                    d.stream,
                    d.offset,
                    d.data.len()
                );
            }
            Some(Event::FileReceived(f)) => println!(
                "[file] {} ({} byte, hash ok={})",
                f.path.display(),
                f.size,
                f.hash_verified
            ),
            Some(Event::Closed { conn, reason }) => println!("[peer] {conn:#x} chiuso: {reason}"),
            Some(Event::Warning(w)) => println!("[warning] {w}"),
            Some(Event::Connected(_)) | Some(Event::FileSent(_)) | None => {}
        }
    }
}
