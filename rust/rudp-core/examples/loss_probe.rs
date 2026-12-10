//! Sonda diagnostica: trasferimento con perdita simulata, stato dei due lati ogni 500 ms.
//!
//! `cargo run --release --example loss_probe -- [loss] [bytes]`

use rudp_core::{Connection, Endpoint, EndpointConfig, Event};
use std::collections::HashMap;
use std::sync::mpsc::Receiver;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

#[derive(Default)]
struct Sink {
    data: HashMap<u32, usize>,
    events: usize,
}

fn collector(rx: Receiver<Event>, sink: Arc<Mutex<Sink>>) -> Arc<Mutex<Vec<Connection>>> {
    let conns = Arc::new(Mutex::new(Vec::new()));
    let conns2 = Arc::clone(&conns);
    std::thread::spawn(move || {
        for ev in rx {
            let mut s = sink.lock().unwrap();
            match ev {
                Event::Connected(c) => conns2.lock().unwrap().push(c),
                Event::Data(d) => {
                    *s.data.entry(d.stream).or_default() += d.data.len();
                    s.events += 1;
                }
                other => println!("event: {other:?}"),
            }
        }
    });
    conns
}

fn main() {
    let loss: f64 = std::env::args()
        .nth(1)
        .and_then(|v| v.parse().ok())
        .unwrap_or(0.05);
    let size: usize = std::env::args()
        .nth(2)
        .and_then(|v| v.parse().ok())
        .unwrap_or(1024 * 1024);

    let mtu: usize = std::env::args()
        .nth(3)
        .and_then(|v| v.parse().ok())
        .unwrap_or(1500);
    let mut cfg = EndpointConfig::new(0).with_max_mtu(mtu);
    cfg.simulated_rx_loss = loss;

    let server = Endpoint::bind(cfg).unwrap();
    let addr = std::net::SocketAddr::from(([127, 0, 0, 1], server.local_addr().unwrap().port()));
    let server_sink = Arc::new(Mutex::new(Sink::default()));
    let server_conns = collector(server.start().unwrap(), Arc::clone(&server_sink));

    let client = Endpoint::bind(EndpointConfig::new(0)).unwrap();
    let client_sink = Arc::new(Mutex::new(Sink::default()));
    let _client_conns = collector(client.start().unwrap(), Arc::clone(&client_sink));

    let start = Instant::now();
    let conn = client
        .connect(addr, Some(server.npub()), Duration::from_secs(5))
        .unwrap();
    println!("handshake in {} ms", start.elapsed().as_millis());

    let data: Vec<u8> = (0..size).map(|i| (i % 251) as u8).collect();
    let stream = conn.open_stream(true).unwrap();
    conn.send(stream, &data);
    conn.close_stream(stream);

    let deadline = Instant::now() + Duration::from_secs(30);
    loop {
        let got = *server_sink.lock().unwrap().data.get(&stream).unwrap_or(&0);
        let st = conn.stats();
        if start.elapsed().as_millis() % 500 < 25 {
            println!(
            "{:>5} ms  recv {:>8}/{size}  evt {:>5}  sent {:>6} pkt  inflight {:>7.0}  cwnd {:>7.0}  srtt {:>5.1}",
            start.elapsed().as_millis(),
            got,
            server_sink.lock().unwrap().events,
            st.packets_sent,
            st.bytes_in_flight,
            st.cwnd,
            st.srtt_ms
        );
            println!("        client: {}", conn.debug_state());
            if let Some(server_conn) = server_conns.lock().unwrap().first() {
                println!("        server: {}", server_conn.debug_state());
            }
        }
        if got >= size {
            let secs = start.elapsed().as_secs_f64();
            println!(
                "COMPLETO in {:.3} s -> {:.1} MB/s",
                secs,
                size as f64 / secs / (1024.0 * 1024.0)
            );
            break;
        }
        if Instant::now() > deadline {
            println!("TIMEOUT");
            break;
        }
        std::thread::sleep(Duration::from_millis(20));
    }
}
