# telnet_cs

An async Telnet client and server library for .NET 11 (C# 15).

Fair warning: this is 100% GMO, non-organic clanker generated code.

This started out as a plain telnet client/server lib, then telnetlib3 was
features were ported in by clanker, and many things have been audited and
tested and fixed since.

See the [known differences from telnetlib3](docs/divergences.md).

Thanks and respect to jquast and all the other contributors of
[telnetlib3](https://github.com/jquast/telnetlib3).

Mostly AI generated text follows.

## Install

```sh
dotnet add package telnet_cs
```

To build a local package, run `dotnet pack telnet_cs/telnet_cs.csproj -c Release`
and add the resulting package directory as a NuGet source.

## Getting started

- [Client guide](docs/client.md) — Use `Client.ConnectAsync` for TCP or
  implicit TLS, or `Client.CreateAsync` for an existing byte stream.
  Configure terminal answers, read prompts, send commands and handle
  window changes. The client processes negotiation while you read.
- [Server guide](docs/server.md) — Start a `TelnetServer` and call
  `AcceptSessionAsync` for each connection. A `ServerSession` handles
  negotiation in the background. It supports login prompts, manual echo
  control, idle timeouts, resource limits and a diagnostic REPL.
- [MCCP4 guide](docs/mccp4.md) — Both roles support option 88 (draft 05)
  since 0.22.0. Set `OfferMccp4` on the sender and `AcceptMccp4` on the
  receiver. Both default off. Each direction negotiates Zstandard or
  zlib deflate independently. Invalid compressed input closes the connection.

## Protocol support

- [Telnet](docs/telnet-rfcs/) — NVT, IAC escaping, RFC 1143 negotiation,
  Synch, BINARY, ECHO, SGA, STATUS, TIMING-MARK, LOGOUT, EOR, NAWS,
  TTYPE, TSPEED, X-DISPLAY, SNDLOC, LINEMODE, LFLOW, old and new ENVIRON,
  CHARSET and COM-PORT framing. RCTE is refused.
- [MUD extensions](docs/mud-protocols/README.md) — GMCP, MSDP, MSSP,
  MSP, MXP, ZMP, ATCP, Aardwolf-102 and MTTS. See the
  [server GMCP example](docs/server.md#server-gmcp) for UTF-8 messages.
- Compression — MCCP2 sends server output to the client. MCCP3 sends
  client input to the server. Server offers are opt-in. MCCP2/3 receivers
  end the agreement on corrupt input. All compression is refused over TLS.
- Retro terminals — ATASCII, PETSCII, Atari ST and Big5-BBS codecs,
  [key translation and client-side line editing](docs/client.md#linemode-and-retro-input).

See the [changelog](CHANGELOG.md) for release details.

## Testing

With the .NET 11 SDK and runtime installed, build and run the suite.

```sh
dotnet test telnet_cs.sln -c Release
```

Filter by test name or class for a focused run.

```sh
dotnet test telnet_cs.sln -c Release --filter "FullyQualifiedName~Mccp"
dotnet test telnet_cs.sln -c Release --filter "FullyQualifiedName~RetroEncodingTests"
```

Check formatting before submitting changes.

```sh
dotnet format --verify-no-changes
```

See [contributing](CONTRIBUTING.md) and the [fuzz harness guide](docs/fuzz.md).
