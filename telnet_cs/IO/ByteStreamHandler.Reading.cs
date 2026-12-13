namespace telnet_cs.IO;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Client;
using telnet_cs.Protocol;
using telnet_cs.Transport;

/// <summary>
/// Provides core functionality for interacting with the ByteStream.
/// </summary>
public partial class ByteStreamHandler
{
    private readonly bool isCancellationTokenOwned;
    private readonly CancellationTokenSource internalCancellation;

    /// <summary>
    /// Initialises a new instance of the <see cref="ByteStreamHandler"/> class.
    /// </summary>
    /// <param name="byteStream">The byteStream to handle.</param>
    public ByteStreamHandler(IByteStream byteStream)
      : this(byteStream, new(), Client.DefaultMillisecondReadDelay)
    {
        isCancellationTokenOwned = true;
    }

    /// <summary>
    /// Initialises a new instance of the <see cref="ByteStreamHandler"/> class.
    /// </summary>
    /// <param name="byteStream">The byteStream to handle.</param>
    /// <param name="internalCancellation">A cancellation token.</param>
    public ByteStreamHandler(IByteStream byteStream, CancellationTokenSource internalCancellation)
      : this(byteStream, internalCancellation, Client.DefaultMillisecondReadDelay)
    { }

    /// <summary>
    /// Initialises a new instance of the <see cref="ByteStreamHandler"/> class.
    /// </summary>
    /// <param name="byteStream">The byteStream to handle.</param>
    /// <param name="internalCancellation">A cancellation token.</param>
    /// <param name="millisecondReadDelay">Time to delay between reads from the stream.</param>
    public ByteStreamHandler(IByteStream byteStream, CancellationTokenSource internalCancellation, int millisecondReadDelay)
    {
        ArgumentNullException.ThrowIfNull(byteStream);
        ArgumentNullException.ThrowIfNull(internalCancellation);
        this.byteStream = byteStream;
        this.internalCancellation = internalCancellation;
        MillisecondReadDelay = millisecondReadDelay;
    }

    private bool IsCancellationRequested
    {
        get => internalCancellation.Token.IsCancellationRequested;
    }

    /// <summary>
    /// Reads asynchronously from the stream.
    /// </summary>
    /// <param name="timeout">The rolling timeout to wait for no further response from stream.</param>
    /// <returns>Any text read from the stream.</returns>
    /// <exception cref="OperationCanceledException">The read was already cancelled before it started.</exception>
    public async Task<string> ReadAsync(TimeSpan timeout)
    {
        // A closed peer ends the stream — but only once held bytes drain:
        // the parser may stash a byte (CR LF continuation pushback, MCCP
        // output) past the peer's final close, and the slice loop below
        // already ends itself on !Connected, so entering it here can only
        // emit the stranded bytes, never block (a second pass finds
        // nothing held and returns empty the same way).
        if (!byteStream.Connected && !IsResponsePending)
        {
            CheckMccp4EndOfInput();
            return DecodeText([], TextEncoding, flush: true);
        }

        // A pre-cancelled read throws (reference _wait_for_data parity)
        // instead of returning empty: callers that treat cancel as
        // "no data" (Client/ServerSession.ReadAsync) catch this
        // themselves. A cancel landing mid-read still returns the
        // partial response via the catch below.
        internalCancellation.Token.ThrowIfCancellationRequested();

        List<byte> rawBytes = [];
        var runEncoding = TextEncoding;
        StringBuilder? decoded = null;

        void FinishChangedEncoding()
        {
            if (SameEncoding(runEncoding, TextEncoding))
            {
                return;
            }

            // CHARSET only applies to data following the negotiation.
            decoded ??= new();
            decoded.Append(DecodeText(CollectionsMarshal.AsSpan(rawBytes), runEncoding, flush: true));
            rawBytes.Clear();
            runEncoding = TextEncoding;
        }

        byteStream.ReceiveTimeout = ClampReceiveTimeout(timeout);
        var endInitialTimeout = DateTime.UtcNow.Add(timeout);
        var rollingTimeout = ExtendRollingTimeout(timeout);
        try
        {
            do
            {
                bool got = await RetrieveAndParseResponse(rawBytes).ConfigureAwait(false);
                FinishChangedEncoding();
                if (got)
                {
                    rollingTimeout = ExtendRollingTimeout(timeout);
                }
            }
            while (!IsCancellationRequested &&
              await IsResponseAnticipated(rawBytes.Count > 0, endInitialTimeout, rollingTimeout).ConfigureAwait(false));
            LogIfTimeoutExpired(endInitialTimeout);
        }
        catch (OperationCanceledException)
        {
            // Cancelled mid-read (user token, IP command, or dispose): return the
            // partial response instead of throwing.
        }

        FinishChangedEncoding();
        bool endOfInput = !byteStream.Connected && !IsResponsePending;
        if (endOfInput)
        {
            CheckMccp4EndOfInput();
        }

        var read = DecodeResult(CollectionsMarshal.AsSpan(rawBytes), endOfInput);

        if (decoded is not null)
        {
            read = decoded.Append(read).ToString();
        }

        if (LocalEchoEnabled)
        {
            Console.Write(read);
        }

        return read;
    }

    private string DecodeResult(ReadOnlySpan<byte> bytes, bool flush)
    {
        StringBuilder? switches = null;
        while (!IsServerRole && SyncTermFont.FindSelection(bytes, out int start, out int end) is { } name &&
            SyncTermFont.ResolveEncoding(name) is { } encoding)
        {
            ForceBinaryDecoding = true;
            if (TextEncoding is not null && !AllowSyncTermEncodingSwitch)
            {
                break;
            }

            switches ??= new();
            switches.Append(DecodeText(bytes[..start], TextEncoding, flush: true));
            switches.Append(Encoding.ASCII.GetString(bytes[start..end]));
            TextEncoding = encoding;
            SyncTermFontDetected?.Invoke(name);
            bytes = bytes[end..];
        }

        string tail = DecodeText(bytes, TextEncoding, flush);
        return switches is null ? tail : switches.Append(tail).ToString();
    }

    // Distinct retro codecs can share a code page and fallback settings.
    private static bool SameEncoding(Encoding? left, Encoding? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right) && left.WebName == right?.WebName);

    private string DecodeText(ReadOnlySpan<byte> bytes, Encoding? encoding, bool flush)
    {
        if (encoding is null)
        {
            TextDecoderState = default;
            return Encoding.Latin1.GetString(bytes);
        }

        var decoder = SameEncoding(TextDecoderState.Encoding, encoding) ? TextDecoderState.Decoder : null;
        if (decoder is null && bytes.IsEmpty)
        {
            return string.Empty;
        }

        decoder ??= encoding.GetDecoder();
        TextDecoderState = flush ? default : (encoding, decoder);
        char[] rented = ArrayPool<char>.Shared.Rent(encoding.GetMaxCharCount(bytes.Length));
        try
        {
            int count = decoder.GetChars(bytes, rented, flush);
            return new string(rented, 0, count);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static int ClampReceiveTimeout(TimeSpan timeout)
    {
        // Socket timeouts are int milliseconds; saturate instead of overflowing
        // (a raw (int) cast of a huge TotalMilliseconds yields int.MinValue,
        // which the socket setter rejects).
        var ms = timeout.TotalMilliseconds;
        if (ms >= int.MaxValue)
        {
            return int.MaxValue;
        }

        return (int)ms;
    }

    /// <summary>
    /// Add null check to cancel commands. Fail gracefully.
    /// </summary>
    protected void CancelPendingReads()
    {
#pragma warning disable CA1031 // Do not catch general exception types
        try
        {
            internalCancellation?.Cancel();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
#pragma warning restore CA1031 // Do not catch general exception types
    }

    private void LogIfTimeoutExpired(DateTime timeout)
    {
        if (IsTimeoutExpired(timeout))
        {
            WriteLog($"Timeout exceeded {DateTime.UtcNow:ss:fff}");
        }
    }
}
