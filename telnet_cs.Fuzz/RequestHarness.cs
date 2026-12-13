namespace telnet_cs.Fuzz;

using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Protocol;
using telnet_cs.Server;

/// <summary>
/// Request target: establishes negotiation state from the input, then fires
/// one server-role <c>Request*Async</c> collector with a short timeout. The
/// request is picked by the first input byte so every collector is reachable;
/// the answering bytes come from the rest of the input. Returns the outbound
/// signature mixed with a hash of the collected values, so novel answers
/// count as novel behavior.
/// </summary>
internal static class RequestHarness
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(30);

    public static async Task<(long Outbound, long Hash)> RunAsync(FuzzInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        TelnetServerOptions options = new()
        {
            IdleTimeout = Timeout.InfiniteTimeSpan,
            StatusInterval = null,
            IsWriteConsole = false,
        };
        using FuzzStream stream = new();
        using ServerSession session = new(stream, options, CancellationToken.None)
        {
            MillisecondReadDelay = 1,
        };
        int flags = input.Bytes.FirstOrDefault();
        int which = flags % 7;
        byte[] codes = [24, 32, 35, 36, 39, 42, 23];
        byte option = codes[which];
        byte[]? types = null;
        if ((flags & 8) != 0)
        {
            // Keep both unagreed requests and requests with a real WILL.
            stream.Enqueue([255, 251, option]);
            if (which is 3 or 4)
            {
                types = [.. Enumerable.Repeat<byte[]>([0, 65, 2, 3, 255], 1 + flags % 80).SelectMany(static entry => entry)];
            }
        }

        if ((flags & 16) != 0)
        {
            byte[] payload = which switch
            {
                0 => [0, .. "xterm"u8],
                1 => [0, .. "9600,38400"u8],
                2 => [0, .. "host:0"u8],
                3 or 4 => [0, 0, .. "TERM"u8, 1, .. "ansi"u8],
                5 => [2, .. "UTF-8"u8],
                _ => [.. "here"u8],
            };
            stream.Enqueue(EnvironmentProtocol.FrameSubnegotiation(option, payload));
        }

        foreach (var (start, length) in Feed.Chunks(input))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int skip = start == 0 && length > 0 ? 1 : 0;
            stream.Enqueue(input.Bytes.AsSpan(start + skip, length - skip));
            _ = await session.ReadAsync(TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false);
        }

        var collected = which switch
        {
            0 => string.Join("\n", await session.RequestTerminalTypesAsync(PollTimeout, cancellationToken).ConfigureAwait(false)),
            1 => await session.RequestTerminalSpeedAsync(PollTimeout, cancellationToken).ConfigureAwait(false) ?? string.Empty,
            2 => await session.RequestXDisplayAsync(PollTimeout, cancellationToken).ConfigureAwait(false) ?? string.Empty,
            3 => Flatten(await session.RequestEnvironmentAsync(PollTimeout, types, cancellationToken).ConfigureAwait(false)),
            4 => Flatten(await session.RequestNewEnvironmentAsync(PollTimeout, types, cancellationToken).ConfigureAwait(false)),
            5 => await session.RequestCharsetAsync(PollTimeout, cancellationToken).ConfigureAwait(false) ?? string.Empty,
            _ => await session.RequestSendLocationAsync(PollTimeout, cancellationToken).ConfigureAwait(false) ?? string.Empty,
        };
        var (count, hash) = stream.OutboundSignature();
        return (count, FuzzSignature.Mix(hash, FuzzSignature.ForText(collected)));
    }

    private static string Flatten(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return string.Join("\n", values.OrderBy(static kv => kv.Key, StringComparer.Ordinal).Select(static kv => $"{kv.Key}={kv.Value}"));
    }
}
