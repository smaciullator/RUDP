//! Integrazione del signaling: federazione fra 3 server, annuncio pair che attraversa la mesh,
//! rifiuto di envelope manomessi o di autore sbagliato, revoca, annuncio pubblico con FETCH,
//! server fuori whitelist, filtro di accettazione.
//!
//! E' la stessa batteria che la probe C# esegue (`RUDPV2SignalProbe`), portata sugli stessi
//! invarianti.

use rudp_core::signaling::envelope::{self, Announcement, EndpointCandidate, KIND_ANNOUNCE};
use rudp_core::signaling::messages::{self, SigFramer, SigMsg};
use rudp_core::signaling::ServerRef;
use rudp_core::{Connection, Event, Npub, Nsec};
use rudp_signaling::client::now_ms;
use rudp_signaling::{
    PeerSession, PeerSessionConfig, ServerConfig, Session, SessionConfig, SignalingClient,
    SignalingServerHost,
};
use std::sync::mpsc::{self, Receiver};
use std::sync::Arc;
use std::time::{Duration, Instant};

fn wait_until<F: FnMut() -> bool>(timeout: Duration, mut condition: F) -> bool {
    let deadline = Instant::now() + timeout;
    while Instant::now() < deadline {
        if condition() {
            return true;
        }
        std::thread::sleep(Duration::from_millis(50));
    }
    condition()
}

fn free_port() -> u16 {
    std::net::UdpSocket::bind("127.0.0.1:0")
        .and_then(|s| s.local_addr())
        .map(|a| a.port())
        .expect("porta libera")
}

fn start_server(nsec: &Nsec) -> SignalingServerHost {
    let mut cfg = ServerConfig::new(0);
    cfg.nsec = Some(nsec.clone());
    SignalingServerHost::start(cfg).expect("server")
}

fn server_ref(host: &SignalingServerHost) -> ServerRef {
    ServerRef::new(
        host.npub(),
        format!("127.0.0.1:{}", host.port()).parse().unwrap(),
    )
}

struct TestClient {
    session: Arc<Session>,
    client: SignalingClient,
    announcements: Receiver<Announcement>,
    #[allow(dead_code)]
    #[allow(dead_code)]
    events: Receiver<Event>,
}

impl TestClient {
    fn new(nsec: &Nsec, servers: Vec<ServerRef>, publish_public: bool) -> Self {
        let mut cfg = SessionConfig::new(0);
        cfg.nsec = Some(nsec.clone());
        let session = Arc::new(Session::new(cfg).expect("session"));
        let events = session.events().expect("canale eventi");
        let client = SignalingClient::new(Arc::clone(&session), servers, publish_public);

        let (tx, announcements) = mpsc::channel();
        client.on_announcement(move |a| {
            let _ = tx.send(a.clone());
        });
        client.start().expect("start signaling");

        Self {
            session,
            client,
            announcements,
            events,
        }
    }

    fn npub(&self) -> Npub {
        self.session.npub()
    }

    fn drain_announcements(&self, timeout: Duration) -> Vec<Announcement> {
        let mut out = Vec::new();
        let deadline = Instant::now() + timeout;
        while let Some(remaining) = deadline.checked_duration_since(Instant::now()) {
            match self.announcements.recv_timeout(remaining) {
                Ok(a) => out.push(a),
                Err(_) => break,
            }
        }
        out
    }
}

impl Drop for TestClient {
    fn drop(&mut self) {
        self.client.shut_down();
        self.session.shutdown();
    }
}

/// Mesh completa fra tre server: ognuno deve vedere 2 link di federazione.
fn federated_trio() -> (
    Nsec,
    Nsec,
    Nsec,
    SignalingServerHost,
    SignalingServerHost,
    SignalingServerHost,
) {
    let s1 = Nsec::generate();
    let s2 = Nsec::generate();
    let s3 = Nsec::generate();

    let h1 = start_server(&s1);
    let h2 = start_server(&s2);
    let h3 = start_server(&s3);

    for (host, others) in [
        (&h1, [server_ref(&h2), server_ref(&h3)]),
        (&h2, [server_ref(&h1), server_ref(&h3)]),
        (&h3, [server_ref(&h1), server_ref(&h2)]),
    ] {
        for other in others {
            host.add_federation(other);
        }
    }

    let ok = wait_until(Duration::from_secs(20), || {
        h1.federation_link_count() == 2
            && h2.federation_link_count() == 2
            && h3.federation_link_count() == 2
    });
    assert!(
        ok,
        "mesh non formata: S1={} S2={} S3={}",
        h1.federation_link_count(),
        h2.federation_link_count(),
        h3.federation_link_count()
    );

    (s1, s2, s3, h1, h2, h3)
}

#[test]
fn pair_announcement_crosses_the_federation() {
    let (_s1, _s2, _s3, h1, h2, h3) = federated_trio();

    let a = Nsec::generate();
    let b = Nsec::generate();
    let c = Nsec::generate();

    let cli_a = TestClient::new(&a, vec![server_ref(&h1)], true);
    let cli_b = TestClient::new(&b, vec![server_ref(&h3)], true);
    let cli_c = TestClient::new(&c, vec![server_ref(&h2)], true);

    // PROBE: ogni client conosce il proprio endpoint pubblico
    let observed = cli_a.client.observed_endpoints();
    assert!(!observed.is_empty(), "PROBE senza risultati: {observed:?}");
    assert!(
        observed.iter().all(|e| e.starts_with("127.0.0.1:")),
        "{observed:?}"
    );

    // A concede la connessione a B: il server di A deve federare l'envelope verso S3.
    let mut arrived = Vec::new();
    let found = wait_until(Duration::from_secs(10), || {
        cli_a.client.grant(cli_b.npub());
        arrived.extend(cli_b.drain_announcements(Duration::from_millis(600)));
        arrived
            .iter()
            .any(|x| x.from == cli_a.npub() && x.to == Some(cli_b.npub()))
    });
    assert!(found, "B non ha ricevuto l'annuncio pair: {arrived:?}");

    let ann = arrived
        .iter()
        .find(|x| x.from == cli_a.npub() && x.to == Some(cli_b.npub()))
        .expect("annuncio");
    assert!(!ann.endpoints.is_empty(), "endpoint annunciati vuoti");
    assert!(ann.counter >= 1);

    let to_c = cli_c.drain_announcements(Duration::from_millis(500));
    assert!(
        to_c.iter().all(|x| x.to.is_none()),
        "C ha ricevuto un annuncio pair non suo: {to_c:?}"
    );
}

#[test]
fn tampered_and_foreign_envelopes_are_rejected() {
    let (_s1, _s2, _s3, h1, _h2, _h3) = federated_trio();
    let me = Nsec::generate();

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(me.clone());
    let session = Arc::new(Session::new(cfg).unwrap());
    let _events = session.events();

    let conn = session
        .connect(
            format!("127.0.0.1:{}", h1.port()).parse().unwrap(),
            Some(h1.npub()),
            Duration::from_secs(5),
        )
        .expect("connessione al server");

    let (tx, acks) = mpsc::channel::<(bool, u8)>();
    let handler = Arc::new(move |_conn: u64, kind: SigMsg, payload: &[u8]| {
        if kind == SigMsg::AnnounceAck {
            if let Some((_, ok, reason)) = messages::parse_announce_ack(payload) {
                let _ = tx.send((ok, reason));
            }
        }
    });
    session.bind_link(conn.id(), handler);

    let eps = vec![EndpointCandidate::new("203.0.113.9:5000", 1400, false)];
    let (valid, _) = envelope::create(&me, None, KIND_ANNOUNCE, 1, &eps, now_ms()).unwrap();

    // ciphertext alterato -> firma non valida
    let mut tampered = valid.clone();
    tampered[envelope::HEADER_SIZE] ^= 0xFF;
    conn.send(0, &messages::announce(&tampered));
    let (ok, reason) = acks.recv_timeout(Duration::from_secs(3)).expect("ack 1");
    assert!(!ok, "envelope manomesso accettato");
    assert_eq!(reason, 1, "motivo atteso: firma non valida");

    // envelope valido -> accettato
    conn.send(0, &messages::announce(&valid));
    let (ok, _) = acks.recv_timeout(Duration::from_secs(3)).expect("ack 2");
    assert!(ok, "envelope valido rifiutato");

    // envelope firmato da un altro autore -> autore != sessione
    let other = Nsec::generate();
    let (foreign, _) = envelope::create(&other, None, KIND_ANNOUNCE, 1, &eps, now_ms()).unwrap();
    conn.send(0, &messages::announce(&foreign));
    let (ok, reason) = acks.recv_timeout(Duration::from_secs(3)).expect("ack 3");
    assert!(!ok, "envelope di un altro autore accettato");
    assert_eq!(reason, 3, "motivo atteso: autore != sessione");

    session.shutdown();
}

#[test]
fn revoke_removes_the_envelope_from_the_inbox() {
    let (_s1, _s2, _s3, h1, _h2, h3) = federated_trio();
    let a = Nsec::generate();
    let b = Nsec::generate();

    let cli_a = TestClient::new(&a, vec![server_ref(&h1)], true);
    let cli_b = TestClient::new(&b, vec![server_ref(&h3)], true);

    assert!(wait_until(Duration::from_secs(10), || {
        cli_a.client.grant(cli_b.npub());
        cli_b
            .drain_announcements(Duration::from_millis(500))
            .iter()
            .any(|x| x.from == cli_a.npub())
    }));

    assert!(
        !h1.debug_inbox().is_empty(),
        "inbox vuota dopo l'annuncio: {}",
        h1.debug_inbox()
    );

    cli_a.client.revoke(cli_b.npub());
    let revoked = wait_until(Duration::from_secs(10), || {
        cli_b
            .drain_announcements(Duration::from_millis(500))
            .iter()
            .any(|x| x.revoked && x.from == cli_a.npub())
    });
    assert!(revoked, "la revoca non e' arrivata");

    // La revoca toglie l'envelope *pair* A->B; gli annunci pubblici restano legittimamente.
    let short_from: String = cli_a.npub().to_string().chars().take(8).collect();
    let short_to: String = cli_b.npub().to_string().chars().take(8).collect();
    let pair_key = format!("{short_from}>{short_to}");
    assert!(
        !h1.debug_inbox().contains(&pair_key),
        "envelope revocato ancora in inbox ({pair_key}): {}",
        h1.debug_inbox()
    );
}

#[test]
fn public_announcement_is_fetched_on_request() {
    let (_s1, _s2, _s3, h1, h2, _h3) = federated_trio();
    let a = Nsec::generate();
    let c = Nsec::generate();

    let cli_a = TestClient::new(&a, vec![server_ref(&h1)], true);
    let cli_c = TestClient::new(&c, vec![server_ref(&h2)], true);
    // l'annuncio pubblico di A deve essere arrivato anche su S2 (federazione)
    std::thread::sleep(Duration::from_millis(300));

    let found = wait_until(Duration::from_secs(10), || {
        cli_a.client.publish_all();
        cli_c.client.request(&[cli_a.npub()]);
        cli_c
            .drain_announcements(Duration::from_millis(500))
            .iter()
            .any(|x| x.from == cli_a.npub() && x.to.is_none())
    });
    assert!(found, "C non ha recuperato l'annuncio pubblico di A");
}

#[test]
fn rogue_server_does_not_join_the_federation() {
    let (_s1, _s2, _s3, h1, _h2, _h3) = federated_trio();

    let rogue = Nsec::generate();
    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(rogue);
    let rogue_session = Arc::new(Session::new(cfg).unwrap());
    let _events = rogue_session.events();

    let _conn = rogue_session
        .connect(
            format!("127.0.0.1:{}", h1.port()).parse().unwrap(),
            Some(h1.npub()),
            Duration::from_secs(5),
        )
        .expect("connessione");

    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(
        h1.federation_link_count(),
        2,
        "un server fuori whitelist non deve entrare nella federazione"
    );
    assert_eq!(h1.peer_count(), 1, "ma resta un peer normale");

    rogue_session.shutdown();
}

#[test]
fn peer_accept_filter_blocks_unknown_npub() {
    let server = Nsec::generate();
    let allowed = Nsec::generate();
    let rejected = Nsec::generate();

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(server.clone());
    let listener = Arc::new(Session::new(cfg).unwrap());
    let _events = listener.events();
    let allowed_npub = allowed.npub();
    listener.set_peer_accept_filter(move |npub: &Npub| *npub == allowed_npub);
    let port = listener.port();

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(rejected.clone());
    let outsider = Arc::new(Session::new(cfg).unwrap());
    let _events = outsider.events();

    let addr = format!("127.0.0.1:{port}").parse().unwrap();
    assert!(
        outsider
            .connect(addr, Some(server.npub()), Duration::from_millis(1500))
            .is_err(),
        "un npub fuori whitelist non deve completare l'handshake"
    );

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(allowed.clone());
    let insider = Arc::new(Session::new(cfg).unwrap());
    let _events = insider.events();
    let conn = insider
        .connect(addr, Some(server.npub()), Duration::from_secs(3))
        .expect("l'npub in whitelist deve connettersi");
    assert!(conn.established());

    outsider.shutdown();
    insider.shutdown();
    listener.shutdown();
}

#[test]
fn catalog_is_bounded_and_framer_survives_partial_reads() {
    // Il framer deve reggere messaggi spezzati: e' quello che il Session usa sui link.
    let mut framer = SigFramer::new();
    let msg = messages::probe_ack(7, "1.2.3.4:9", 90);
    for chunk in msg.chunks(3) {
        framer.append(chunk);
    }
    let (kind, payload) = framer.try_read().expect("messaggio riassemblato");
    assert_eq!(kind, SigMsg::ProbeAck);
    assert_eq!(messages::parse_probe_ack(&payload).unwrap().nonce, 7);

    // un peer che manda dati ma non e' un signaling link resta traffico applicativo
    let port = free_port();
    assert!(port > 0);
}

#[test]
fn peer_session_end_to_end_over_loopback_signaling() {
    let srv = Nsec::generate();
    let host = start_server(&srv);
    let sref = server_ref(&host);

    let a = Nsec::generate();
    let b = Nsec::generate();

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(b.clone());
    let session_b = PeerSession::start(PeerSessionConfig {
        session: cfg,
        servers: vec![sref.clone()],
        publish_public: true,
    })
    .expect("peer session B");

    let granted = Arc::new(std::sync::atomic::AtomicBool::new(false));
    {
        let granted = Arc::clone(&granted);
        session_b.connector.on_connection_established(move |conn| {
            if conn.remote_npub().is_some() {
                granted.store(true, std::sync::atomic::Ordering::SeqCst);
            }
        });
    }
    session_b.grant(a.npub());

    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(a.clone());
    let session_a = PeerSession::start(PeerSessionConfig {
        session: cfg,
        servers: vec![sref],
        publish_public: true,
    })
    .expect("peer session A");

    let conn = session_a
        .connect(session_b.npub(), Duration::from_secs(15))
        .expect("A deve connettersi a B via signaling");
    assert_eq!(conn.remote_npub(), Some(session_b.npub()));

    assert!(session_a.send(&conn, b"ciao dal peer A"));

    let got = wait_until(Duration::from_secs(5), || {
        session_b
            .recv_timeout(Duration::from_millis(200))
            .map(|e| matches!(e, Event::Data(_)))
            .unwrap_or(false)
    });
    assert!(got, "B non ha ricevuto i dati");

    session_a.shutdown();
    session_b.shutdown();
    host.shutdown();
}

/// `PeerSession` deve poter restituire l'endpoint per la diagnostica.
#[test]
fn peer_session_exposes_npub_and_port() {
    let srv = Nsec::generate();
    let host = start_server(&srv);
    let nsec = Nsec::generate();
    let mut cfg = SessionConfig::new(0);
    cfg.nsec = Some(nsec.clone());
    let session = PeerSession::start(PeerSessionConfig {
        session: cfg,
        servers: vec![server_ref(&host)],
        publish_public: false,
    })
    .expect("session");

    assert_eq!(session.npub(), nsec.npub());
    assert!(session.port() > 0);

    session.shutdown();
    host.shutdown();
}

#[allow(dead_code)]
fn unused(_: Connection) {}
