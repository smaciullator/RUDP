# RUDP v2 — Signaling server (firma + cifratura, federazione in whitelist)

Implementazione in `RUDP/V2/Signaling`. Risponde ai requisiti: gli endpoint pubblicati non sono
manipolabili da un server o da un attore in rete, non sono leggibili da chi non è il destinatario,
e ogni peer può usare 1–3 server indipendenti che si scambiano gli annunci fra loro.

## 1. Envelope

```
chiaro (90 byte + ct + 64)
  0      version = 2
  1      kind: 0 announce | 1 revoke
  2..3   flags (riservati)
  4..35  from_npub  (x-only, 32)
  36..67 to_npub    (32, tutti zero = annuncio pubblico)
  68..79 nonce      (12, casuale)
  80..87 created_at (ms, u64 LE)
  88..89 ct_len     (u16 LE)
  90..   payload (in chiaro se pubblico, AEAD se to_npub != 0)
  ...    sig (64, Schnorr dell'autore su header‖payload)
```

Payload:

```
u8 versione(1) | 32 from | 32 to | u8 kind | u64 counter | u64 created_at
u8 n_endpoint | n × { u8 flags(bit0=locale) | u16 mtu | u16 len | utf8 endpoint }
```

- **Firma**: Schnorr dell'autore su `sha256(header‖payload)`. Il server la verifica senza decifrare.
  Impossibile iniettare o alterare endpoint; `id` dell'envelope = `sha256(header‖payload)`.
- **Chiave di coppia**: `HKDF-SHA256(ECDH_x(A,B), salt = min(pubA,pubB)‖max(pubA,pubB), info = "rudp/v2/signaling/announce")`.
  Il salt è **canonico** (ordinato): altrimenti A e B deriverebbero chiavi diverse — è il bug classico
  che non emerge finché non provi la connessione in entrambe le direzioni.
- **AEAD**: AES-GCM, nonce casuale nell'header, `AAD = header`. Quindi il binding è totale: cambiare
  `from`, `to`, `nonce`, `created_at` o `ct_len` rompe il tag.
- **Anti-riflessione**: `from`/`to` sono ripetuti dentro il payload cifrato e confrontati con l'header
  all'apertura. Un envelope A→B riflesso ad A non si apre (il destinatario non è A) e, anche se si
  aprisse, il binding interno lo smaschererebbe.
- **Freschezza**: `created_at` nel payload + `counter` monotono per coppia `(from,to)`. Il destinatario
  scarta `counter <= ultimo visto` e timestamp fuori dalla finestra (±60 s / TTL 90 s).
- **Revoca**: stesso envelope con `kind = 1` e lista endpoint vuota; `counter = precedente + 1`, quindi
  batte qualsiasi replay di un annuncio più vecchio senza bisogno di tombstone persistenti.

## 2. Perché il server non può barare

| Azione del server | Esito |
|---|---|
| inventare endpoint per un peer | serve la `nsec` del peer: firma non producibile |
| modificare il ciphertext | firma invalida → `ANNOUNCE` rifiutato con ack negativo |
| modificare l'header (from/to) | firma invalida; e il payload cifrato conterrebbe altri valori |
| riproporre un annuncio vecchio | scartato da timestamp/contatore; al massimo causa un tentativo verso endpoint stantii, che l'handshake v2 non autentica |
| leggere gli endpoint di un annuncio *pair* | impossibile: chiave ECDH della coppia |
| leggere gli endpoint di un annuncio *pubblico* | sì, per definizione (modalità "chi ha il mio npub mi trova") |

Il server resta utile perché fa quello che gli compete: **osserva l'endpoint sorgente** (PROBE) e
consegna gli annunci al destinatario. La garanzia è sull'integrità e sull'identità, non sul segreto
dell'indirizzo verso il server.

## 3. Un solo socket (vincolo NAT)

Il `PROBE` e i dati escono **dallo stesso socket UDP**: il mapping NAT che il server osserva è quello
che il peer dovrà forare, e il traffico di annuncio tiene vivo il binding (senza, scade in 30–120 s).
Un socket separato produrrebbe un mapping diverso e inutilizzabile.

Effetto: i tre `PROBE` verso tre server diversi danno fino a tre endpoint osservati, che il peer
pubblica tutti insieme. È il segnale con cui il destinatario deduce l'algoritmo NAT
(`Same/Incremental/Decremental/Skip/Random`, già in `NATUtilities`) e prova la porta successiva sui
NAT simmetrici.

## 4. Protocollo di signaling

Messaggi lunghezza-prefissata (`u8 tipo, u32 len, payload`) su **stream 0** della connessione v2 con
il server. Nessuna modifica al trasporto: sono byte applicativi su uno stream affidabile.

| tipo | nome | direzione | contenuto |
|---|---|---|---|
| 1 | PROBE | peer → server | nonce |
| 2 | PROBE_ACK | server → peer | nonce, ttl, endpoint osservato |
| 3 | ANNOUNCE | peer → server | envelope |
| 4 | ANNOUNCE_ACK | server → peer | id envelope, ok, motivo |
| 5 | FETCH | peer → server | lista autori (0..8) |
| 6 | DELIVER | server → peer | envelope |
| 7 | FWD | server → server | envelope |

`FETCH` con lista vuota = "dammi tutto ciò che hai per me" (pair indirizzati a me + annunci pubblici).
Il client lo manda appena si connette, così recupera quanto pubblicato mentre era offline.

## 5. Server: inbox e limiti

- Inbox `(from,to) → envelope`, TTL **90 s**, sweep ogni 10 s.
- Max **128** envelope per destinatario, eviction del più vecchio.
- `FETCH` limitato a **32** risultati.
- Rate limit annunci: **8 ogni 10 s per npub** (finestra, non 1 ogni 5 s: un peer pubblica
  legittimamente un burst pubblico+grant+revoca — il limite a 1/5s trovato dai test strozzava il burst).
- Un `ANNOUNCE` il cui autore non coincide con l'npub della sessione viene rifiutato (motivo 3).
- Annuncio pair: consegna immediata al destinatario se connesso; altrimenti resta in inbox.

## 6. Federazione (whitelist)

- Ogni server ha la propria identità `nsec`; la whitelist è una lista di **npub** dei server ammessi.
- La connessione fra server è una normale connessione v2: l'handshake **prova** l'npub, quindi la
  whitelist non è aggirabile falsificando l'IP.
- Mesh completa, **un solo hop**: chi riceve un `FWD` lo memorizza e non lo ritrasmette.
  Deduplica per id envelope (seen-set con TTL).
- Apre la connessione solo il server con npub lessicograficamente minore → un link per coppia.
- Quando un link di federazione nasce, il server gli riversa l'inbox corrente (`FlushInboxTo`), così un
  server che entra dopo recupera comunque gli annunci ancora validi.
- Un server fuori whitelist che si connette viene trattato come un peer normale: i suoi `FWD` sono
  ignorati e non entra nella mesh (verificato nei test).

## 7. Modalità

- **Pubblica** (`to = 0`): payload in chiaro, firma obbligatoria. Chiunque abbia l'npub la recupera con
  `FETCH`. Scoperta aperta, autorizzazione delegata all'handshake (`RequirePeerNPub`).
- **Pair** (`to = npub`): payload AEAD. Solo il destinatario legge endpoint e può tentare. Serve per
  "concedo la connessione a te".

Le due convivono: `SignalingClient.PublishPublic` controlla la pubblica, `Grant(npub)` aggiunge un
pair, `Revoke(npub)` invia il pair di revoca.

## 8. Whitelist nel handshake

Decisione presa e implementata: l'autorizzazione non vive solo nell'annuncio, ma anche nel handshake.
`RudpEndpoint.PeerAcceptFilter` è un predicato sull'npub che il ricevente valuta **prima** di completare
l'handshake in ingresso (`RudpConnection.HandleHello`): se ritorna false non viene inviato l'ACCEPT e la
sessione non nasce. Serve perché il server conosce comunque l'endpoint osservato: senza questo filtro
chiunque lo apprenda potrebbe tentare la connessione, e la cifratura dell'annuncio proteggerebbe solo
il contenuto, non la porta.

Lato mittente la stessa garanzia è data da `ConnectAsync(ep, expectedNPub)`: se risponde un'altra
identità la connessione viene rifiutata.

## 9. Verifiche eseguite

`dotnet run --project RUDPV2SignalProbe -c Release` — 26 test, tutti verdi:

- envelope: apre solo il destinatario, un terzo non apre, from/to corretti, endpoint recuperati;
- ciphertext alterato → firma non valida; header alterato → firma non valida;
- annuncio pubblico leggibile e verificabile da chiunque; auto-riflessione impossibile;
- mesh di 3 server federati completa; server fuori whitelist escluso;
- PROBE: il peer conosce il proprio endpoint osservato;
- A su S1 → B su S3: annuncio pair consegnato via federazione, indirizzato a B, contatore corretto;
- C su S2 non riceve alcun annuncio pair;
- ANNOUNCE manomesso rifiutato, valido accettato, autore diverso dalla sessione rifiutato;
- revoca consegnata e envelope rimosso dall'inbox;
- annuncio pubblico recuperato con FETCH;
- whitelist nel handshake: C non completa la connessione a B, A sì.

Envelope con 2 endpoint: **258 byte** (90 header + 40 payload + 16 tag + 64 firma + endpoint).

## 10. Dal npub alla connessione (`PeerConnector`)

```
ConnectAsync(npubB)
  1. cerco l'annuncio di B in cache; se manca, FETCH e attendo fino a 2,5 s
  2. Grant(B): pubblico un annuncio pair verso B  -> B entra in finestra di punch
  3. espando i candidati (diretti + predizione NAT)
  4. PUNCH verso tutti i candidati ogni 300 ms (apre il mio mapping)
  5. handshake in sequenza, 1,5 s per candidato, primo che riesce vince
  6. registro la connessione e avviso l'app
```

- **PUNCH** è un datagramma di 16 byte (solo header, nessun payload) che esce dallo **stesso socket**
  dei dati: serve solo ad aprire il mapping NAT verso il destinatario. Non prevede risposta e non ha
  stato: chi lo riceve lo ignora.
- **Perché B fora**: quando riceve un annuncio *pair* indirizzato a lui, `PeerConnector` apre una
  finestra di punch di 6 s verso gli endpoint annunciati. Un annuncio **pubblico** non fa partire
  nulla — altrimenti chiunque potrebbe farci mandare pacchetti.
- **Predizione NAT**: dai candidati con lo stesso IP si deduce l'algoritmo
  (`NATUtilities.GuessUserNATPortAlgorithm`) e si provano le porte successive; sui NAT simmetrici è
  l'unico modo, sui NAT cone il primo candidato basta.
- **Doppia connessione simultanea**: se A e B si connettono nello stesso istante, entrambi tengono la
  connessione con `ConnectionId` minore e chiudono l'altra (`Terminate` invia un frame `CLOSE`).
- **Chiusura esplicita**: `RudpConnection.Close()` manda un frame `CLOSE` al peer, così non restano
  connessioni fantasma quando un tentativo viene abbandonato.

Verificato da `RUDPV2ConnectProbe`: A su S1 e B su S2 federati, A si connette a B **per npub** in
pochi ms su loopback, 512 KB integri, stream senza ack, file 3 MB con sha256, npub sconosciuto →
timeout, peer non autorizzato → handshake rifiutato.

## 11. Limiti dichiarati

- Il server vede `from`/`to` e l'endpoint sorgente: metadati inevitabili in questa architettura.
- Gli annunci pubblici sono leggibili da chiunque abbia l'npub (per definizione).
- `Announcement` lato client scarta duplicati per contatore: due annunci identici ravvicinati
  (stesso counter) vengono deduplicati.
- Presenza non condivisa fra server: il `FWD` è in broadcast sulla mesh (full mesh, n piccolo). Con
  molti server servirà la `PRESENCE` rimandata.
- Un server compromesso può trattenere o ritardare annunci (DoS), non alterarli.
- La predizione NAT è best-effort e **non è verificabile su loopback** (non c'è NAT): va provata su
  rete reale con NAT simmetrici.
- Il responder non fa MTU discovery: usa il MTU di default (1400) in uscita finché non riceve un
  pacchetto più grande. Asimmetria voluta, non un bug, ma migliorabile.
