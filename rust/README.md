# RUDP v2 in Rust

Workspace Cargo con quattro crate:

| crate | contenuto |
|---|---|
| `rudp-core` | trasporto: socket, handshake, framing, ACK/loss, congestione, stream, file, envelope e codec di signaling, NAT, rate meter |
| `rudp-signaling` | `Session` (endpoint condiviso + dispatcher), `SignalingClient`, `SignalingServerHost`, `PeerConnector`, `PeerSession` |
| `rudp-client` | client console (`--nsec`, `--server`, `--peer`, `--grant`, `--send`, `--file`, `--run-server`) |
| `rudp-signaling-server` | signaling server eseguibile, inbox di envelope, federazione in whitelist |

`rudp-core` non sa niente di peer o server: conosce connessioni e byte. `rudp-signaling` traduce un
npub in una connessione e gestisce annunci e inbox.

## Build e test

```bash
cd rust
cargo build --release
cargo test                       # 35 unit + 7 trasporto + 9 signaling
cargo run --release --example loss_probe -- 0.05 5242880 1500   # loss, byte, mtu
```

Toolchain: stable (testato con rustc 1.93, host `x86_64-pc-windows-msvc`). Nessuna feature nightly.

## Uso da riga di comando

```bash
# signaling server
target/release/rudp-signaling-server --port 40001 --nsec nsec1...
# federazione (full mesh): ogni server elenca gli altri
target/release/rudp-signaling-server --port 40002 --nsec nsec1... --federate npub@ip:40001

# client: identita', signaling, connessione per npub
target/release/rudp-client --npub nsec1...          # deriva l'npub
target/release/rudp-client --nsec nsec1... --server npub@127.0.0.1:40001 --peer npub1... --send "ciao"
target/release/rudp-client --nsec nsec1... --server npub@127.0.0.1:40001 --port 40002 --grant npub1...
```

## Uso come libreria

```rust
use rudp_core::{Endpoint, EndpointConfig, Event};
use std::time::Duration;

let server = Endpoint::bind(EndpointConfig::new(40001))?;
let server_events = server.start()?;          // Receiver<Event>, un solo consumatore

let client = Endpoint::bind(EndpointConfig::new(0))?;
let _client_events = client.start()?;

let addr = std::net::SocketAddr::from(([127, 0, 0, 1], 40001));
let conn = client.connect(addr, Some(server.npub()), Duration::from_secs(5))?;

let stream = conn.open_stream(true).expect("stream affidabile");
conn.send(stream, b"ciao");
conn.close_stream(stream);
```

Per la facciata con signaling (npub -> connessione, annunci):

```rust
use rudp_signaling::{PeerSession, PeerSessionConfig, SessionConfig};

let mut cfg = SessionConfig::new(0);
cfg.nsec = Some(nsec);
let session = PeerSession::start(PeerSessionConfig {
    session: cfg,
    servers: vec![server_ref],
    publish_public: true,
})?;
session.grant(peer_npub);
let conn = session.connect(peer_npub, Duration::from_secs(20))?;
session.send(&conn, b"ciao");
```

Gli eventi arrivano su un canale `std::sync::mpsc`: nessun callback viene invocato mentre lo stato
della connessione e' bloccato, quindi non si puo' andare in deadlock chiamando l'API da un handler.

## Moduli

| modulo | contenuto |
|---|---|
| `wire` | magic `0x5052`, versione, header 16 B, varint QUIC-like, tipi di frame, writer/cursor |
| `keys` | `Nsec`/`Npub` (bech32 `nsec`/`npub`), firma BIP340 su `sha256(payload)`, ECDH sulla sola X |
| `crypto` | keyset per direzione (AES-256-GCM), HKDF, rekey deterministico, finestra anti-replay RFC 4303 |
| `transport` | `Segment`/`SendStream`/`RecvStream`/`SentPacket`, cwnd in byte + pacing a token bucket |
| `connection` | handshake, packetizer, parsing frame, ACK/loss, file, timer, chiusura |
| `endpoint` | socket UDP, demux per conn id, thread di ricezione e di tick (2 ms), filtro peer |
| `files` | offer/accept/resume con `.part` + `.part.meta` e verifica sha256 |
| `signaling` | envelope firmato+AEAD, codec messaggi (`PROBE`, `ANNOUNCE`, `FETCH`, ...), `npub@ip:porta` |
| `nat` | stima dell'algoritmo di allocazione porte, espansione dei candidati |
| `rate` | byte/s e pkt/s da contatori cumulativi, sicuro sui reset |

## Compatibilita' con lo stack C#

Sono identici: header, varint, tabella dei frame, payload di `HELLO`/`ACCEPT`, derivazione delle
chiavi (`HKDF-SHA256(shared_x, salt = client_random || server_random, "rudp1 session keys")`), nonce
`iv[4] || pn[8]`, AAD = header, rekey a `pn / 2^24`, layout dell'envelope di signaling, codec dei
messaggi di signaling, bech32/npub (verificato contro `RUDP.Keys`).

**Il frame ACK (corretto in entrambi gli stack).** Formato:

```
largest | delay_micros | range_count | first_len | { gap, len } * range_count
```

L'encoder C# scriveva `largest` senza la lunghezza del primo range e calcolava i `gap` dal **low**
del range precedente, mentre il suo decoder partiva da `largest`: i range successivi venivano letti
spostati in alto di `first_len`, il mittente considerava confermati pacchetti mai arrivati (perdita
silenziosa) e il trasferimento si fermava. Misura: ricevuti `900..1000` e `700..800`, il decoder C#
ricostruiva `1000..1000` e `800..900`. Ora il C# scrive e legge `first_len` dopo `range_count`
(`RUDP/V2/RudpConnection.cs`), i suoi probe passano e i due stack si parlano (verificato nei due
sensi, vedi sotto).

## Altre differenze, tutte documentate in `docs/RUDP_V2_RUST.md`

- `send()` non rifiuta i dati oltre la finestra di flusso: la finestra limita il **volo**, il
  packetizer tiene fermi i segmenti oltre `max_offset` e li riprende quando la finestra si apre.
- Il FIN parte solo quando tutti i byte sono gia' stati trasmessi almeno una volta (un FIN in
  anticipo fa chiudere lo stream al ricevente e i dati restanti vengono scartati).
- I byte di un pacchetto perso escono dalla finestra in volo (`in_flight -= size`): senza, con
  perdita il mittente si blocca a meta' trasferimento.
- `FileEvent.resumed_from` dichiara quanti byte sono stati ripresi dal `.part`.

## Numeri (loopback, release, singolo processo)

| prova | risultato |
|---|---|
| handshake | < 1 ms |
| 5 MB affidabili, MTU 1500 | 0,09 s (~53 MB/s) |
| 20 MB affidabili, MTU 1500 | 0,40 s (~49 MB/s) |
| 5 MB con 5% di perdita simulata | 1,8 s (~2,7 MB/s), integro |
| 1 MB con 5% di perdita | 0,29 s (~3,5 MB/s), integro |
| 1 MB file + ripresa da 500 KB | verificato, sha256 e contenuto identici |

Questi numeri sono di loopback: non dicono nulla su NAT simmetrici, perdita reale o path con MTU
1200.

## Interoperabilita' C# (verificata)

Due probe speculari: `RUDPV2InteropProbe` (C#) e `examples/interop_peer.rs` (Rust), stesse modalita'
e stesse righe di output.

| prova | esito |
|---|---|
| client Rust -> server C# | 2 MB stesso sha256, file 1 MB `verified=True` |
| client C# -> server Rust | 2 MB stesso sha256, file 1 MB `verified=true` |
| client Rust -> signaling server C# | annuncio pair consegnato, dati e file ricevuti |
| client C# -> signaling server Rust | stessa cosa, lato client C# |

```bash
dotnet run --project RUDPV2InteropProbe -c Release -- serve 40221
cargo run --release --manifest-path rust/Cargo.toml --example interop_peer -- \
      connect 127.0.0.1:40221 <npub> 2097152 <file>
```

## Cosa manca (prossimi passi, in ordine)

1. Test su rete reale: NAT simmetrici, perdita, riordino (la predizione delle porte e' best-effort
   e su loopback non e' verificabile).
2. Rilevamento di inattivita': una connessione senza traffico non muore mai da sola.
3. `IP_DONTFRAGMENT` (su Windows `setsockopt`) per una MTU discovery onesta: oggi un path che
   frammenta in silenzio non viene individuato.
4. Persistenza dell'inbox del signaling server (oggi e' in memoria: un riavvio perde gli annunci
   fino al refresh successivo dei client).
