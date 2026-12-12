# RUDP v2 signaling — immagine di solo runtime.
# Il progetto arriva GIA' pubblicato per linux-x64: qui non si compila niente.
#
# Contesto di build = questa cartella (deploy/RUDP), che contiene SignalingService/ col publish:
#   docker build -t rudp-signaling .        (oppure: docker compose up -d --build dalla radice)
#
# Il publish atteso e':
#   dotnet publish SignalingService/SignalingService.csproj -c Release -r linux-x64 \
#       --self-contained false -o deploy/RUDP/SignalingService
# Senza -r linux-x64 su Windows non viene prodotto l'apphost Linux (esce SignalingService.exe):
# la build lo rileva e si ferma dicendo cosa manca.
# Se un giorno si pubblica self-contained, la base puo' diventare
# `mcr.microsoft.com/dotnet/runtime-deps:8.0` (immagine piu' piccola, la runtime e' nel publish).

FROM mcr.microsoft.com/dotnet/runtime:8.0

WORKDIR /app
COPY SignalingService/ ./

# 1) verifica esplicita del payload (meglio un errore leggibile che "chmod: cannot access")
# 2) apphost: il bit di esecuzione si perde copiando da Windows
# 3) start.sh sceglie l'apphost se c'e', altrimenti `dotnet SignalingService.dll`
#    (regge anche il publish con -p:UseAppHost=false)
RUN set -eu; \
    ls -la /app; \
    if [ ! -f /app/SignalingService.dll ]; then \
        echo "ERRORE: manca /app/SignalingService.dll — il publish linux-x64 non e' stato copiato in RUDP/SignalingService/" >&2; \
        exit 1; \
    fi; \
    if [ -f /app/SignalingService ]; then \
        chmod +x /app/SignalingService; \
    else \
        echo "ATTENZIONE: apphost assente, parto con 'dotnet SignalingService.dll'"; \
    fi; \
    printf '#!/bin/sh\nif [ -x /app/SignalingService ]; then exec /app/SignalingService "$@"; fi\nexec dotnet /app/SignalingService.dll "$@"\n' > /app/start.sh; \
    chmod +x /app/start.sh; \
    mkdir -p /app/data; \
    chown app:app /app/data

# identita' persistente (nsec): sta qui, fuori dalla cartella dei binari
VOLUME ["/app/data"]

ENV Port=40001 \
    IdentityFile=/app/data/identity.nsec \
    DOTNET_NOLOGO=1

USER app
EXPOSE 40001/udp
ENTRYPOINT ["/app/start.sh"]
