# RUDP v2 — implementazione Rust

Lo stack Rust del protocollo descritto in `RUDP_V2_PROTOCOL.md` e `RUDP_V2_SIGNALING.md`. Il
workspace `rust/` contiene quattro crate:

| crate | contenuto |
|---|---|
| `rudp-core` | trasporto: socket, handshake, framing, ACK/loss, congestione, stream, file, envelope e codec di signaling, NAT, rate meter |
| `rudp-signaling` | `Session` (endpoint condiviso + dispatcher), `SignalingClient`, `SignalingServerHost`, `PeerConnector`, `PeerSession` |
| `rudp-client` | client console: identita' npub, signaling, connessione per npub, invio testo e file |
| `rudp-signaling-server` | signaling server eseguibile, inbox di envelope e federazione in whitelist |

La separazione e' netta: `rudp-core` non sa niente di "peer" o "server", solo di connessioni e byte;
`rudp-signaling` traduce npub in connessioni e gestisce annunci e inbox.

## 1. Struttura

| percorso | contenuto |
|---|---|
| `rust/rudp-core/src/wire.rs` | header 16 B, varint, tabella frame, `FrameWriter`/`FrameCursor` |
| `rust/rudp-core/src/keys.rs` | `Nsec`/`Npub` secp256k1 + bech32, BIP340, ECDH x-only |
| `rust/rudp-core/src/bech32.rs` | bech32 BIP-173 (checksum const 1, chiavi Nostr) |
| `rust/rudp-core/src/crypto.rs` | keyset AEAD per direzione, HKDF, rekey, anti-replay |
| `rust/rudp-core/src/transport.rs` | stream di invio/ricezione, `SentPacket`, controllo di congestione |
| `rust/rudp-core/src/connection.rs` | handshake, packetizer, frame, ACK/loss, file, timer |
| `rust/rudp-core/src/endpoint.rs` | socket, demux per conn id, thread rx + tick, canale eventi |
| `rust/rudp-core/src/files.rs` | offer/accept/resume `.part` + `.part.meta`, sha256 |
| `rust/rudp-core/src/signaling/` | `envelope.rs`, `messages.rs`, `server_ref.rs` |
| `rust/rudp-signaling/src/session.rs` | endpoint condiviso + dispatcher degli eventi (un solo socket per signaling, punch e peer) |
| `rust/rudp-signaling/src/client.rs` | PROBE, annunci (pubblici e per-pair cifrati), fetch, refresh 30 s |
| `rust/rudp-signaling/src/server.rs` | inbox firmata, federazione in whitelist, rate limit, sweep |
| `rust/rudp-signaling/src/connector.rs` | npub -> connessione: annuncio, PUNCH, handshake sui candidati |
| `rust/rudp-signaling/src/peer_session.rs` | facciata applicativa (session + signaling + connector + eventi) |
| `rust/rudp-client/src/main.rs` | CLI del client |
| `rust/rudp-signaling-server/src/main.rs` | eseguibile del signaling server |
| `rust/rudp-core/src/nat.rs` | `guess_port_algorithm`, `expand_candidates` |
| `rust/rudp-core/src/rate.rs` | `RateCounter` (B/s, pkt/s) |
| `rust/rudp-core/tests/transport.rs` | suite di loopback (integrita', perdita, file, ripresa) |
| `rust/rudp-core/examples/loss_probe.rs` | sonda diagnostica con stato dei due lati |

## 2. Modello di concorrenza

Due thread per endpoint, come lo stack C#:

- **rx**: `recv_from` con timeout 100 ms (per poter uscire su shutdown), demux per conn id, parses
  dei pacchetti;
- **tick** ogni 2 ms: ritrasmissioni, PTO, ACK ritardati, riannuncio finestre, pump dei file.

Un `Mutex` per connessione copre tutto lo stato di protocollo: il percorso caldo e' dominato da AEAD
e syscall e tenere il packetizer sotto lo stesso lock evita stati parziali. Gli eventi applicativi
escono dal lock e viaggiano su un canale `std::sync::mpsc` restituito da `Endpoint::start()`.

Differenza rispetto al C#: **niente eventi `Action<>` invocati sotto lock**. Con i callback, un
handler che chiama `Send` sulla stessa connessione va in deadlock; con il canale no.

## 3. Cosa e' identico al C#

- header `0x52 0x50 | ver | type/flags | conn id u64 LE | pn u32 LE`;
- varint 1/2/4/8 byte con prefisso a 2 bit, big-endian;
- tipi di frame 0..11 (stessi numeri, `Close = 11` incluso);
- `HELLO` a 178 byte (`hs, ver, npub32, target32, client_random16, eph32, sig64`) e `ACCEPT` a 178
  byte (`hs, ver, npub32, server_random16, eph32, sha256(hello), sig64`);
- firma Schnorr **su `sha256(payload)`** (NBitcoin `SignHex` hasha, `VerifyPayload` verifica
  sull'hash: la coppia e' coerente e qui e' riprodotta fedelmente);
- derivazione: `HKDF-SHA256(ECDH_x, salt = client_random || server_random, info = "rudp1 session keys")`
  -> `k_c2s[32] ‖ iv_c2s[4] ‖ k_s2c[32] ‖ iv_s2c[4]`;
- nonce `iv[4] ‖ pn BE[8]`, AAD = header in chiaro, AES-256-GCM, tag 16 B;
- rekey deterministico a `pn / 2^24` con `HKDF(chiave, info = "rudp1 rekey")` e chiave precedente
  tenuta per la coda in volo;
- anti-replay RFC 4303 su 64 pacchetti, verificato **dopo** l'AEAD;
- envelope di signaling (header 90 B, payload, firma 64 B) e chiave di coppia con salt canonico;
- messaggi di signaling lunghezza-prefissati (`u8 tipo, u32 len`) su stream 0;
- bech32/npub/nsec: verificato contro `RUDP.Keys` (vettori nel test `bech32::nostr_reference_vector`).

## 4. Differenza voluta: il frame ACK

**Formato Rust:**

```
largest | ack_delay_micros | range_count | first_len | { gap, len } * range_count
```

dove il primo range e' `[largest - first_len, largest]` e per i successivi
`high = prev_low - gap - 2`, `low = high - len`, `prev_low = low`.

Lo stack C# scrive `largest` **senza** `first_len` e calcola i `gap` a partire dal *low* del primo
range, ma il suo decoder parte da `largest`. I range successivi vengono quindi letti spostati verso
l'alto di `first_len`:

```
ricevuti:   900..1000  e  700..800
encoder C#: largest=1000, gap=98, len=100
decoder C#: 1000..1000  e  800..900     <- 100 pacchetti mai ricevuti risultano confermati
```

Conseguenza: quando l'ACK contiene piu' di un range e la testa e' piu' lunga di un pacchetto, il
mittente **considera confermati pacchetti persi**. Il segmento non viene ritrasmesso: al ricevente
resta un buco, `pending` non si svuota e il trasferimento si ferma per sempre (nessun timeout lo
sblocca). E' il difetto che questo porting ha riprodotto fedelmente prima di correggerlo.

Correzione **applicata anche al C#** (`RUDP/V2/RudpConnection.cs`): in `WriteAckFrame` si scrive
`w.Var(ranges[0].High - ranges[0].Low)` dopo il conteggio dei range; nel parsing dell'`Ack` si legge
`firstLen` e si aggiunge `(largest - firstLen, largest)` come primo range, con `prevLow = firstLen`.
Verifica: `RUDPV2Probe`, `RUDPV2ConnectProbe`, `RUDPV2FileProbe` e `RUDPV2SignalProbe` passano
ancora tutti, e l'interoperabilita' C# <-> Rust e' provata nei due sensi (sezione 9).

## 5. Altre differenze (miglioramenti, non rinegoziazioni)

| punto | C# | Rust | perche' |
|---|---|---|---|
| `send()` oltre la finestra | ritorna `false` se `next_offset + len > max_offset` (una `Send` da 5 MB fallisce) | accoda sempre; il packetizer ferma i segmenti oltre `max_offset` | la finestra deve limitare il **volo**, non la coda applicativa |
| byte di un pacchetto perso | `in_flight` non decrementato in `HandleLoss` | `in_flight -= size` in `handle_loss` | senza, con perdita il cwnd check blocca il mittente a meta' trasferimento |
| invio del FIN | parte appena c'e' spazio nel pacchetto | parte solo quando `unsent` e `retransmit` sono vuoti e `next_offset >= fin_offset` | un FIN in anticipo fa vedere al ricevente `final_size` maggiore del consegnato; lo stream viene chiuso e i dati restanti scartati |
| rilascio stream in ricezione | `fin_received && pending.is_empty()` | in piu' `next_offset >= final_size` | stessa ragione, lato cleanup |
| contabilita' cwnd | `in_flight` decrementato due volte (in `AckOne` e in `OnAck`) | una volta sola | il doppio decremento rende il cwnd non vincolante (comportamento piu' aggressivo del voluto) |
| eventi | callback sotto lock | canale mpsc fuori dal lock | niente deadlock chiamando l'API da un handler |

## 6. API

```rust
let ep = Endpoint::bind(EndpointConfig::new(0).with_max_mtu(9000))?;
let events = ep.start()?;                       // Receiver<Event>
ep.set_peer_accept_filter(Arc::new(|npub| /* whitelist */ true));

let conn = ep.connect(addr, Some(npub_atteso), Duration::from_secs(5))?;
let s = conn.open_stream(true).unwrap();
conn.send(s, &buf);                             // affidabile, ritrasmesso
conn.send_unreliable(4, &buf);                  // stream mode
conn.close_stream(s);
conn.send_file("video.mp4", Some("video.mp4"))?; // completamento = Event::FileSent
conn.close("done");
```

Eventi: `Connected(Connection)`, `Data{ conn, stream, offset, data }`,
`FileReceived{ path, size, hash_verified, resumed_from }`, `FileSent{ bytes }`, `Closed{ reason }`,
`Warning`.

## 7. Verifica eseguita

`cargo test` — 35 unit test + 7 test di trasporto + 9 test di signaling, tutti verdi (Windows,
rustc 1.93, release e debug):

| test | cosa prova |
|---|---|
| `reliable_stream_is_byte_exact_for_several_sizes` | 1 KB, 100 KB, 5 MB byte-per-byte, MTU 9000 |
| `survives_simulated_receive_loss` | 1 MB con 5% di datagrammi scartati in ricezione: integro |
| `stream_mode_delivers_with_offsets` | modalita' senza ack, offset crescenti |
| `file_transfer_and_resume` | 1 MB + sha256; ripresa da 500 KB con `.part` e `.meta` coerenti; `.part` di un altro file scartato |
| `rejects_unexpected_identity` | `ACCEPT` con npub diverso da quello atteso => timeout, nessuna connessione |
| `close_is_reported_to_the_peer` | il peer riceve `CLOSE` e chiude |
| `pair_announcement_crosses_the_federation` | 3 server federati, annuncio pair A->B che attraversa la mesh; C non lo riceve |
| `tampered_and_foreign_envelopes_are_rejected` | ciphertext alterato => ack negativo (motivo 1); autore != sessione => motivo 3; envelope valido => ack positivo |
| `revoke_removes_the_envelope_from_the_inbox` | la revoca arriva a B e toglie l'envelope pair dall'inbox |
| `public_announcement_is_fetched_on_request` | annuncio pubblico su S1 recuperato da C via S2 con FETCH |
| `rogue_server_does_not_join_the_federation` | un server fuori whitelist resta peer, i link di federazione non cambiano |
| `peer_accept_filter_blocks_unknown_npub` | il filtro e' valutato prima dell'handshake: chi non e' in lista non entra |
| `peer_session_end_to_end_over_loopback_signaling` | due `PeerSession` si trovano per npub e si scambiano dati |
| unit test | varint ai confini, header, anti-replay, rekey deterministico, chiavi direzionali, envelope (firma/cifratura/riflessione/chiave di coppia), codec signaling, bech32 contro i vettori C#, ripresa legata al file, rate counter, algoritmo NAT |

Misure (loopback, release, un processo per endpoint, MTU 1500):

| prova | risultato |
|---|---|
| handshake | < 1 ms |
| 5 MB | 0,092 s (~53 MB/s) |
| 20 MB | 0,40 s (~49 MB/s) |
| 5 MB con 5% di perdita | 1,8 s (~2,7 MB/s), integro |
| 1 MB con 5% di perdita | 0,29 s (~3,5 MB/s), integro |

La perdita costa molto piu' del loopback senza perdita: la loss detection a soglia di tempo con
srtt ~0,1 ms reagisce subito, ma il recupero e' a pacchetto singolo per tick e il cwnd dimezza. Su
rete reale i numeri saranno diversi in entrambe le direzioni.

## 8. Client e signaling server da riga di comando

```bash
# signaling server (identita' fissa, altrimenti effimera a ogni avvio)
rudp-signaling-server --port 40001 --nsec nsec1... [--federate npub@ip:porta ...]

# client
rudp-client --npub <nsec>                                    # deriva l'npub
rudp-client --nsec nsec1... --server npub@127.0.0.1:40001 --peer npub1... --send "ciao"
rudp-client --nsec nsec1... --server npub@127.0.0.1:40001 --port 40002 --grant npub1...
rudp-client --run-server 40003 [--nsec nsec1...] [--federate ...]   # server in-process
```

Architettura del signaling lato Rust, perche' non e' un porting 1:1:

- **Un solo socket UDP** per signaling, PUNCH e traffico peer: il PROBE annuncia proprio quel
  mapping NAT. Per questo esiste `Session`, che possiede l'endpoint e distribuisce gli eventi.
- **Eventi su canale, non callback sotto lock**: un dispatcher smista gli eventi e riserva lo
  stream 0 delle connessioni registrate come "link" al signaling; tutto il resto va all'app e agli
  hook.
- **Server host senza canale applicativo**: se l'app non prende il canale, gli eventi vengono
  scartati invece di essere bufferizzati (niente crescita di memoria su un processo che gira per
  giorni).
- **Federazione**: full mesh, apre solo il server con npub lessicograficamente minore, retry ogni
  secondo, envelope in un solo hop.
- **Duplicati**: due lati che aprono nello stesso istante tengono la connessione con id minore;
  l'altra viene chiusa senza notificare il peer (`close_silent`).

## 9. Interoperabilita' C# <-> Rust (verificata)

Due probe speculari:

- `RUDPV2InteropProbe` (C#): `serve <porta> [cartella] [byte]` / `connect <ip:porta> <npub> <byte> [file]`
- `rust/rudp-core/examples/interop_peer.rs`: stesse modalita', stesse righe di output

| prova | esito |
|---|---|
| client Rust -> server C# | 2 MB con lo stesso sha256 (`8f862ec2…`), file 1 MB `verified=True` |
| client C# -> server Rust | 2 MB con lo stesso sha256 (`346fadb3…`), file 1 MB `verified=true` |
| client Rust -> signaling server C# | PROBE, grant/annuncio, dati e file ricevuti |
| client C# -> signaling server Rust | stessa cosa, lato client C# |
| client Rust <-> client Rust via signaling (3 processi) | A trova B per npub, connessione in 300 ms, testo + file 1 MB con hash verificato |

```bash
# server C#, client rust
dotnet run --project RUDPV2InteropProbe -c Release -- serve 40221
cargo run --release --manifest-path rust/Cargo.toml --example interop_peer -- \
      connect 127.0.0.1:40221 <npub> 2097152 <file>
```

## 10. Limiti dichiarati

- **Nessun test su rete reale**: la predizione delle porte NAT e' in `nat.rs` e nel connettore, ma
  qui non e' verificabile (loopback, nessun NAT). Vale la stessa nota dei documenti C#.
- **Interoperabilita' provata solo su loopback**: il formato ACK ora coincide e i due stack si
  parlano, ma su NAT reali, perdita e riordino non e' stato misurato nulla.
- **`IP_DONTFRAGMENT` non impostato**: la MTU si scopre con `PING_ACK`, ma un path che frammenta in
  silenzio non viene individuato. Su Windows servirebbe `setsockopt(IP_DONTFRAGMENT)`.
- **Nessun rilevamento di inattivita'**: una connessione senza traffico resta aperta per sempre
  (eredita il limite del C#).
- **Signaling senza persistenza**: l'inbox e' in memoria; un riavvio del server perde gli annunci
  (i client ripubblicano ogni 30 s, quindi il degrado e' al massimo un giro di refresh).
- **Server non autenticati da terzi**: la whitelist di federazione e' configurata, non negoziata.
- **Modalita' stream**: il filo non porta il flag `reliable`, quindi lo stream sconosciuto in
  ricezione e' trattato come affidabile (come nel C#). Per il modo stream l'app deve aprire lo
  stream con `open_stream(false)` da entrambe le parti prima dei dati.
