# Divergences from telnetlib3

Compared telnet_cs 0.22.1 with a local telnetlib3 checkout reporting
version 5.0.0 on 2026-12-12. The IDs are stable, so there are gaps.
A Python writer exception describes a direct call. The receive loop can
catch it, so it does not necessarily disconnect a session.

## Reproducing a difference

From the repository root, use the [probes](repro/) to compare
the responses to simultaneous CHARSET requests (D2).

```sh
TELNETLIB3_PATH=/path/to/telnetlib3 python3 docs/repro/py_d2_charsetsim.py
dotnet run --project docs/repro/csdiv -c Release -- charsetSim
dotnet run --project docs/repro/csdiv -c Release -- clientSim
```

Use the checkout root containing the `telnetlib3` package. The checked-in
logs are historical examples. Some probes replace default callbacks to
isolate the writer's behavior.

## D1 — Withdrawing an outstanding local enable request

With SGA as the example, telnetlib3 sends both `WILL` and `WONT` immediately.
telnet_cs sends `WILL` and queues the withdrawal while the local state is
`WantYes`. The separate peer-side disable path sends `DONT` immediately.

[Negotiation state](../telnet_cs/Protocol/NegotiationState.cs) ·
[Reference probe](repro/py_d1_usdisable.py) · [C# probe output](repro/cs_negqueue.log)

## D2 — Simultaneous CHARSET requests

With a CHARSET request pending, the telnet_cs server replies `REJECTED`
to a crossing request ([RFC 2066 §5](telnet-rfcs/rfc2066.txt)). The
telnetlib3 writer still calls its selector. The default server writer
returns an empty `ACCEPTED` in the probe. Both clients select `UTF-8`
from the same offer.

[Charset responder](../telnet_cs/IO/ByteStreamHandler.Replies.cs) ·
[Reference probe](repro/py_d2_charsetsim.py) ·
[C# server output](repro/cs_charsetsim.log) · [C# client output](repro/cs_clientsim.log)

## D3 — TCP urgent Synch

After a TCP urgent signal, telnet_cs discards in-band data until `IAC DM`
(RFC 854). The reference writer logs the in-band Data Mark and has no
corresponding urgent discard path. The C# probe explicitly enters discard
mode to test the parser. The socket integration test covers the urgent trigger.

[Synch parser](../telnet_cs/IO/ByteStreamHandler.Pump.cs) ·
[Socket tests](../telnet_cs.Tests/Transport/SocketIntegrationTests.cs) ·
[Reference probe](repro/py_d3_synch.py)

## D4 — Default NAWS dimensions

The telnet_cs client defaults to 0 columns and 0 rows. RFC 1073 uses zero to
mean that the corresponding dimension is unspecified. The reference client
defaults to 80 columns and 25 rows.

[Client options](../telnet_cs/Client/TelnetClientOptions.cs) ·
[Reference probe](repro/py_d5_defaults.py) · [C# probe output](repro/cs_nawsdefault.log)

## D5 — Asymmetric TSPEED field order

telnet_cs interprets the comma-separated fields as transmit then receive,
following RFC 1079 §4. telnetlib3 sends and receives them as receive then
transmit. A literal `111,222` produces the same bytes on both sides but
denotes opposite assignments. The symmetric defaults agree.

[TSPEED codec](../telnet_cs/Protocol/TerminalSpeedProtocol.cs) ·
[Reference probe](repro/py_d8_tspeed.py) · [C# probe output](repro/cs_tspeed.log)

## D6 — Responses when negotiation requests cross

If the peer answers D1 with `DO SGA`, telnet_cs now sends the queued
`WONT`. telnetlib3 already sent it and sends nothing more.

In the reverse direction, both send `DO SGA` followed by `DONT SGA`.
If `WILL SGA` then arrives, neither sends another reply. Their state
differs. telnet_cs marks the peer option disabled, while telnetlib3
records it as enabled.

[Negotiation state](../telnet_cs/Protocol/NegotiationState.cs) ·
[Reference probe](repro/py_d6_qbit.py) · [C# probe output](repro/cs_d6_qbit.log)

## D7 — NEW-ENVIRON escaping

telnet_cs escapes `VAR`, `VALUE`, `ESC`, and `USERVAR` as required by
[RFC 1572 §2](telnet-rfcs/rfc1572.txt). The reference encoder only escapes `VAR` and `USERVAR`.
When decoding `ESC VALUE` inside a value, telnet_cs keeps the literal
`VALUE` byte and consumes the escape. telnetlib3 retains the escape byte.
A dangling final `ESC` contributes no byte in telnet_cs and is retained
by the reference.

[Environment codec](../telnet_cs/Protocol/EnvironmentProtocol.cs) ·
[Reference probe](repro/py_d7_environ.py) · [C# probe output](repro/cs_d7_environ.log)

## D8 — Unsupported or malformed subnegotiation

| Input | telnet_cs | telnetlib3 writer |
| --- | --- | --- |
| Unknown LINEMODE command, missing MODE byte or invalid FORWARDMASK verb sequence | Ignore | `ValueError` |
| Invalid LFLOW mode or STATUS SEND without agreement | Ignore | `ValueError` |
| Agreed LFLOW with a valid mode followed by extra bytes | Ignore | Apply the mode |
| CHARSET translation-table verbs | No reply. TTABLE-REJECTED also clears pending state | `NotImplementedError` |


[LINEMODE handler](../telnet_cs/IO/ByteStreamHandler.Linemode.cs) ·
[Reply handlers](../telnet_cs/IO/ByteStreamHandler.Replies.cs) ·
[Reference probe](repro/py_d8_malformed.py) · [STATUS probe](repro/py_d4_raisevssilent.py)

## D9 — Unsolicited TIMING-MARK responses

Without an outstanding `DO TIMING-MARK`, telnet_cs ignores both `WILL`
and `WONT TIMING-MARK`. The reference writer raises `ValueError`.

[Negotiation handler](../telnet_cs/IO/ByteStreamHandler.Negotiation.cs) ·
[Reference probe](repro/py_d4_raisevssilent.py) · [C# probe output](repro/cs_wire.log)

## D10 — ECHO role policy

A telnet_cs server ignores inbound `WILL ECHO`. The reference server
writer raises `ValueError`. The client-side refusal of inbound `DO ECHO`
matches in both libraries, including when the telnet_cs client's legacy
`AllowRemoteEcho` setting is enabled.

[Echo negotiation](../telnet_cs/IO/ByteStreamHandler.Negotiation.cs) ·
[Reference probe](repro/py_d10_echo.py) · [C# probe output](repro/cs_wire.log)

## D11 — LOGOUT role policy

On the client, telnet_cs ignores incoming `DO LOGOUT` and
`WILL LOGOUT`. The telnetlib3 client writer raises `ValueError` for both.

The default servers agree. Both close on `DO LOGOUT` and answer
`WILL LOGOUT` with `DONT LOGOUT`. The probe also demonstrates that replacing
`handle_logout` with a recording callback suppresses the default reply.

[Negotiation handler](../telnet_cs/IO/ByteStreamHandler.Negotiation.cs) ·
[Reference probe](repro/py_d11_logout.py) · [Client DO probe](repro/py_d4_raisevssilent.py)

## D12 — MCCP start markers and corrupt-stream handling

telnet_cs starts inbound MCCP2/3 only with compression enabled, outside TLS,
after option agreement and with no MCCP4 negotiation or stream active.
Clients inflate MCCP2 and servers inflate MCCP3. The telnetlib3 writer
can activate compression on a marker without prior agreement, even
though negotiation separately checks TLS.

On corrupt input, telnet_cs ends the agreement and sends `DONT` for
peer-enabled compression or `WONT` for locally enabled compression.
telnetlib3 clears inbound compression without sending a refusal.

[MCCP start handling](../telnet_cs/IO/ByteStreamHandler.Mud.cs) ·
[Shutdown handling](../telnet_cs/IO/ByteStreamHandler.Pump.cs) ·
[Reference probe](repro/py_d12_mccp.py) · [MCCP tests](../telnet_cs.Tests/Protocol/MccpTests.cs)

## D14 — TSPEED validation and normalization

Both parsers use the first two comma-separated fields. telnet_cs trims
them, requires ASCII digits and strips leading zeros without converting
to a fixed-width integer. telnetlib3 uses Python's `int()` and accepts
signed rates such as `+9600,9600` and `-1,0`. telnet_cs rejects both.

[TSPEED codec](../telnet_cs/Protocol/TerminalSpeedProtocol.cs) ·
[Reference probe](repro/py_d14_tspeed.py) · [C# probe output](repro/cs_d14_tspeed.log)

## D16 — MSDP collection and tuple encoding

Both encode lists as MSDP ARRAYs. telnet_cs also encodes other
non-string enumerables such as sets as arrays, except for tables.
telnetlib3 stringifies values other than lists and dictionaries.
Both stringify tuples, but the scalar text differs, e.g. `('a', 'b')`
in Python and `(a, b)` for a C# value tuple.

[MSDP encoder](../telnet_cs/Protocol/MudProtocol.cs) ·
[Reference probe](repro/py_d16_msdp.py) · [C# probe output](repro/cs_d16_msdp.log)

## D18 — SyncTERM font reply matching

The reference fingerprinting helper looks up only the first syntactic
match, so font id 10000 can hide a later valid id 0. telnet_cs skips the
oversized id and detects the later CP437 reply.

[SyncTERM parser](../telnet_cs/Protocol/SyncTermFont.cs) ·
[Reference probe](repro/py_d18_syncterm.py) · [C# probe output](repro/cs_d18_syncterm.log)

## D19 — ZMP support queries

For `zmp.check` and named `zmp.send-support`, telnet_cs answers
`zmp.support` if the handler approves the command or the command is in the
advertised list. The reference client's named-query policy consults only
the handler, so a listed command without a handler yields `zmp.no-support`.

[ZMP dispatch](../telnet_cs/IO/ByteStreamHandler.Mud.cs) ·
[Reference probe](repro/py_d19_zmp.py) · [C# probe output](repro/cs_d19_zmp.log)

## D20 — Stored and returned TTYPE chains

telnetlib3 records empty and duplicate replies in its environment slots.
telnet_cs stops on an empty reply without adding it to `ClientTerminalTypes`.
It retains a terminating repeat in `ClientTerminalTypes` but excludes it
from the list returned by `RequestTerminalTypesAsync`. A third-slot MTTS
vector remains in the stored chain while effective-type selection uses
the preceding terminal type. Both implementations can record an over-limit
reply before ending the cycle.

[TTYPE storage](../telnet_cs/Server/ServerSession.Collectors.Consumers.cs) ·
[TTYPE requests](../telnet_cs/Server/ServerSession.Collectors.Ttype.cs) ·
[Reference probe](repro/py_d20_ttype.py)

## D21 — CHARSET aliases and empty names

telnet_cs recognizes `USASCII` as an ASCII alias and answers that offer
with `ACCEPTED USASCII`. In the reference probe the client selection
callback returns an empty string and the writer emits an empty
`ACCEPTED`. On receipt of an empty `ACCEPTED`, telnet_cs follows its
rejection path and leaves binary decoding unlatched. The reference
adopts the empty name and forces binary.

[Charset codec](../telnet_cs/Protocol/CharsetProtocol.cs) ·
[Charset reply handlers](../telnet_cs/IO/ByteStreamHandler.Replies.cs) ·
[Reference probe](repro/py_d21_charset.py) · [C# probe output](repro/cs_wire.log)

## D22 — MSDP array parsing makes progress on foreign delimiters

The telnetlib3 array parser stalls on a table close inside an array.
The telnet_cs parser returns to the enclosing frame at a
table close and skips other stalled delimiter bytes. The C# regression
tests cover both the codec and the session dispatch path.

[MSDP parser](../telnet_cs/Protocol/MudProtocol.cs) · [Historical reference output](repro/py_d22_msdparray.log)

## D23 — MSDP table parsing skips stray bytes

The telnetlib3 nested-table parser advances only for a variable entry
or a table close. The telnet_cs parser skips stray bytes in nested
tables so the loop advances. The top-level parser already advances
past stray bytes in both libraries.

[MSDP parser](../telnet_cs/Protocol/MudProtocol.cs) · [Historical reference output](repro/py_d23_msdptable.log)

## D24 — SLC defaults are isolated per session

telnet_cs stores SLC entries as values in separate working and default
tables per instance. In the reference, a shallow table copy shares SLC
objects, so mutating an entry can affect another session and the shared
defaults.

[LINEMODE state](../telnet_cs/Protocol/LinemodeState.cs) ·
[Reference probe](repro/py_d24_slcpollution.py) · [C# probe output](repro/cs_d23_d26.log)

## D25 — SLC DEFAULT for an unsupported function

For an SLC function without a configured default, telnet_cs returns
`NOSUPPORT` with the disabled value 255. The telnetlib3 default path
dereferences the missing row and raises `AttributeError` at the writer
boundary.

[LINEMODE state](../telnet_cs/Protocol/LinemodeState.cs) ·
[Reference probe](repro/py_d25_slcdefault.py) · [C# probe output](repro/cs_d23_d26.log)

## D26 — MUD payload decoding before CHARSET

Until CHARSET negotiates an encoding, telnet_cs tries UTF-8 first for MUD
text that uses the best-effort decoder, then falls back to Latin-1. With
the reference writer's default ASCII environment encoding, the same
decoder path tries ASCII and falls back to Latin-1. UTF-8 bytes for `é`
therefore yield `é` in telnet_cs and `Ã©` in the reference probe.

[Encoding selection](../telnet_cs/IO/ByteStreamHandler.Mud.cs) ·
[Payload codec](../telnet_cs/Protocol/MudProtocol.cs) ·
[Reference probe](repro/py_d26_muddecode.py)

## D27 — IAC interrupts a pending option negotiation

An `IAC` in the option position abandons the pending negotiation in
telnet_cs and starts a new IAC sequence. The reference writer retains the
pending verb and uses the next eligible byte as its option. For
`IAC DO IAC h i`, telnet_cs delivers `hi`. The reference consumes
`h` as the option and replies `WONT 104`, leaving `i` as data.

[Parser](../telnet_cs/IO/ByteStreamHandler.Parsing.cs) ·
[Framing tests](../telnet_cs.Tests/ByteStream/IacSbFramingTests.cs)

## D28 — Optional AYT response

The telnetlib3 default `handle_ayt` logs and sends no response. Both
telnet_cs roles are silent by default. Enabling `AnswerAreYouThere`
makes telnet_cs send the printable line `[yes]\r\n`.

[AYT handler](../telnet_cs/IO/ByteStreamHandler.Parsing.cs) ·
[Control tests](../telnet_cs.Tests/Client/ControlSignalTests.cs)
