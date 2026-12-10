# Migrazione alla v2: come si usa

La v1 (`BaseRUDPSocket`, `RUDPClient`, `RUDPSignalingServer`) resta nel repo e compila: serve solo
come riferimento finché non viene rimossa. I consumer sono stati migrati allo stack `RUDP.V2`.

## 1. Signaling server (servizio)

`SignalingService` ora ospita `SignalingServerHost`.

`appsettings.json`:

```json
{
  "Port": 40001,
  "Bech32Identity": "nsec1...",           // vuoto = identita' effimera generata all'avvio
  "FederationWhitelist": [
    "npub1....@203.0.113.10:40002",       // npub del server + suo endpoint
    "npub1....@203.0.113.11:40003"
  ]
}
```

Regole:

- la whitelist è **full mesh** fra i server che devono scambiarsi annunci (ogni server elenca tutti gli altri);
- l'identità del federato è verificata nell'handshake: un IP giusto con npub sbagliato non entra;
- `Bech32Identity` vuoto = identità nuova a ogni riavvio, e allora **anche i peer** devono
  riconfigurarsi: in produzione va fissata.

Avvio locale senza servizio:

```
dotnet run --project RUDPClient -c Release -- --run-server 40001 --nsec nsec1...
```

## 2. Client console

```
RUDPClient --nsec <nsec> --server <npub@ip:porta> [--server ...] [--port <porta>]
           [--grant <npub>] [--peer <npub>] [--send "testo"] [--file <path>]
```

- `--grant <npub>`: pubblica l'annuncio cifrato verso quel peer (consenso alla connessione);
- `--peer <npub>`: risolve l'npub, fora e si connette;
- `--send`, `--file`: inviano rispettivamente un testo sullo stream affidabile e un file con hash.

Esempio (due peer sullo stesso host):

```
# terminale 1 (accetta A)
RUDPClient --nsec <nsecB> --server <npubS1>@127.0.0.1:40001 --grant <npubA> --port 40002

# terminale 2 (si connette a B)
RUDPClient --nsec <nsecA> --server <npubS1>@127.0.0.1:40001 --grant <npubB> --peer <npubB> --send "ciao"
```

## 3. Client WinForms

- `Client/Form1.cs` usa `RudpPeerSession`; la griglia dei peer è costruita a runtime (npub, endpoint,
  MTU, byte, cwnd, srtt, disconnect).
- I tre campi `SigServer1..3` nelle impostazioni ora vogliono il formato **`npub@ip:porta`**.
- Sotto la tabella è stata aggiunta una barra con campo npub e i pulsanti **Connect** / **Grant**.
- Invio dati/stream/file sono mappati su stream affidabile (0), stream senza ack (1) e trasferimento file v2.

> Nota onesta: il form compila ma non è stato eseguito (nessun display in questo ambiente). La logica
> che usa la sessione è la stessa verificata dalle probe headless.

## 4. Cosa è stato verificato eseguendo

| prova | esito |
|---|---|
| `RUDPV2Probe` | trasporto: 5 MB integri a ~34 MB/s, stream, file 2 MB con resume |
| `RUDPV2SignalProbe` | signaling: 26 test (envelope, federazione, revoca, whitelist) |
| `RUDPV2ConnectProbe` | npub → connessione, 512 KB, stream, file 3 MB, casi negativi |
| console a 3 processi | server + 2 client reali: A connesso a B in 10 ms, dato ricevuto |

## 5. Prossimi passi

1. Test su rete reale: NAT simmetrici, perdita, riordino (la predizione delle porte è best-effort).
2. MTU discovery anche lato responder.
3. Rimozione della v1 quando nessun consumer la usa più.
