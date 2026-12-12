# RUDP v2 signaling — deploy in Docker su Ubuntu (progetto precompilato)

Sul server non si compila: si spedisce il publish `linux-x64` e l'immagine è solo runtime.

## 1. Struttura

Nel repo, la cartella `deploy/` è il pacchetto da copiare così com'è:

```
deploy/
  docker-compose.yml
  RUDP/
    Dockerfile
    .dockerignore
    .env.example
    SignalingService/     <- publish linux-x64 (in .gitignore: non è sorgente)
```

In remoto gli stessi file, con `.env` al posto di `.env.example`:

```
~/rudp-signaling/
  docker-compose.yml
  RUDP/
    Dockerfile
    .env
    SignalingService/
```

## 2. Pubblicazione (su Windows) e copia

```bash
dotnet publish SignalingService/SignalingService.csproj -c Release -r linux-x64 \
    --self-contained false -o deploy/RUDP/SignalingService

scp -r deploy/* smaciullator@192.168.1.184:~/rudp-signaling/
```

`--self-contained false` = framework-dependent: il runtime sta nell'immagine `runtime:8.0`, il payload
è ~2,5 MB. Se un giorno si pubblica self-contained (`--self-contained true`), la base del Dockerfile
può passare a `mcr.microsoft.com/dotnet/runtime-deps:8.0` (immagine più piccola): la runtime è dentro
il publish. Il resto del Dockerfile non cambia.

## 3. Avvio sul server

```bash
cd ~/rudp-signaling
cp RUDP/.env.example RUDP/.env
nano RUDP/.env                     # PORT, eventuale nsec, federazione

docker compose up -d --build       # nessun SDK: la build è un COPY di 2,5 MB
docker compose logs -f rudp_signaling_server
sudo ufw allow 40001/udp
```

Nei log compare la riga da usare per referenziare il server:

```
RUDP v2 signaling: porta 40001, npub npub1...., federazione in whitelist N
```

Aggiornamento dopo un nuovo publish:

```bash
scp -r deploy/RUDP/SignalingService/* server:~/rudp-signaling/RUDP/SignalingService/
ssh server 'cd rudp-signaling && docker compose up -d --build'
```

## 4. Perché l'immagine è così

| Scelta | Motivo |
|---|---|
| base `runtime:8.0`, non SDK | non si compila niente: nessun SDK da scaricare sul server |
| base `runtime`, non `aspnet` | il servizio non espone HTTP, ha solo un socket UDP |
| `chmod +x /app/SignalingService` | l'apphost ELF copiato da Windows non porta il bit di esecuzione |
| `ENTRYPOINT ["/app/start.sh"]` | usa l'apphost se c'è, altrimenti `dotnet SignalingService.dll` (regge anche il publish con `-p:UseAppHost=false`) |
| `RUN` con `set -eu` e controllo su `SignalingService.dll` | se il publish è sbagliato la build stampa il contenuto di `/app` e si ferma con un messaggio chiaro, invece di fallire su `chmod` |
| `network_mode: host` | il PROBE deve vedere l'IP sorgente reale del peer; nessun timeout conntrack sulle mappature UDP |
| utente `app` + `/app/data` | il worker non gira come root; l'identità ha una directory sua |

In `docker-compose.yml` c'è commentata la variante bridge (`ports: "40001:40001/udp"`) se si preferisce
isolare la porta dal namespace host, accettando il conntrack.

## 5. Identità persistente

Ordine di risoluzione nel worker (`SignalingService/Worker.cs`):

1. `Bech32Identity` (nsec) se impostata in `.env`;
2. altrimenti `IdentityFile` (`/app/data/identity.nsec`): letto se esiste, generato e salvato con
   permessi `0600` al primo avvio.

`/app/data` è il volume nominato `signaling-identity`, quindi l'npub resta lo stesso fra riavvii e
ricreazioni del container. Cancellare il volume cambia l'npub e obbliga ad aggiornare la whitelist dei
peer: è l'unico modo in cui questo deploy si rompe in silenzio.

```bash
docker compose exec rudp_signaling_server cat /app/data/identity.nsec   # nsec: non metterla nei log
```

## 6. Variabili lette dal servizio

I nomi in `.env` sono quelli delle chiavi di configurazione .NET (il provider le confronta senza
distinzione di maiuscole) e `__` separa i livelli annidati:

| Variabile | Chiave | Default |
|---|---|---|
| `PORT` | `Port` | 40001 |
| `BECH32IDENTITY` | `Bech32Identity` | vuota → da file |
| `IDENTITYFILE` | `IdentityFile` | `/app/data/identity.nsec` (Dockerfile) |
| `FEDERATIONWHITELIST__n` | `FederationWhitelist[n]` | elenco vuoto |

Formato federazione: `npub@ip:porta`, IP numerico (gli hostname sono rifiutati con un warning e la
voce viene scartata, quindi il conteggio `whitelist N` nei log va controllato all'avvio).

## 7. Verificato / non verificato

Verificato su questa macchina:

- publish `-r linux-x64 --self-contained false` → apphost ELF + `runtimeconfig` con
  `Microsoft.NETCore.App 8.0.0`, nessun asset nativo esterno da copiare (`NBitcoin.Secp256k1` è
  managed);
- **il payload pubblicato gira su Linux** (WSL Ubuntu, runtime 8.0.34): socket UDP in ascolto su
  `0.0.0.0:41001` (confermato con `ss -lunp`), identità creata con permessi `600`, npub identico al
  secondo avvio;
- `PORT`, `IDENTITYFILE` e `FEDERATIONWHITELIST__0` presi dall'ambiente; voce non valida scartata con
  warning.

**Non verificato**: la `docker build` in sé e i parametri Docker (`USER app`, volume nominato,
`network_mode: host`), perché su questa macchina Docker non è installato. Il primo
`docker compose up -d --build` su Ubuntu è il vero collaudo; se l'apphost non parte, il messaggio è
`exec format error` o `permission denied`, che significano publish senza RID o `chmod` non eseguito.

Limiti noti (non introdotti da Docker):

- nessun healthcheck: l'immagine runtime non ha `ss`/`netstat` e il servizio non espone un endpoint da
  interrogare; `restart: unless-stopped` copre il crash del processo, non il "socket aperto ma muto";
- MTU: `SignalingServerHost` crea l'endpoint con `maxMtu: 9000`; con rete host l'MTU è quello
  dell'interfaccia (nessuno strato in più), ma non è stato provato su link a MTU più basso
  (tunnel/WireGuard). Se i peer non si connettono, il primo sospetto è la frammentazione.

## 8. Se la build dice `chmod: cannot access '/app/SignalingService'`

Significa che nel contesto **non c'è l'apphost Linux**: il publish è sbagliato o è finito in un'altra
cartella. La causa più frequente è aver pubblicato senza `-r linux-x64` su Windows: in quel caso
escono solo `SignalingService.exe` e le dll, e l'eseguibile ELF non esiste.

Controllo sulla macchina remota:

```bash
ls -l ~/rudp-signaling/RUDP/SignalingService | head -20
```

Deve contenere **tutti** questi (tra gli altri):

```
SignalingService          <- apphost ELF, senza estensione
SignalingService.dll
SignalingService.deps.json
SignalingService.runtimeconfig.json
```

Se c'è `SignalingService.exe` e non `SignalingService`, il publish è stato fatto senza RID: rifarlo con

```bash
dotnet publish SignalingService/SignalingService.csproj -c Release -r linux-x64 \
    --self-contained false -o deploy/RUDP/SignalingService
```

e ricopiare `deploy/RUDP/SignalingService/`, senza crearci dentro un altro livello di cartelle
(`RUDP/SignalingService/SignalingService/...` non funziona: il `COPY` porta esattamente il contenuto
di `RUDP/SignalingService/` in `/app`).

Il Dockerfile attuale non si limita a `chmod`: prima verifica `SignalingService.dll`, stampa
l'elenco di `/app` e si ferma con `ERRORE: manca /app/SignalingService.dll ...`, così si vede subito
cosa è arrivato. Se manca solo l'apphost ma la dll c'è, la build prosegue e `start.sh` parte con
`dotnet SignalingService.dll`.
