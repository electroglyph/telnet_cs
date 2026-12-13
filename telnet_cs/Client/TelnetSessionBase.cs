namespace telnet_cs.Client;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Protocol;
using telnet_cs.Transport;

/// <summary>
/// The shared base for the Telnet <see cref="Client.Client"/> and the
/// server-side session: owns the byte stream, the terminated-read buffer
/// (<see cref="PendingText"/>) plus its atomic drain/append/prepend
/// helpers, GO-Ahead fan-out, and the terminator search helpers the
/// terminated reads poll on. Protocol negotiation lives in the
/// <see cref="telnet_cs.IO.ByteStreamHandler"/> the derived sessions drive.
/// </summary>
public abstract partial class TelnetSessionBase : IBaseClient
{
    private protected (Encoding? Encoding, Decoder? Decoder) TextDecoderState { get; set; }

    /// <summary>
    /// The default time out ms.
    /// </summary>
    protected const int DefaultTimeoutMs = 100;

    /// <summary>
    /// The terminated-read buffer limit in characters (the reference
    /// <c>_DEFAULT_LIMIT</c> of 65536): a terminated read whose buffer
    /// passes this without locating its terminator throws instead of
    /// growing without bound (the C# analog of
    /// <c>LimitOverrunError</c>).
    /// </summary>
    protected const int TerminatedReadLimit = 65536;

    /// <summary>
    /// The default read delay ms.
    /// </summary>
    public const int DefaultMillisecondReadDelay = 16;

    /// <summary>
    /// The byte stream.
    /// </summary>
    private readonly IByteStream byteStream;

    // Serializes every PendingText read and write (see the property).
    private readonly Lock pendingTextLock = new();
    private string pendingText = string.Empty;

    /// <inheritdoc/>
    public int MillisecondReadDelay { get; set; } = DefaultMillisecondReadDelay;

    /// <summary>
    /// Raised when an unsuppressed Go-Ahead arrives (RFC 858 §5: GA is a NOP
    /// only while Suppress-GA is in effect; otherwise it is the NVT
    /// turn-taking signal). Raised synchronously on the read path that
    /// received it. GA suppressed by agreement is consumed silently and never
    /// raises this event.
    /// </summary>
    public event EventHandler? GoAheadReceived;

    /// <summary>
    /// Raises <see cref="GoAheadReceived"/>. Fed to the per-read handler's
    /// hook so the signal survives handler-per-read construction.
    /// </summary>
    protected void OnGoAheadReceived() => GoAheadReceived?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Text read past a terminator by a terminated read, held for the next
    /// plain read so pipelined data is never lost. Terminated reads cut
    /// their result at the first terminator and stash the remainder here;
    /// plain reads drain it before touching the wire.
    /// This plus <c>TerminatedReadAsync</c> polling is the replacement for
    /// the reference <c>readuntil</c>/<c>readline</c>/<c>eager</c> family:
    /// an unterminated wait throws <c>TimeoutException</c> (never a
    /// partial), at the cost of one rolling-window poll per
    /// millisecond-spin step.
    /// All access serializes on <c>pendingTextLock</c>: compound updates
    /// use the atomic <c>DrainPendingText</c> / <c>AppendPendingText</c> /
    /// <c>PrependPendingText</c> helpers so operator-concurrent readers
    /// neither lose nor duplicate bytes. The helpers take only this lock,
    /// so an outer lock may be held across them only when it is always
    /// taken outside this one (the server drain holds <c>pumpLock</c>).
    /// </summary>
    protected string PendingText
    {
        get { lock (pendingTextLock) { return pendingText; } }
        set { lock (pendingTextLock) { pendingText = value; } }
    }

    /// <summary>
    /// Atomically drains <see cref="PendingText"/>, leaving it empty.
    /// </summary>
    /// <returns>The stashed text, or empty when none was stashed.</returns>
    protected string DrainPendingText()
    {
        lock (pendingTextLock)
        {
            string drained = pendingText;
            pendingText = string.Empty;
            return drained;
        }
    }

    /// <summary>
    /// Atomically appends <paramref name="text"/> to
    /// <see cref="PendingText"/>.
    /// </summary>
    /// <param name="text">The text to append.</param>
    protected void AppendPendingText(string text)
    {
        lock (pendingTextLock)
        {
            pendingText += text;
        }
    }

    /// <summary>
    /// Atomically prepends <paramref name="text"/> before
    /// <see cref="PendingText"/>.
    /// </summary>
    /// <param name="text">The text to prepend.</param>
    protected void PrependPendingText(string text)
    {
        lock (pendingTextLock)
        {
            pendingText = text + pendingText;
        }
    }

    /// <inheritdoc/>
    public bool IsConnected => byteStream.Connected;

    /// <summary>
    /// Gets the byte stream.
    /// </summary>
    protected IByteStream ByteStream => byteStream;

    /// <summary>
    /// Gets the stream used for application data and Telnet control frames.
    /// The base implementation returns <see cref="ByteStream"/>. Clients and
    /// servers route writes through the negotiated MCCP3, MCCP2 or MCCP4 encoder.
    /// </summary>
    protected virtual IByteStream WriteStream => ByteStream;

    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Determines whether the specified terminator has been located.
    /// </summary>
    /// <param name="terminator">The terminator to search for.</param>
    /// <param name="s">The content to search for the <paramref name="terminator"/>.</param>
    /// <returns>True if the terminator is located, otherwise false.</returns>
    protected static bool IsTerminatorLocated(string? terminator, string? s)
    {
        // Ordinal: terminators are protocol tokens, and a culture-aware
        // comparison treats NUL as ignorable (same class of bug as the old
        // ByteStringConverter "\0xFF" issue).
        return (terminator, s) switch
        {
            (null or "", _) => false,
            (_, null or "") => false,
            (var located, var content) => content.Contains(located, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Determines whether any of the specified terminators has been located.
    /// An empty collection never matches (consistent with <see cref="IsTerminatorLocated"/> on empty input).
    /// </summary>
    /// <param name="terminators">The terminators to search for.</param>
    /// <param name="s">The content to search.</param>
    /// <returns>True if any terminator is located, otherwise false.</returns>
    protected static bool IsAnyTerminatorLocated(IEnumerable<string>? terminators, string? s)
    {
        if (terminators is null || s is null or "")
        {
            return false;
        }

        foreach (var terminator in terminators)
        {
            if (IsTerminatorLocated(terminator, s))
            {
                return true;
            }
        }

        return false;
    }
    /// <summary>
    /// Determines whether the specified Regex has matched. A null Regex never matches.
    /// </summary>
    /// <param name="regex">The Regex to search for.</param>
    /// <param name="s">The content to search for the <paramref name="regex"/>.</param>
    /// <returns>True if the Regex is matched, otherwise false.</returns>
    protected static bool IsRegexLocated(Regex? regex, string? s)
    {
        if (s is null or "" || regex is null)
        {
            return false;
        }

        return regex.IsMatch(s);
    }

    /// <summary>
    /// Determines whether any of the specified Regexes has matched.
    /// An empty collection never matches.
    /// </summary>
    /// <param name="regexes">The Regexes to match.</param>
    /// <param name="s">The content to search.</param>
    /// <returns>True if any Regex matches, otherwise false.</returns>
    protected static bool IsAnyRegexLocated(IEnumerable<Regex>? regexes, string? s)
    {
        if (regexes is null || s is null or "")
        {
            return false;
        }

        foreach (var regex in regexes)
        {
            if (IsRegexLocated(regex, s))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits <paramref name="s"/> at the end of the first
    /// <paramref name="terminator"/> occurrence. Unterminated text passes
    /// through untouched with an empty remainder.
    /// </summary>
    /// <param name="s">The text to cut.</param>
    /// <param name="terminator">The terminator to cut after.</param>
    /// <param name="remainder">Text past the terminator, or empty when absent.</param>
    /// <returns>Text through the end of the first terminator, or <paramref name="s"/> when absent.</returns>
    protected static string CutAtFirstTerminator(string s, string terminator, out string remainder)
    {
        int at = s.IndexOf(terminator, StringComparison.Ordinal);
        if (at < 0)
        {
            remainder = string.Empty;
            return s;
        }

        int end = at + terminator.Length;
        remainder = s[end..];
        return s[..end];
    }

    private protected static CancellationTokenSource CreateReadDeadline(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Timer intervals cannot cover the entire TimeSpan range.
        if (timeout > TimeSpan.Zero && timeout.TotalMilliseconds <= uint.MaxValue - 1)
        {
            deadline.CancelAfter(timeout);
        }

        return deadline;
    }

    private protected async Task<string> ReadThroughTerminatorAsync(
        string[]? literals, Regex[]? regexes, TimeSpan timeout, int millisecondSpin, int limit, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var spin = TimeSpan.FromMilliseconds(millisecondSpin);
        ArrayBufferWriter<char> text = new();
        using var deadline = CreateReadDeadline(timeout, cancellationToken);
        while (!deadline.IsCancellationRequested)
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            int previous = text.WrittenCount;
            var chunk = await ReadAsync(remaining < spin ? remaining : spin, deadline.Token).ConfigureAwait(false);
            if (chunk.Length == 0)
            {
                if (!IsConnected)
                {
                    // Preserve the timeout contract without polling a drained stream.
                    while (!deadline.IsCancellationRequested && (remaining = timeout - Stopwatch.GetElapsedTime(started)) > TimeSpan.Zero)
                    {
                        var delay = remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining;
                        await Task.Delay(delay, deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }

                    break;
                }

                continue;
            }

            text.Write(chunk.AsSpan());
            if (deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= timeout)
            {
                break;
            }

            var buffer = text.WrittenSpan;
            var match = literals is not null
                ? FindLiteral(buffer, literals, previous)
                : FindRegex(buffer, regexes ?? []);
            if (match.End >= 0)
            {
                PrependPendingText(buffer[match.End..].ToString());
                if (limit > 0 && match.Start > limit)
                {
                    throw new InvalidOperationException(TerminatedReadLimitMessage(limit));
                }

                return buffer[..match.End].ToString().Replace("\r\0", "\r", StringComparison.Ordinal);
            }

            if (limit > 0 && buffer.Length > limit && !CanCompleteDelimiter(buffer, literals, limit))
            {
                throw new InvalidOperationException(TerminatedReadLimitMessage(limit));
            }
        }

        PrependPendingText(text.WrittenSpan.ToString());
        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException("Terminated read timed out before locating the terminator.");
    }

    private static bool CanCompleteDelimiter(ReadOnlySpan<char> text, string[]? literals, int limit)
    {
        foreach (var literal in literals ?? [])
        {
            // A prefix may start before the limit and finish in the next read.
            int first = Math.Max(0, text.Length - literal.Length + 1);
            for (int start = first; start <= limit; start++)
            {
                if (literal.AsSpan().StartsWith(text[start..], StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (int Start, int End) FindLiteral(ReadOnlySpan<char> text, IEnumerable<string> literals, int previous)
    {
        (int Start, int End) best = (-1, -1);
        foreach (var literal in literals)
        {
            // Only the overlap with the preceding chunk can contain a new match.
            int offset = Math.Max(0, previous - literal.Length + 1);
            int index = text[offset..].IndexOf(literal, StringComparison.Ordinal);
            if (index >= 0)
            {
                int start = offset + index;
                int end = start + literal.Length;
                if (best.End < 0 || end < best.End || (end == best.End && start < best.Start))
                {
                    best = (start, end);
                }
            }
        }

        return best;
    }

    private static (int Start, int End) FindRegex(ReadOnlySpan<char> text, IEnumerable<Regex> regexes)
    {
        (int Start, int End) best = (-1, -1);
        foreach (var regex in regexes)
        {
            ArgumentNullException.ThrowIfNull(regex, nameof(regexes));
            var matches = regex.EnumerateMatches(text);
            if (matches.MoveNext())
            {
                var match = matches.Current;
                int end = match.Index + match.Length;
                if (best.End < 0 || end < best.End || (end == best.End && match.Index < best.Start))
                {
                    best = (match.Index, end);
                }
            }
        }

        return best;
    }

    /// <summary>
    /// Builds the terminated-read limit message shared by the client and
    /// server read paths.
    /// </summary>
    /// <param name="limit">The character limit that was exceeded.</param>
    /// <returns>The limit message.</returns>
    protected static string TerminatedReadLimitMessage(int limit) =>
      $"Terminated read exceeded the {limit}-character limit before the terminator.";

    /// <summary>
    /// Gets the shared LINEMODE SLC table backing both roles. Hoisted from
    /// the former client/server twins so the table owner lives once.
    /// </summary>
    private protected LinemodeState SharedLinemodeState { get; } = new();

    /// <summary>
    /// Gets whether outbound negotiation frames are suppressed entirely
    /// (server <c>DisableAllNegotiation</c>). The client never suppresses.
    /// </summary>
    protected virtual bool SuppressNegotiationSend => false;

    /// <summary>
    /// Resolves an enable request to its outbound verb, honouring the
    /// timing-mark re-ping rule. Shared by client/server
    /// <c>RequestEnableAsync</c>.
    /// </summary>
    /// <param name="negotiation">The session negotiation state.</param>
    /// <param name="telnetOption">The option to enable.</param>
    /// <returns>The verb to send, or null when suppressed by state.</returns>
    protected static Commands? ResolveEnableRequest(NegotiationState negotiation, Options telnetOption)
    {
        ArgumentNullException.ThrowIfNull(negotiation);
        // MCCP4 begins with the sender's WILL. A standalone DO would
        // bypass the receiver's encoding advertisement and TLS policy.
        if (telnetOption == Options.Mccp4 || (telnetOption is Options.Mccp1 or Options.Mccp2 or Options.Mccp3 &&
            Mccp4Protocol.Pending(negotiation, Mccp4Protocol.Option)))
        {
            return null;
        }

        return telnetOption == Options.TimingMark
          ? negotiation.RequestTimingMark()
          : negotiation.RequestEnable((int)telnetOption);
    }

    /// <summary>
    /// Resolves a disable request to its outbound verb. Shared by
    /// client/server <c>RequestDisableAsync</c>.
    /// </summary>
    /// <param name="negotiation">The session negotiation state.</param>
    /// <param name="telnetOption">The option to disable.</param>
    /// <returns>The verb to send, or null when suppressed by state.</returns>
    protected static Commands? ResolveDisableRequest(NegotiationState negotiation, Options telnetOption)
    {
        ArgumentNullException.ThrowIfNull(negotiation);
        return negotiation.RequestDisable((int)telnetOption);
    }

    /// <summary>
    /// Sends one frame under <see cref="SendRateLimit"/> with linked
    /// cancellation (caller token plus internal dispose). The one
    /// throttle choke point for stream-frame writes; wire bytes are
    /// unchanged. Callers needing more than a single frame under the
    /// gate (the MCCP2 start-marker publish) or a non-frame primitive
    /// (TCP-urgent Synch) stay on the manual pattern and say why.
    /// </summary>
    /// <param name="frame">The exact bytes to write.</param>
    /// <param name="cancellationToken">The caller token.</param>
    /// <param name="noteWritten">Optional accounting hook (server session counters).</param>
    /// <returns>True when the frame was written.</returns>
    protected Task<bool> SendFrameLockedAsync(byte[] frame, CancellationToken cancellationToken, Action<int>? noteWritten = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return SendFrameLockedAsync(frame, null, cancellationToken, noteWritten);
    }

    private protected Task<bool> SendFrameLockedAsync(
        Func<byte[]?> buildFrame, CancellationToken cancellationToken, Action<int>? noteWritten = null) =>
        SendFrameLockedAsync(null, buildFrame, cancellationToken, noteWritten);

    private async Task<bool> SendFrameLockedAsync(
        byte[]? frame, Func<byte[]?>? buildFrame, CancellationToken cancellationToken, Action<int>? noteWritten)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, InternalCancellation.Token);
        if (!WriteStream.Connected || linked.IsCancellationRequested)
        {
            return false;
        }

        await SendRateLimit.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var stream = WriteStream;
            if (!stream.Connected || linked.IsCancellationRequested)
            {
                return false;
            }

            frame ??= buildFrame?.Invoke();
            if (frame is null)
            {
                return false;
            }

            await stream.WriteAsync(frame, 0, frame.Length, linked.Token).ConfigureAwait(false);
            noteWritten?.Invoke(frame.Length);
            return true;
        }
        finally
        {
            SendRateLimit.Release();
        }
    }

    private protected async Task SendSynchLockedAsync(CancellationToken cancellationToken, Action<int>? noteWritten = null)
    {
        if (ByteStream is not TcpByteStream stream)
        {
            throw new NotSupportedException("Synch (TCP urgent data) requires a real TCP connection (TcpByteStream); the current byte stream does not support out-of-band sends.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, InternalCancellation.Token);
        if (!stream.Connected || linked.IsCancellationRequested)
        {
            return;
        }

        await SendRateLimit.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            // The socket consumes urgent data separately. Terminate the discard
            // interval in the ordinary Telnet stream before the next text write.
            await stream.SendUrgentAsync((byte)Commands.DataMark, linked.Token).ConfigureAwait(false);
            byte[] marker = [(byte)Commands.InterpretAsCommand, (byte)Commands.DataMark];
            await WriteStream.WriteAsync(marker, 0, marker.Length, linked.Token).ConfigureAwait(false);
            noteWritten?.Invoke(marker.Length);
        }
        finally
        {
            SendRateLimit.Release();
        }
    }

    private protected Task<bool> SendNegotiationRequestAsync(
        Func<Commands?> resolveVerb, Options option, CancellationToken cancellationToken, Action<int>? noteWritten = null) =>
        SendFrameLockedAsync(
            () => resolveVerb() is { } verb ? [(byte)Commands.InterpretAsCommand, (byte)verb, (byte)option] : null,
            cancellationToken,
            noteWritten);

    /// <summary>
    /// Validates a multi-terminator set the way terminated reads do: the
    /// collection itself must be non-null and every entry non-empty.
    /// </summary>
    /// <param name="terminators">The terminators to validate.</param>
    protected static void ValidateTerminators(IEnumerable<string> terminators)
    {
        ArgumentNullException.ThrowIfNull(terminators);
        foreach (var terminator in terminators)
        {
            ArgumentException.ThrowIfNullOrEmpty(terminator);
        }
    }

    /// <summary>
    /// Finds the end offset of the earliest terminator in <paramref name="s"/>,
    /// or -1 when none is present. Shared by the client/server multi-string
    /// terminated-read overloads.
    /// </summary>
    /// <param name="s">The content to search.</param>
    /// <param name="terminators">The terminators to search for.</param>
    /// <returns>End offset of the earliest match, or -1.</returns>
    protected static int FindFirstTerminatorEnd(string s, IEnumerable<string> terminators)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(terminators);
        return FindLiteral(s, terminators, 0).End;
    }

    /// <summary>
    /// Finds the end offset of the earliest regex match in
    /// <paramref name="s"/>, or -1 when none matches. Shared by the
    /// client/server multi-regex terminated-read overloads.
    /// </summary>
    /// <param name="s">The content to search.</param>
    /// <param name="regexes">The patterns to try.</param>
    /// <returns>End offset of the earliest match, or -1.</returns>
    protected static int FindFirstRegexEnd(string s, IEnumerable<Regex> regexes)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(regexes);
        return FindRegex(s, regexes).End;
    }
}
