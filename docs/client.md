# Client usage guide

Use `Client.ConnectAsync` for TCP and `Client.CreateAsync` for an existing
`IByteStream`. Both return a disposable `Client` implementing `IClient`.
The examples use telnet_cs 0.22.3.

## Connecting

```csharp
using System.Text;
using System.Text.RegularExpressions;
using telnet_cs.Client;
using telnet_cs.Protocol;

var options = new TelnetClientOptions
{
    TerminalTypes = ["xterm-256color", "xterm"],
    TerminalSpeed = "38400,38400",
    TextEncoding = Encoding.UTF8,
    WindowWidth = 100,
    WindowHeight = 40,
};
using var client = await Client.ConnectAsync(
    "mud.example.com", 4000, options, timeout: TimeSpan.FromSeconds(10));
```

The default timeout is 30 seconds. For implicit TLS set `UseTls = true`.
`TlsHost` sets the name for SNI and certificate validation. You can also
set `TlsValidationCallback`, `TlsClientCertificates` and `TlsProtocols`.
TLS starts before Telnet. There is no STARTTLS upgrade.

For a custom transport, pass the stream directly. See the
[in-memory example](server.md#testing-without-sockets) for both ends.

```csharp
using var client = await Client.CreateAsync(byteStream, TimeSpan.FromSeconds(5), cancellationToken);
```

## Configuring answers

`ConnectAsync` copies the options. To change a running client, update
`client.Settings`. A client created with `CreateAsync` starts passive by
default. Configure answers before the first read. Reads and negotiation
waiters process incoming requests.

| Setting | Answers |
|---|---|
| `TerminalType` / `TerminalTypes` | TTYPE walks the list, repeats the last entry once, then restarts. A single name defaults to `unknown` |
| `TerminalSpeed` | TSPEED uses transmit then receive (default `38400,38400`). The first two fields are trimmed and must contain ASCII digits. Leading zeros are stripped |
| `WindowWidth` / `WindowHeight` | NAWS clamps each dimension to 0–65535. Zero (default) means unspecified |
| `EnvironmentUser` / `EnvironmentUserVars` | ENVIRON can report USER and custom values alongside TERM, LANG, COLUMNS, LINES and COLORTERM |
| `EnvironmentDisplay` | For spontaneous INFO updates. DISPLAY is omitted from automatic SEND replies |
| `CharsetOffers` | Outbound CHARSET preferences default to UTF-8, LATIN1, US-ASCII. An empty list disables outbound requests. Incoming offers are selected independently |
| `XDisplayLocation` / `SendLocation` | X-DISPLAY and SNDLOC answers |
| `TextEncoding` | Defaults to UTF-8. LANG uses `en_US.` plus the encoding web name without hyphens, or `C` when the effective encoding is null |
| `AllowRemoteEcho` | Retained for compatibility. The client always refuses inbound `DO ECHO` |
| `AcceptMccp4` | Accept [MCCP4](mccp4.md) (option 88) from the server. Defaults off. Both directions refuse compression over TLS |
| `OfferMccp4` | Offer outgoing MCCP4. Defaults off. Passive clients wait for the server offer or an explicit `OfferMccp4Async()` |
| `EnableMccp4Zstd` | Allow Zstandard alongside deflate for MCCP4. Defaults on |
| `EnableMccp` | Enable inbound MCCP2 and outbound MCCP3 independently of MCCP4. Defaults on. Compression is refused over TLS |
| `AnswerAreYouThere` | Reply to inbound `IAC AYT` with the printable line `[yes]\r\n`. Defaults to off |
| `EnableGmcp` / `EnableZmp` | Both default on. ZMP uses `ZmpSupportedCommands` and `ZmpCheckHandler` for support queries |
| `EnableMudOptions` | MSDP, MSSP, MSP, MXP, Aardwolf and ATCP default off |
| `EnableComPort` | RFC 2217 framing defaults on |
| `Log` / `IsWriteConsole` / `EnableBell` | Diagnostics and console output. BEL arrives as data regardless of `EnableBell` |

`Client.TerminalType`, `Client.TerminalSpeed` and `Client.IsWriteConsole`
provide process-wide defaults. Client write logs go to both `Settings.Log`
and `Client.Trace`. Read handlers use `Settings.Log`.

Spontaneous ENVIRON INFO updates prefer NEW-ENVIRON when agreed and
fall back to OLD-ENVIRON.

## Reading and writing

```csharp
string chunk = await client.ReadAsync();
string prompt = await client.TerminatedReadAsync("login: ", TimeSpan.FromSeconds(5));
string hp = await client.TerminatedReadAsync(new Regex(@"HP:\d+"), TimeSpan.FromSeconds(5));

await client.WriteLineAsync("look"); // Appends CRLF
await client.WriteAsync(rawBytes);   // Doubles literal IAC bytes
await client.SendCommand(Commands.AreYouThere);
```

Read examples are alternatives. `ReadAsync()` waits up to 100 ms and can
return `""` on timeout, cancellation or EOF. Reads serialize. The default
`MillisecondReadDelay` is 16 ms.

Terminated reads return text through the first match and keep suffix text
in its original form for the next read. The overall timeout includes all
polling slices. `ReadExactlyAsync` counts UTF-16 code units, returns an
empty string immediately for a zero count, and reports caller cancellation
as `OperationCanceledException`.

`MaxTerminatedReadChars` defaults to 65,536 UTF-16 units before the
match (zero disables it). A split literal delimiter can extend past
that limit. A regex must already match when the limit is exceeded.
Terminated reads support multiple delimiters and throw `TimeoutException`
on timeout, `OperationCanceledException` on cancellation and
`InvalidOperationException` on overflow.

Text is decoded incrementally. With `TextEncoding = null`, reads use
Latin-1 until a SyncTERM switch or CHARSET agreement. BINARY writes
default to UTF-8 even when the setting is null. An agreed CHARSET takes
over for reads and BINARY writes. Without local BINARY, non-ASCII text
throws `EncoderFallbackException`. Pass `Client.LegacyLineFeed` as the
second argument to `WriteLineAsync` for a bare LF.

For login, match the actual prompts. Use TLS for credentials.

```csharp
await client.TerminatedReadAsync("login: ", TimeSpan.FromSeconds(5));
await client.WriteLineAsync(username);
await client.TerminatedReadAsync("Password: ", TimeSpan.FromSeconds(5));
await client.WriteLineAsync(password);
```

## Negotiation and control commands

`RequestEnableAsync` sends DO to the peer. Wait for its WILL with
`local: false`. Use `local: true` for an option the client provides,
such as window size. Repeated requests are suppressed while pending.
An explicit request can retry a refused option.

```csharp
await client.RequestEnableAsync(Options.SuppressGoAhead);
bool agreed = await client.WaitForOptionEnabledAsync(
    Options.SuppressGoAhead, local: false, timeout: TimeSpan.FromSeconds(5));
```

`WaitForOptionEnabledAsync` returns false on timeout. The more general
`WaitForNegotiationAsync` takes a predicate and throws `TimeoutException`.
Both honor cancellation and preserve text read while waiting.

Update the window dimensions when the terminal changes. The client
sends only changed sizes and only after the server agrees to NAWS.

```csharp
client.Settings.WindowWidth = 120;
client.Settings.WindowHeight = 43;
await client.RefreshWindowSizeAsync();
```

- `GoAheadReceived` fires for unsuppressed GA. `SendGaAsync` returns
  false when local SGA suppresses the command.
- `SendTimingMarkAsync` sends a request. The reply is processed on read.
- `SendEorAsync` returns false unless the peer has sent DO EOR.
- `SendSynchAsync` sends urgent DM followed by in-band IAC DM.
  It and `ReceiveUrgentAsync` require TCP urgent data support.

## Linemode and retro input

After LINEMODE is agreed, import/export the server's special characters
(RFC 1184):

```csharp
await client.ImportRemoteSpecialCharactersAsync();
await client.ExportSpecialCharactersAsync();
```

`LinemodeBuffer.Feed` handles character, line and word erasure, TRAPSIG
and forward masks. Inspect the returned `Echo` and `Data` for each key.
`InputFilter.CreateAtascii()` and `CreatePetscii()` translate the longest
matching key sequence first. Call `Flush()` after the ESC delay (350 ms
by default) to release a lone ESC.

SyncTERM font selection can change the client decoder only when
`TextEncoding` is null and CHARSET has not selected an encoding.
`TelnetAccessories.Hexdump` formats wire bytes. Use
`MttsProtocol.TryParseBitvector` to parse a third TTYPE reply and
`MttsCapabilities` to interpret the bits.

## References

- The [MUD protocol index](mud-protocols/README.md) covers MSDP, MSSP,
  GMCP, MCCP2, MCCP3, [MCCP4](mccp4.md), MTTS, MXP, MSP, ZMP and ATCP.
- See the [Telnet RFCs](telnet-rfcs/), [differences from telnetlib3](divergences.md)
  and [fuzz harness guide](fuzz.md).
