//! Signaling server RUDP v2.
//!
//! ```text
//! rudp-signaling-server --port 40001 [--nsec nsec1...] [--federate npub@ip:porta ...]
//! ```
//!
//! La federazione e' una **full mesh**: ogni server elenca tutti gli altri. L'identita' del
//! federato e' verificata nell'handshake (un IP giusto con npub sbagliato non entra). Se `--nsec`
//! manca l'identita' e' effimera: anche i peer vanno riconfigurati a ogni riavvio.

use rudp_core::signaling::server_ref;
use rudp_core::signaling::ServerRef;
use rudp_core::Nsec;
use rudp_signaling::{ServerConfig, SignalingServerHost};
use std::time::Duration;

fn usage() -> &'static str {
    "uso: rudp-signaling-server --port <porta> [--nsec <nsec>] [--federate <npub@ip:porta> ...]"
}

fn main() {
    if let Err(e) = run() {
        eprintln!("errore: {e}\n{}", usage());
        std::process::exit(1);
    }
}

fn run() -> Result<(), String> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut port: u16 = 0;
    let mut nsec_text: Option<String> = None;
    let mut federation: Vec<ServerRef> = Vec::new();

    let mut i = 0;
    while i < args.len() {
        let arg = args[i].clone();
        let value = |offset: usize| -> Result<String, String> {
            args.get(i + offset)
                .cloned()
                .ok_or_else(|| format!("{arg}: manca il valore"))
        };
        match arg.as_str() {
            "--port" => {
                port = value(1)?.parse().map_err(|_| "porta non valida")?;
                i += 1;
            }
            "--nsec" => {
                nsec_text = Some(value(1)?);
                i += 1;
            }
            "--federate" => {
                federation.push(
                    server_ref::parse(&value(1)?)?
                        .ok_or_else(|| "--federate: valore vuoto".to_string())?,
                );
                i += 1;
            }
            "--help" | "-h" => {
                println!("{}", usage());
                std::process::exit(0);
            }
            other => return Err(format!("argomento sconosciuto: {other}")),
        }
        i += 1;
    }

    if port == 0 {
        return Err("--port obbligatorio".into());
    }

    let nsec = match nsec_text {
        Some(text) => Nsec::from_bech32(&text).map_err(|e| format!("--nsec non valido: {e}"))?,
        None => {
            let nsec = Nsec::generate();
            println!("[identita'] effimera: {}", nsec.to_bech32());
            nsec
        }
    };

    let mut cfg = ServerConfig::new(port);
    cfg.nsec = Some(nsec);
    cfg.federation = federation;
    let host = SignalingServerHost::start(cfg)?;

    host.on_log(|m| println!("{m}"));
    println!("NPUB={}", host.npub());
    println!("in ascolto su 0.0.0.0:{port} (Ctrl+C per uscire)");

    loop {
        std::thread::sleep(Duration::from_secs(3600));
    }
}
