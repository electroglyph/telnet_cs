# Fuzz harness (`telnet_cs.Fuzz`, dev-only)

The solution builds the fuzzer and runs its [unit tests](../telnet_cs.Tests/Fuzz/).
Run the executable separately to generate inputs. It uses a deterministic
seed and a per-iteration timeout (2 seconds by default).

## Modes

The default `--mode both` runs `parser` and `session`. Use `--mode all`
for every harness, or `--list-modes` to see individual names. Use
`--seed` and `--iters` to reproduce a run (defaults 1 and 5000).
`--rounds` sends multiple inputs to the same session or client.

The `mccp` mode exercises MCCP2/3. Use `mccp4` for deflate and Zstandard
negotiation, streaming and shutdown. The `loopback` mode opens local TCP
connections with optional TLS. Both modes are included in `all`.

Every fourth parser, client or session input follows the [coverage plan](../fuzzer.md)
until the wire cases are exhausted. Lower byte limits can truncate these cases.

## Useful invocations

```sh
# Smoke test every harness
dotnet run --project telnet_cs.Fuzz -c Release -- --mode all --iters 10

# Run the legacy MCCP harness on eight workers for up to 60 seconds
dotnet run --project telnet_cs.Fuzz -c Release -- --mode mccp --seconds 60 --jobs 8

# Replay one saved input in the same harness without writing artifacts
dotnet run --project telnet_cs.Fuzz -c Release -- --mode mccp --input crashes/mccp-s1-i42.bin
```

## Artifacts

By default the harness saves failing inputs under `crashes/`. Look for
`<mode>-s<seed>-i<iter>.bin`, a text report with the exception, hex dump,
split points and replay command, and a `.min.bin` file when minimization
reduces the input. The run summary is in `summary.json`. Excessive reply
amplification and the absolute output cap can also fail a run.

## References

Check wire behavior against the [MUD protocols](mud-protocols/README.md)
and [Telnet RFCs](telnet-rfcs/) (start with 854, 855 and 1143). The
[comparison guide](divergences.md) lists known differences from telnetlib3 and the reference behavior for each.
