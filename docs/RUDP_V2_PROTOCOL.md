# RUDP v2 — protocollo implementato

Documento di riferimento per lo stack `RUDP.V2` (cartella `RUDP/V2`). Descrive il formato sul filo,
l'handshake, il percorso dei dati e le misure fatte in loopback. La v1 (`BaseRUDPSocket`) resta in
piedi e invariata per non rompere i consumer esistenti.

## 1. Requisiti che il design doveva soddisfare

| Requisito | Come è risolto | Dove |
|---|---|---|
| identità = coppia di chiavi asimmetriche | Schnorr BIP340 sull'handshake, npub Nostr | `V2Crypto`, `RudpConnection.HandleHello/HandleAccept` |
| connessione diretta p2p | invariata (hole punch / connessione locale) | endpoint, fuori dal perimetro v2 |
| connessione iniziale sicura | handshake firmato + ECDH effimero + binding npub atteso | idem |
| massima velocità | AEAD per pacchetto, header 16 B, frame nel ciphertext, MTU discovery | `Wire`, `V2Crypto`, `ProbePathMtu` |
| blocco replay | packet number + anti-replay window 64 + conn id in AAD | `AntiReplayWindow`, `OnDatagram` |
| 2 modalità (ack / stream) | stesso framing, flag `reliable` per stream | `SendStream.Reliable` |
| ritrasmissione, riordino, cwnd | ACK a bitmap, loss detection, reorder buffer, cwnd+pacing | `ProcessAck`, `HandleLoss`, `CongestionControl` |
| chunking efficiente | segmenti da `MTU - 32 - 16`, nessun `CHUNKS_PRESENTATION` | `Send`, `TryBuildDataPacket` |

## 2. Formato sul filo

### Header (in chiaro, 16 byte, fisso)

```
 0   1   2      3      4 ........ 11   12 ........ 15
+---+---+------+------+-------------+---------------+
| 0x52 0x50 | ver |type |  conn id 8  | packet number |
+---+---+------+------+-------------+---------------+
```

- magic `0x52 0x50` ("RP"): un datagramma casuale non viene più interpretato come header valido;
- `ver = 1`: version negotiation (`VERSION_NEGOTIATION`) per i peer di versione diversa;
- `type`: `0` handshake, `1` data (1-RTT), `2` version negotiation;
- `conn id`: 8 byte casuali scelti dall'iniziatore, presenti in OGNI pacchetto. Serve al demux, come
  AAD (un pacchetto di un'altra sessione non decifra), e per la migrazione di path (l'endpoint può
  cambiare, la connessione resta);
- `packet number`: monotono per direzione, mai riusato, usato per nonce AEAD, riordino, ACK, anti-replay.

Il resto del datagramma è `payload cifrato + tag 16 byte`. **Tutti i frame stanno dentro il ciphertext**:
i metadati (stream id, offset, dimensione) non sono osservabili.

Overhead per pacchetto: **16 (header) + 16 (tag) + ~5 (frame header) ≈ 37 byte**. A MTU 1500 il payload
utile è il 97,5% (in v1 era ~76% contando header da 141 B e un ACK da 137 B per pacchetto).

### Frame

| tipo | nome | contenuto |
|---|---|---|
| 0 | PAD | `len` + byte ignorati (usato per arrivare all'MTU target) |
| 1 | STREAM_DATA | `stream id`, `offset`, `len`, `data` |
| 2 | STREAM_FIN | `stream id`, `final size` |
| 3 | STREAM_RESET | `stream id`, `code` (riservato) |
| 4 | ACK | `largest`, `ack delay`, `range count`, `{gap, len}[]` |
| 5 | MAX_STREAM_DATA | `stream id`, `max offset` |
| 6 | PING | `token` |
| 7 | PING_ACK | `datagram size` (risposta al PING, usato per l'MTU) |
| 8 | HANDSHAKE_DONE | nessun payload (lato client, prova di possesso chiave) |
| 9 | FILE_OFFER | `stream id`, `size`, `sha256[32]`, `name len`, `name` |
| 10 | FILE_ACCEPT | `stream id`, `offset` (offset di ripresa) |

Variabili in formato varint compatto (1, 2, 4 o 8 byte, prefisso a 2 bit).

## 3. Handshake (1 RTT)

```
C -> S  HELLO   {ver, npub_C, target_npub, client_random16, eph_C32, sig64}
S -> C  ACCEPT  {ver, npub_S, server_random16, eph_S32, sha256(HELLO), sig64}
C -> S  DATA[HandshakeDone]        (primo pacchetto AEAD: prova di possesso delle chiavi)
```

- Le firme coprono il payload **senza** il campo firma: `schnorr(sha256(payload))` con la chiave
  long-term. È l'unica operazione asimmetrica della sessione (0,45 ms circa).
- `target_npub` dichiara chi si vuole contattare: il server rifiuta se non è lui. **Il client verifica che
  `npub_S` sia quello atteso** (quello richiesto alla coordinazione o configurato): un signaling server
  compromesso non può più dirottare la connessione su un altro peer.
- `sha256(HELLO)` dentro l'ACCEPT lega la risposta alla richiesta: niente replay di un ACCEPT vecchio.
- Chiavi: `secret = ECDH(eph_C, eph_S)` sulla sola X (simmetrica anche con ricostruzione `0x02`),
  poi `HKDF-SHA256(secret, salt = client_random ‖ server_random, info = "rudp1 session keys")` → 72 byte:
  `k_c2s[32] ‖ iv_c2s[4] ‖ k_s2c[32] ‖ iv_s2c[4]`. **Chiavi separate per direzione** e IV indipendenti.
- Forward secrecy: le chiavi effimere vivono solo nella sessione.
- Il client ritrasmette HELLO ogni 300 ms per 10 s; un HELLO duplicato fa rimandare lo stesso ACCEPT
  (le chiavi sono deterministiche dagli stessi random), senza creare una seconda connessione.

## 4. Cifratura per pacchetto

- `nonce[12] = iv[4] ‖ packet_number BE[8]`, `AAD = header in chiaro`, AES-GCM-128 con tag 16 B.
  `AesGcm` è istanziato una volta per keyset (per pacchetto costava più del cifrato stesso).
- Rekey deterministico: l'epoch è `packet_number / 2^24`, quindi entrambi i lati ruotano le chiavi allo
  stesso punto senza negoziazione (`HKDF(chiave, "rudp1 rekey")`). Il ricevente tiene la chiave
  precedente per la coda in volo.
- Misura su questa macchina: **0,43 µs/pacchetto** (2,3 M pkt/s, 3,1 GB/s) contro 0,45 ms di firma +
  0,29 ms di ECDH per pacchetto nella v1.

## 5. Anti-replay

- `AntiReplayWindow` RFC 4303 su 64 pacchetti: tutto ciò che è sotto la finestra o già visto viene
  scartato **dopo** la verifica AEAD (non si può avvelenare lo stato con pacchetti non autentici).
- Il conn id nell'AAD impedisce di iniettare in una sessione un pacchetto appartenente a un'altra.
- Il session id della v1 (mai validato) sparisce: il ruolo lo coprono conn id + packet number.

## 6. Stream: modalità ack e stream

- Uno stream è una sequenza di byte con offset assoluto. Il framing è identico nelle due modalità.
- **Ack mode** (`OpenStream(true)`): i segmenti entrano in `_sent`, vengono ritrasmessi se persi e
  consegnati in ordine. È la modalità di `Send`, dei file e di tutto ciò che deve arrivare.
- **Stream mode** (`SendUnreliable`): i segmenti non sono tracciati; il ricevente non bufferizza, consegna
  con l'offset e il chiamante vede i buchi.
- **Flow control** per stream: `MAX_STREAM_DATA` con finestra iniziale 1 MB, aggiornata a metà consumo.
- **Riordino**: buffer `SortedDictionary<offset, data>` (max 4 finestre), consegna in ordine e drenaggio
  dei segmenti che si incastrano.
- Gli stream completati vengono rilasciati (`CleanupStreams`) e gli id chiusi memorizzati per scartare i
  duplicati tardivi.

## 7. ACK, loss detection, PTO

- **ACK a bitmap**: `largest` + fino a 8 range (gap/len). Un ACK copre decine di pacchetti, e viene
  mandato ogni 2 pacchetti oppure entro 10 ms — non uno per pacchetto come in v1.
  **Nota (porting Rust, `docs/RUDP_V2_RUST.md`)**: questo encoder ometteva la lunghezza del primo
  range e il decoder la ricostruiva a partire da `largest`, mentre i `gap` erano calcolati dal low del
  range precedente: con più di un range e la testa più lunga di un pacchetto i range venivano letti
  spostati in alto di `len0`, il mittente considerava confermati pacchetti mai arrivati (perdita
  silenziosa) e il trasferimento si fermava. **Corretto in entrambi gli stack** scrivendo e leggendo
  `first_len` dopo `range_count`; il campo è ora parte del formato.
- **Loss detection** senza aspettare il timeout: `largest - pn >= 3` oppure tempo > `9/8 · srtt`.
  Ritrasmissione **selettiva** dei soli frame persi (i segmenti tornano in `Retransmit`).
- **RTO/PTO**: `srtt + 4·rttvar`, minimo 200 ms, backoff esponenziale fino a 8×. È l'ultima rete di
  sicurezza quando gli ACK non arrivano affatto.
- **RTT**: ogni packet number è trasmesso una volta sola, quindi il campione non è ambiguo (niente
  problema di Karn); si sottrae l'ack delay dichiarato dal ricevente.

## 8. Congestion control + pacing

- `cwnd` in **byte in volo** (non byte/secondo come in v1), iniziale `10 · MSS`.
- Slow start (`cwnd += acked`) sotto `ssthresh`, poi congestion avoidance (`cwnd += MSS·acked/cwnd`).
- Perdita: dimezzamento **al massimo una volta per RTT** (non per pacchetto).
- **Pacing**: token bucket a `cwnd / srtt`, così la finestra non viene svuotata in un burst che riempie
  i buffer dei router.
- Gli ACK non consumano `cwnd` (altrimenti il mittente non libererebbe mai la finestra).

## 9. File con resume

Il file è un normale stream affidabile con metadati:

```
FILE_OFFER {stream, size, sha256, name}
FILE_ACCEPT {stream, offset}     ← il ricevente chiede da dove ripartire
... STREAM_DATA ...
STREAM_FIN  {stream, size}       ← il ricevente verifica lo sha256 e rinomina .part
```

- Il ricevente tiene `<nome>.part`, calcola lo sha256 incrementale (anche sui byte già presenti) e
  chiede `offset = lunghezza del .part`.
- Al FIN verifica l'hash: match → rinomina, mismatch → cancella il `.part`.
- Nessun packet type dedicato al contenuto, nessun "confirm per chunk": ritrasmissione, riordino e
  flow control sono quelli dello stream.

## 10. MTU discovery

- Si parte da 1400 B (sicuro su Internet) e si sonda `1500` e `MaxMtu` con un PING paddato alla
  dimensione esatta; il peer risponde `PING_ACK` con la dimensione del datagramma ricevuto.
- `PathMtu` cresce solo se il pacchetto grande è effettivamente arrivato. Su loopback sale a 9000,
  cioè segmenti da ~8,9 KB.

## 11. API

```csharp
var ep = new RudpEndpoint(port: 0, nsecBech32: null, maxMtu: 1500);
ep.IncomingConnection += conn => { /* lato server */ };
ep.Start();

var conn = await ep.ConnectAsync(remoteEP, expectedNPubBech32);

uint s = conn.OpenStream(reliable: true);
conn.Send(s, buffer);            // ack mode, ritrasmesso
conn.SendUnreliable(7, buffer);  // stream mode
conn.CloseStream(s);

await conn.SendFileAsync(path, "nome-remoto.bin");
conn.FileReceived += e => { /* e.Path, e.Size, e.HashVerified */ };
conn.DataReceived += e => { /* e.StreamId, e.Offset, e.Data */ };
```

## 12. Misure (loopback, Release, MTU 9000)

Probe: `RUDPV2Probe` (suite completa) e `RUDPV2FileProbe` (file con resume).

| Prova | v1 (stesso host) | v2 |
|---|---|---|
| handshake | ~700 ms (MTU 1500) | **27–34 ms** |
| payload > 1359 B | corrotto | integro |
| 5 MB affidabili | ~1,3 KB/s (mai completato in tempo utile) | **34 MB/s**, integro |
| 2 MB con 5% di perdita simulata | non gestito | **52 MB/s**, integro |
| file 2 MB + resume 500 KB | non completava mai | **620 ms**, sha256 verificato |
| file 4 MB + resume 500 KB | — | **340 ms**, sha256 verificato |
| overhead on-wire (5 MB) | ~24% (header+ACK) | **2,7%** |
| CPU per pacchetto | ~1,24 ms (firma+ECDH) | ~0,5 µs (AEAD) |

Sul loopback con MTU 9000 il throughput è limitato dal numero di pacchetti al secondo del singolo
thread di ricezione, non dal protocollo.

## 13. Cosa manca (prossimi passi)

1. **Signaling v2**: la signaling service parla ancora v1. Serve un ruolo v2 ("coordino due peer") o un
   adapter che traduce; finché non c'è, la v2 si connette solo per endpoint diretto.
2. **Migrazione delle app** (Client WinForms, SignalingServer) alla nuova API.
3. **Test su rete reale**: perdita, riordino, NAT simmetrici, path con MTU 1200.
4. **Rimozione della v1** quando le app sono migrate.
5. **Estensioni**: STREAM_RESET cablato (ora è definito ma non usato), NACK/FEC opzionale per la
   modalità stream, rotazione del conn id su migrazione.
