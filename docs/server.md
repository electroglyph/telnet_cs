# Server usage guide

`TelnetServer` accepts connections. Each `ServerSession` shares the
[client read and negotiation APIs](client.md#reading-and-writing) and
runs a background reader. These examples use telnet_cs 0.22.5.

## Starting and accepting

This example serves one local connection. Port zero asks the OS to
choose a free port. Read `server.Port` after `Start()`.

```csharp
using System.Net;
using telnet_cs.Protocol;
using telnet_cs.Server;

var options = new TelnetServerOptions
{
    ListenAddress = IPAddress.Loopback,
    Log = Console.WriteLine,
    HandshakeTimeout = TimeSpan.FromSeconds(30),
};
using var server = new TelnetServer(port: 2323, options);
server.Start();
using var session = await server.AcceptSessionAsync();
await ServerShells.RunReplAsync(session);
```

Later snippets assume a cancellation token `ct` and an accepted `session`.
The default listen address is `IPAddress.Any`. For multiple clients, loop
over `AcceptSessionAsync(ct)`, track each handler task and dispose its
session when the handler finishes. Capacity and filter failures close
the rejected socket. Catch the [specific exceptions](#resource-limits)
to keep accepting. An expired TLS or opening deadline throws `TimeoutException`.

Use `AcceptFilter` to inspect the remote endpoint before TLS. To split
acceptance from the opening Telnet preset, replace the accept call with

```csharp
using var pending = await server.AcceptTcpAsync(ct);
// Admission and any TLS handshake have finished.
var session = await server.NegotiateAsync(pending, ct);
```

Call `NegotiateAsync` once on the same server. The pending session and
the returned session are the same object. The handshake clock keeps running.

`Stop()` closes active and pending sessions, stops the listener and status
timer, and clears the port. `Start()` can restart the server. `Dispose()`
also completes the notification queue and prevents restart.

`WaitForClientAsync` reads FIFO notifications for negotiated sessions.
It does not accept sockets. Unread entries survive a restart, so check
`IsConnected`. The queue holds 1,000 entries. A full queue drops the
new notification and increments `QueueDroppedCount`.

## Negotiation order

1. **Opening.** `AcceptSessionAsync` sends only `DO TTYPE` by default.
   Disabling `RequestTerminalType` leaves the opening silent.
2. **Advanced.** Once either side enables an option, the server runs this
   preset once. Defaults are `WILL SGA`, `WILL BINARY`, `DO NAWS` and
   `DO CHARSET`. Enabling `RequestLinemode` replaces the SGA offer with
   `DO LINEMODE` and suppresses automatic ECHO.
3. **Deferred.** TTYPE answers normally release `WILL ECHO` and
   `DO NEW-ENVIRON`. A first answer of `ANSI` delays NEW-ENVIRON until
   the next report. The server skips automatic ECHO for detected MUD
   clients and skips DO when NEW-ENVIRON is already enabled. A TTYPE
   refusal or timeout still requires negotiation to advance.

`RequestTerminalSpeed` defaults on and `RequestXDisplay` defaults off.
Each enables an automatic SEND after the peer's WILL. To initiate TSPEED,
request the option first (see [Querying the client](#querying-the-client)).
`RequestEnvironment` and `RequestSendLocation` have no automatic effect.
Negotiate `Options.OldEnvironment` before calling `RequestEnvironmentAsync`.
`RequestSendLocationAsync` initiates its own negotiation.

With `DisableAllNegotiation` enabled, the server skips the presets and
ignores incoming option negotiations.

`EnableMccp` defaults on. The server offers neither MCCP2 (server output)
nor MCCP3 (client input) unless `OfferMccp2` or `OfferMccp3` is enabled.

For [MCCP4](mccp4.md) (option 88), set `OfferMccp4` to offer compression of server
output in the advanced preset. Set `AcceptMccp4` to accept compressed
client input. Both default off. Set `EnableMccp4Zstd = false` for deflate
only. The server defers configured MCCP2/3 offers until MCCP4 negotiation
fails and both directions are clear. All three protocols refuse compression
over TLS.

## Reading and writing

`ReadAsync()` waits up to 100 ms. An empty string can indicate timeout,
cancellation or EOF. `TerminatedReadAsync` accepts strings, regular
expressions or multiple terminators. See the [client guide](client.md#reading-and-writing)
for deadline, length and cancellation behavior.

```csharp
await session.WriteLineAsync("Welcome"); // Appends CRLF
await session.WriteAsync(rawBytes);      // Doubles literal IAC bytes
await session.SendGaAsync();             // Returns false when local SGA suppresses GA
```

Server text defaults to UTF-8. Set `TextEncoding` to null for Latin-1.
An agreed CHARSET overrides the session encoding.

Set `TelnetServerOptions.AnswerAreYouThere` to reply to inbound `IAC AYT`
with the printable line `[yes]\r\n`. It defaults to off.

## Authentication

Pass a validator returning `Task<bool>`. The timeout applies separately
to each credential line. Use TLS for credentials.

```csharp
if (!await session.AuthenticateAsync(ValidateAsync, TimeSpan.FromSeconds(30), ct))
    return;
await ServerShells.RunReplAsync(session, ct);
```

`LoginUserPrompt` and `LoginPasswordPrompt` default to `"login: "` and
`"Password: "`. The session never automatically echoes input. The client
can still echo locally. See [manual echo control](#game-driven-echo-and-status-reports).
An enabled `Context.Typescript` can record sensitive inbound text.

Invalid credentials retry up to `MaxLoginAttempts` (three attempts total).
A timed-out line ends authentication without retrying.
Both timeout and exhaustion return false. `DisconnectOnExhaustion`
also sends `\r\nLogin failed.\r\n` and closes in either case.
Cancellation throws `OperationCanceledException` and an overlong line
throws `InvalidOperationException`. The background reader pauses during login.

## Resource limits

The server retains the options object. Live settings can affect existing
sessions. Snapshot settings apply to new accepts or sessions. Zero disables
the numeric caps below.

| Option | Default | Snapshot / live | Effect on breach |
|---|---|---|---|
| `MaxConcurrentSessions` | 256 | per accept | `SessionCapacityException`, `RejectedCapacityCount` |
| `MaxConnectionsPerIp` | 16 | per accept | `PerIpCapacityException`, `RejectedPerIpCount` |
| `AcceptFilter` | null | per accept | `ConnectionRefusedByFilterException`, `RejectedFilterCount`. A throwing filter preserves the inner exception and reports `filter-threw` |
| `HandshakeTimeout` | 10 s | snapshot per accept | Close on expiry. An established session attempts to send `\r\nHandshake timeout.\r\n` |
| `IdleTimeout` | 300 s | snapshot per session | Send `\r\nTimeout.\r\n` and close |
| `MaxBufferedTextChars` | 65,536 | per read | Close when background and pending text together exceed the cap |
| `OnBufferCap` | null | per event | Receive `BufferCapEvent` with endpoint, buffered count and cap. Avoid calling back into the session |
| `MaxTerminatedReadChars` | 65,536 | per read | Throw `InvalidOperationException`. Includes credential reads |
| `MaxReplLineLength` | 4,096 | per line | Send `\r\nLine too long.\r\n` and close |
| `MaxEnvironVars` / `MaxEnvironValueChars` / `MaxEnvironKeyChars` | 128 / 4,096 / 256 | per frame | Drop excess variables and oversize entries. The value cap also bounds individual MUD values |
| `MaxTtypeChars` | 256 | per frame | Drop overlong TTYPE answers |
| `MaxMudListItems` / `MaxMudListBytes` | 128 / 256 KiB | per frame | Evict oldest list entries. Skip oversized MSDP, MSSP and GMCP bodies before decoding |
| `MaxMudKeys` | 128 | per frame | Limit MSSP variables and ZMP commands and arguments |
| `MaxDecompressedBytes` | 256 KiB | live | Limit queued decompressed output |
| `MaxDecompressionRatio` | 100 | live | Limit expansion |
| `MaxCompressedBytes` | 8 MiB | live | Limit retained MCCP2/3 input or MCCP4 input since the last output |
| `LoginAttemptDelay` | 1 s | per failure | Delay after bad credentials, timeout and exhaustion |
| `DisconnectOnExhaustion` | false | per failure | Close after exhaustion or a timed-out credential line |

`HandshakeTimeout` starts at TCP acceptance and includes TLS and the preset.
It remains in force until the first decoded text or successful authentication.
Negotiation traffic alone cannot satisfy it. Allow time for the first
keystroke even when the login timeout is longer. Nonpositive handshake
and idle timeouts disable their timers.

Exceeding a compression limit stops MCCP2/3 or closes the MCCP4 connection.
Ratio checks start at 64 KiB of output. MCCP2/3 also requires 1 KiB of input.
For [MCCP4](mccp4.md#encodings-and-limits), the receiver also limits
Zstandard windows to 8 MiB. Disabling a byte or ratio limit leaves the
window limit in place.

Above 100 inbound negotiation frames per second, the storm guard can
suppress refusals and duplicate replies. Agreements and TTYPE replies
remain enabled.

### Stable log codes

`Settings.Log` uses the prefixes `over-capacity:`, `handshake-timeout:`,
`buffer-cap:`, `storm-guard:`, `auth-exhausted:`, `environ-cap:`,
`mud-cap:` and `mccp-output-cap:`. Authentication logs include endpoint,
attempt and reason (bad credentials, timeout or exhaustion).

Set `StatusInterval` before starting the listener. With a logger, each
tick reports aggregate session and rejection counts. Per-session
`rx/tx/idle/tls` details appear when counters change. The default is
20 seconds. Null or a nonpositive interval disables reporting.

## Querying the client

Read passive properties without sending data. Use request methods
sequentially on a session. Some require prior option agreement or
can return a stored answer. TTYPE, TSPEED, X-DISPLAY and both ENVIRON
requests require the peer's WILL. CHARSET can be active in either direction.

```csharp
var timeout = TimeSpan.FromSeconds(5);
await session.RequestEnableAsync(Options.TerminalSpeed, ct);
if (await session.WaitForOptionEnabledAsync(Options.TerminalSpeed, local: false, timeout, ct))
{
    string? speed = await session.RequestTerminalSpeedAsync(timeout, ct);
    Console.WriteLine(speed);
}
```

If the automatic TSPEED probe is still pending, `RequestTerminalSpeedAsync`
waits for its reply. If the method sends first, that request also serves
as the automatic probe. Either way, the server sends only one `TSPEED SEND`
while the two overlap. A second explicit call returns `null` while the
first is waiting. To read a stored speed without sending anything, use
`ClientTerminalSpeed`.

| Request method | Passive property |
| --- | --- |
| `RequestTerminalTypesAsync` | `ClientTerminalTypes` and MTTS-aware `ClientEffectiveTerminalType` |
| `RequestTerminalSpeedAsync` | `ClientTerminalSpeed` |
| `RequestEnvironmentAsync` / `RequestNewEnvironmentAsync` | `ClientEnvironment` / `ClientNewEnvironment` |
| `RequestCharsetAsync` | `ClientCharset` |
| `RequestSendLocationAsync` | `ClientLocation` |
| `RequestXDisplayAsync` | `ClientXDisplay` |

`ClientWindowSize` holds the latest NAWS dimensions. `ClientEffectiveDisplay`
uses the latest X-DISPLAY or ENVIRON DISPLAY. Passive MUD stores include
`MsspData`, `ZmpData`, `AardwolfData` and `AtcpData`.

For named ENVIRON requests, pass the encoded SEND entries as `types`.
Each starts with VAR or USERVAR and can include an escaped name.
Long requests split between entries. A single oversized entry is rejected.

### Server GMCP

Subscribe before offering GMCP so the handler sees the client's first message.
The event runs synchronously on the read path. Queue lengthy work elsewhere.

```csharp
session.GmcpReceived += (package, data) => Console.WriteLine($"{package} {data}");
await session.OfferGmcpAsync(ct);
```

The offer sends WILL GMCP and returns without waiting for agreement.
`session.GmcpEnabled` reports the current state.
Once the client replies DO GMCP, send an unframed UTF-8 body. GMCP JSON
uses UTF-8 independently of the negotiated terminal encoding.

```csharp
if (await session.WaitForOptionEnabledAsync(Options.Gmcp, local: true, TimeSpan.FromSeconds(5), ct))
{
    await session.SendGmcpAsync("Room.Info {}"u8.ToArray(), ct);
}
```

`SendGmcpAsync` adds framing and IAC escaping. It returns false if the
client withdraws agreement while the message waits to be sent.

### Linemode

Set `RequestLinemode = true` to send DO LINEMODE in the advanced preset.

```csharp
await session.SendModeAsync(modeMask);
await session.SendForwardMaskAsync(mask);          // up to 32 octets (throws beyond)
await session.PublishSpecialCharactersAsync();     // SLC SET_LOCAL
await session.RequestRemoteSpecialCharactersAsync();
await session.SendLineflowModeAsync(restartOnAny: true);   // false unless the peer WILLed LFLOW
```

## Game-driven echo and STATUS reports

```csharp
await session.SetEchoAsync(suppress: true);                 // WILL ECHO: we take over echo
await session.WriteWithEchoAsync("Password: ", suppress: true);  // toggle + prompt in one atomic write
```

`suppress: true` offers WILL ECHO to ask the client to stop local echo.
Use `false` to withdraw it. `WriteWithEchoAsync` sends any required
toggle and the prompt in one write. The first manual call suppresses
future automatic ECHO offers. With `DisableAllNegotiation` the prompt
still goes out without a toggle.

`PeerStatusReport` holds the last STATUS IS report or null. Each
`StatusReportItem` contains a verb, option and optional subnegotiation
bytes. Reports never change negotiation state.

## Sessions, context, and timeouts

`session.Context` tracks `ConnectedAtUtc`, `LastActivityUtc` and `Idle`.
Any inbound bytes count as activity, including negotiation. Writes do
not reset the idle timer. Setting `session.Timeout` recalculates the
deadline from the last activity. `IsIdleTimedOut` stays true once it fires.

Despite their names, `CharsReceived` and `CharsSent` count bytes,
including negotiation. Receive counts are taken before decompression.
Send counts are taken after IAC escaping and before compression.
The REPL and status logs show these as `rx` and `tx`. Use `Properties`
for application state and `Typescript` for inbound text only.

## TLS

Set `ServerCertificate` for implicit TLS before the opening preset.
A positive `TlsAutoDetect` window permits plaintext on the same port.
A first byte of `0x16` selects TLS. Other bytes or a sniff timeout select
plaintext. Leave auto-detection disabled when TLS is required. TLS
sessions refuse MCCP2, MCCP3 and MCCP4.

For rotation, `GetServerCertificate` runs once per TLS handshake and
must support concurrent calls. A null result falls back to
`ServerCertificate`. If neither supplies a certificate, the server
can proceed in plaintext. A thrown exception fails that handshake.

## Testing without sockets

`InMemoryPipe.Create()` links two byte streams. Closing one signals EOF
to the other. Use loopback sockets to test TCP acceptance, TLS, urgent
data and per-IP accounting.

```csharp
using telnet_cs.Client;
using telnet_cs.Server;
using telnet_cs.Transport;

var ct = CancellationToken.None;
var (clientStream, serverStream) = InMemoryPipe.Create();
using var session = new ServerSession(serverStream, new TelnetServerOptions(), ct);
using var client = await Client.CreateAsync(clientStream, TimeSpan.FromSeconds(5), ct);
await session.SendOpeningPresetAsync(ct);
await client.ReadAsync(); // Process the server's initial request.
```

## The REPL shell

`ServerShells.RunReplAsync(session, ct)` prints `Ready.` (or
`Ready (secure: TLS).`), then prompts with `"tel:sh> "`. It supports
`help`, `version`, `negotiation`, `stats`, `environ`, `slc` and `quit`.
Set `NeverSendGa = true` to skip Go-Ahead after prompts.

## Background reads

The background reader answers negotiation and buffers text when the
application is idle. It pauses during explicit reads and authentication.
The next read drains buffered text before reading the wire. A saved
wire error surfaces on an otherwise empty read. Cancellation and
disposal do not leave a pending error.

## References

- The [MUD protocol index](mud-protocols/README.md) covers MSDP, MSSP,
  GMCP, MCCP2, MCCP3, [MCCP4](mccp4.md), MTTS, MXP, MSP, ZMP and ATCP.
- See the [Telnet RFCs](telnet-rfcs/), [differences from telnetlib3](divergences.md)
  and [fuzz harness guide](fuzz.md).
