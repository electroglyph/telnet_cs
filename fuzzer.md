# Fuzzer coverage plan

The parser, client and session generators now interleave random inputs with
standalone commands, WILL/DO-prefixed subnegotiations and all four negotiation
verbs for every option byte. This establishes input coverage. Runtime coverage
remains unverified.

## Remaining work

1. Pin the sweep in generator tests. Check every command, all 256 option
   numbers, both directions, size limits, split points and deterministic replay.
2. Verify delivery through both roles. Assert exact replies and callbacks for
   terminal settings, environment, CHARSET, STATUS, LFLOW, LINEMODE, GMCP,
   the other MUD extensions and COM port framing. Include refusal, withdrawal
   and repeated requests. Feed collector replies while requests are pending.
3. Compare negotiation transitions with RFC 1143, including crossed requests
   and queued reversals. Check whole and fragmented input yield the same state.
4. Verify MCCP2/3/4 startup, refusal, fallback, simultaneous directions,
   restart and return to plain text. Check TLS suppression and loopback
   timeouts across supported platforms.
5. When execution is authorized, run focused tests, the full suite and each
   mode with fixed seeds. Measure branch coverage by handler and role, record
   gaps and add regression cases. Confirm saved inputs reproduce failures.
