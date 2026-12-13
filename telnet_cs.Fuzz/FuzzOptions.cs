namespace telnet_cs.Fuzz;

/// <summary>
/// Parsed command-line settings for one fuzz run. Immutable after parsing.
/// </summary>
internal sealed record FuzzOptions
{
    required public int Seed { get; init; }

    required public int Iters { get; init; }

    required public int MaxBytes { get; init; }

    required public FuzzMode Mode { get; init; }

    required public string OutDir { get; init; }

    required public int PerIterTimeoutMs { get; init; }

    required public int Rounds { get; init; }

    required public string CorpusDir { get; init; }

    required public string InputFile { get; init; }

    required public int Jobs { get; init; }

    required public int Seconds { get; init; }

    required public bool NoMinimize { get; init; }

    required public bool ListModes { get; init; }

    required public bool Faults { get; init; }

    public static string Usage => """
        telnet_cs.Fuzz — standalone telnet abuse harness (not part of `dotnet test`).

        Usage:
          dotnet run --project telnet_cs.Fuzz -c Release -- [options]

        Options:
          --seed <int>       PRNG seed; re-running with the same seed replays the same inputs (default 1).
          --iters <int>      Iteration count, > 0 (default 5000).
          --max-bytes <int>  Max input bytes per iteration, 1..65536 (default 2048).
          --mode <name>      parser | session | client | auth | codec | encoding | input |
                             write | term | mccp | proto | accept | repl | request |
                             tlssniff | caps | mccp4 | loopback | storm | both | all (default both).
                             both = parser+session; all = every harness.
          --rounds <int>     Sequential inputs per session/client iteration, 1..16 (default 1).
          --corpus-dir <dir> Novelty-corpus directory: novel inputs are saved here and
                             sampled by later runs (default "" = disabled).
          --out <dir>        Crash artifact directory (default crashes).
          --timeout-ms <int> Per-iteration hang guard, 10..30000 ms (default 2000).
          --input <file>     Replay one input file through each selected harness
                             instead of generating inputs (no artifacts saved).
          --jobs <int>       Parallel fuzz workers, 1..64 (default 1). Iteration
                             content is job-independent: seed + index fix bytes.
          --seconds <int>    Stop starting new iterations after N seconds,
                             0 = no budget (default 0).
          --no-minimize      Skip crash minimization (save raw repro only).
          --faults           Inject a one-shot read/write IOException every 8th
                             iteration to exercise transport-failure paths.
          --list-modes       Print harness names and exit.
          --help, -h         Print this text.

        Crash artifacts: <out>/<mode>-s<seed>-i<iter>.bin + .txt (input bytes,
        hex dump, split points, exception, minimized repro). Re-run with the
        printed replay line to reproduce the crashing input.
        """;

    public static bool TryParse(string[] args, out FuzzOptions? options, out string error)
    {
        ArgumentNullException.ThrowIfNull(args);
        var seed = 1;
        var iters = 5000;
        var maxBytes = 2048;
        var mode = FuzzMode.Both;
        var outDir = "crashes";
        var timeoutMs = 2000;
        var rounds = 1;
        var corpusDir = string.Empty;
        var inputFile = string.Empty;
        var jobs = 1;
        var seconds = 0;
        var noMinimize = false;
        var listModes = false;
        var faults = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--help" or "-h")
            {
                options = null;
                error = string.Empty;
                return false;
            }

            // Value-free switches sort before the value-taking flags below.
            if (args[i] is "--no-minimize")
            {
                noMinimize = true;
                continue;
            }

            if (args[i] is "--list-modes")
            {
                listModes = true;
                continue;
            }

            if (args[i] is "--faults")
            {
                faults = true;
                continue;
            }

            if (!TakeValue(args, ref i, out var value))
            {
                options = null;
                error = $"Missing value for '{args[i]}'. Use --help.";
                return false;
            }

            var flag = args[i - 1];
            switch (flag)
            {
                case "--seed":
                    if (!int.TryParse(value, out seed))
                    {
                        return Fail($"--seed needs an integer, got '{value}'.", out options, out error);
                    }

                    break;
                case "--iters":
                    if (!int.TryParse(value, out iters) || iters <= 0)
                    {
                        return Fail($"--iters needs a positive integer, got '{value}'.", out options, out error);
                    }

                    break;
                case "--max-bytes":
                    if (!int.TryParse(value, out maxBytes) || maxBytes is < 1 or > 65536)
                    {
                        return Fail($"--max-bytes needs 1..65536, got '{value}'.", out options, out error);
                    }

                    break;
                case "--mode":
                    var parsed = value switch
                    {
                        "parser" => (FuzzMode?)FuzzMode.Parser,
                        "session" => (FuzzMode?)FuzzMode.Session,
                        "client" => (FuzzMode?)FuzzMode.Client,
                        "auth" => (FuzzMode?)FuzzMode.Auth,
                        "codec" => (FuzzMode?)FuzzMode.Codec,
                        "encoding" => (FuzzMode?)FuzzMode.Encoding,
                        "input" => (FuzzMode?)FuzzMode.Input,
                        "write" => (FuzzMode?)FuzzMode.Write,
                        "term" => (FuzzMode?)FuzzMode.Term,
                        "mccp" => (FuzzMode?)FuzzMode.Mccp,
                        "proto" => (FuzzMode?)FuzzMode.Proto,
                        "accept" => (FuzzMode?)FuzzMode.Accept,
                        "repl" => (FuzzMode?)FuzzMode.Repl,
                        "request" => (FuzzMode?)FuzzMode.Request,
                        "tlssniff" => (FuzzMode?)FuzzMode.TlsSniff,
                        "caps" => (FuzzMode?)FuzzMode.Caps,
                        "mccp4" => (FuzzMode?)FuzzMode.Mccp4,
                        "loopback" => (FuzzMode?)FuzzMode.Loopback,
                        "storm" => (FuzzMode?)FuzzMode.Storm,
                        "both" => (FuzzMode?)FuzzMode.Both,
                        "all" => (FuzzMode?)FuzzMode.All,
                        _ => null,
                    };
                    if (parsed is null)
                    {
                        return Fail($"--mode needs parser|session|client|auth|codec|encoding|input|write|term|mccp|proto|accept|repl|request|tlssniff|caps|mccp4|loopback|storm|both|all, got '{value}'.", out options, out error);
                    }

                    mode = parsed.Value;
                    break;
                case "--out":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return Fail("--out needs a directory.", out options, out error);
                    }

                    outDir = value;
                    break;
                case "--timeout-ms":
                    if (!int.TryParse(value, out timeoutMs) || timeoutMs is < 10 or > 30000)
                    {
                        return Fail($"--timeout-ms needs 10..30000, got '{value}'.", out options, out error);
                    }

                    break;
                case "--rounds":
                    if (!int.TryParse(value, out rounds) || rounds is < 1 or > 16)
                    {
                        return Fail($"--rounds needs 1..16, got '{value}'.", out options, out error);
                    }

                    break;
                case "--corpus-dir":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return Fail("--corpus-dir needs a directory.", out options, out error);
                    }

                    corpusDir = value;
                    break;
                case "--input":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return Fail("--input needs a file path.", out options, out error);
                    }

                    inputFile = value;
                    break;
                case "--jobs":
                    if (!int.TryParse(value, out jobs) || jobs is < 1 or > 64)
                    {
                        return Fail($"--jobs needs 1..64, got '{value}'.", out options, out error);
                    }

                    break;
                case "--seconds":
                    if (!int.TryParse(value, out seconds) || seconds is < 0 or > 86400)
                    {
                        return Fail($"--seconds needs 0..86400, got '{value}'.", out options, out error);
                    }

                    break;
                default:
                    return Fail($"Unknown argument '{flag}'. Use --help.", out options, out error);
            }
        }

        options = new FuzzOptions
        {
            Seed = seed,
            Iters = iters,
            MaxBytes = maxBytes,
            Mode = mode,
            OutDir = outDir,
            PerIterTimeoutMs = timeoutMs,
            Rounds = rounds,
            CorpusDir = corpusDir,
            InputFile = inputFile,
            Jobs = jobs,
            Seconds = seconds,
            NoMinimize = noMinimize,
            ListModes = listModes,
            Faults = faults,
        };
        error = string.Empty;
        return true;
    }

    private static bool Fail(string message, out FuzzOptions? options, out string error)
    {
        options = null;
        error = message;
        return false;
    }

    private static bool TakeValue(string[] args, ref int index, out string value)
    {
        if (index + 1 >= args.Length)
        {
            value = string.Empty;
            return false;
        }

        index++;
        value = args[index];
        return true;
    }
}
