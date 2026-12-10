using System.Runtime.CompilerServices;

// Permette alla probe console di verificare le primitive interne (varint, anti-replay, ack ranges)
// senza esporle come API pubblica del protocollo.
[assembly: InternalsVisibleTo("RUDPV2Probe")]
[assembly: InternalsVisibleTo("RUDPV2SignalProbe")]
