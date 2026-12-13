# MCCP4 compression

Since 0.22.0 both roles support Telnet option 88 (`0x58`) as **MCCP4**.
[Draft 05][draft] was last edited on 7 September 2026 and expired
on 8 November 2026. It is an informational draft. Each direction can
use a different encoding and stop independently.

## Configure both peers

Configure the options before starting negotiation. For example, to
compress server output and leave client commands plain, use these
settings on the respective endpoints.

```csharp
using telnet_cs.Client;
using telnet_cs.Server;

var serverOptions = new TelnetServerOptions { OfferMccp4 = true };
var clientOptions = new TelnetClientOptions { AcceptMccp4 = true };
```

For two-way compression, enable both `OfferMccp4` and `AcceptMccp4` on
each side. Both default to false and are independent of `EnableMccp`.
The [advanced server preset](server.md#negotiation-order) offers MCCP4
once unless an explicit offer was already made.

- **Client output only.** Enable `OfferMccp4` on the client and
  `AcceptMccp4` on the server. After connecting, call
  `await client.OfferMccp4Async(token)`. A passive client otherwise waits
  for the server's WILL before offering its own direction.
- **Proactive TCP client.** `Client.ConnectAsync` offers immediately if
  `OfferMccp4` is true and the process-wide
  `Client.SkipProactiveOptionNegotiation` is false (default true).
- **Existing stream.** Set `client.Settings` before reading. To offer at
  creation, pass `options: [(Commands.Will, Options.Mccp4)]` and
  `skipProactiveNegotiation: false` to `Client.CreateAsync`.
  MCCP4 takes priority over listed MCCP2/3 options, which are skipped
  while it is pending.

The receiver uses the current `AcceptMccp4` and `EnableMccp4Zstd` settings
for each new offer. Once it advertises its encoding list, that list remains
valid for the rest of the handshake, even if settings change.

Keep reading to process the handshake. A successful offer only starts
negotiation. The sender switches to compressed bytes after BEGIN.
On either endpoint, call `StopMccp4Async(token)` to finish sending
compressed data, or `RequestDisableAsync(Options.Mccp4, token)` to ask
the peer to stop. Use `OfferMccp4Async(token)` to restart.

The library refuses compression over TLS. When configured together,
the server offers MCCP4 first and defers MCCP2/3 until the MCCP4 offer
fails and both directions are clear. Compression wrappers never stack.

## Encodings and limits

The receiver advertises `zstd,deflate` in preference order. Set
`EnableMccp4Zstd = false` for deflate only. The sender picks the first
supported variant and skips unknown requirements. No match produces
WONT. The diagnostic `none` encoding is unsupported.

- Zstandard uses ZstdSharp.Port with an 8 MiB maximum window. The sender
  honors `wlog` or `windowLog` values from 10 through 23. A bare BEGIN
  is sufficient under draft §2.4.5. The receiver advertises bare names
  and rejects additional BEGIN parameters.
- `deflate` uses zlib framing. Raw DEFLATE and gzip autodetection remain
  specific to the MCCP2 client decoder. MCCP3 requires zlib. Each write
  flushes the active stream.
- Encoding lists are limited to 4 KiB and 16 parameters per variant.
  The decoder buffers up to 128 KiB of output at a time. Server limits
  use `MaxDecompressedBytes` for queued output, `MaxCompressedBytes` for
  input since the last output, and `MaxDecompressionRatio` after 64 KiB
  of output. The client uses 256 KiB, 8 MiB and 100 respectively.
  Corrupt data, an invalid switch or a limit violation closes the connection.
  A read that detects EOF before the codec footer and plain WONT reports
  `InvalidDataException`. Call `StopMccp4Async` before closing the transport
  to send a complete stream.

## Wire example

The handshake identifies MCCP4 by option number 88 (hex `58`).
The protocol name never appears on the wire. Encoding names and
parameters use ASCII. This example shows a deflate-only receiver
accepting compression in one direction.

| Sender | Message | Bytes |
| --- | --- | --- |
| Compressor | WILL | `ff fb 58` |
| Receiver | DO | `ff fd 58` |
| Receiver | ACCEPT_ENCODING | `ff fa 58 01 64 65 66 6c 61 74 65 ff f0` |
| Compressor | BEGIN_ENCODING | `ff fa 58 02 64 65 66 6c 61 74 65 ff f0` |

The first byte after BEGIN’s `ff f0` belongs to the encoded stream.
Telnet commands are encoded with the data. The receiver decompresses
before parsing IAC. The sender finishes the codec before sending plain
WONT (`ff fc 58`), even when shutdown was requested by DONT (`ff fe 58`).
During negotiation an unknown subcommand such as `03` receives `ff fa 58 fc 03 ff f0`.

The [protocol tests](../telnet_cs.Tests/Protocol/Mccp4Tests.cs) include
independent Python zlib and Zstandard fixtures. The
[boundary tests](../telnet_cs.Tests/Protocol/Mccp4BoundaryTests.cs) cover
truncation, malformed messages, resource limits, interrupted writes and
constrained Zstandard frames. The
[negotiation tests](../telnet_cs.Tests/Protocol/Mccp4NegotiationTests.cs)
exercise every split point across a codec change, legacy exclusion and
settings changes between offers. The [integration tests](../telnet_cs.Tests/Integration/Mccp4IntegrationTests.cs)
cover TCP and in-memory negotiation, shutdown, restart and legacy fallback.

[draft]: https://www.last-outpost.com/LO/protocols/mccpx/draft-rahjiii-MCCPX-05.md
