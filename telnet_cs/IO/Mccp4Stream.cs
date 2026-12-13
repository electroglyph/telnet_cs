namespace telnet_cs.IO;

using System.IO.Compression;
using System.Text;
using telnet_cs.Protocol;
using telnet_cs.Transport;
using ZstdSharp;
using ZstdSharp.Unsafe;

/// <summary>One session's independent MCCP4 directions. Reads are decoded by the Telnet pump.</summary>
internal sealed class Mccp4Stream(IByteStream inner, NegotiationState negotiation, Action<int>? noteWritten = null) : IByteStream
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock lifetime = new();
    private readonly MemoryStream buffer = new();
    private Stream? encoder;
    private bool disposed;
    private bool failed;

    internal Mccp4Decoder? Decoder { get; set; }
    internal bool CanOffer { get; set; }
    internal bool Accept { get; set; }
    internal bool Zstd { get; set; }
    internal bool Offered { get; private set; }
    internal bool FailedOffer { get; private set; }
    // Null until ACCEPT is sent. Keep the exact list offered for this
    // handshake even if settings change before the peer sends BEGIN.
    internal bool? AdvertisedZstd { get; set; }

    internal void AbortInput()
    {
        Decoder?.Dispose();
        Decoder = null;
        ExpectedWontByte = 0;
        AdvertisedZstd = null;
        Close();
    }

    internal void ReceiveWont()
    {
        if (Decoder is not null)
        {
            AbortInput();
            throw new InvalidDataException("MCCP4 WONT arrived before the compressed stream ended.");
        }

        // A WONT instead of BEGIN means the sender found no common
        // encoding. A WONT after the footer is an orderly shutdown.
        if (AdvertisedZstd.HasValue)
        {
            FailedOffer = true;
            AdvertisedZstd = null;
        }
    }

    internal bool Sending => encoder is not null;
    internal int ExpectedWontByte { get; set; }
    internal IByteStream Inner => inner;

    public int Available => inner.Available;
    public bool Connected => inner.Connected;
    public int ReceiveTimeout { get => inner.ReceiveTimeout; set => inner.ReceiveTimeout = value; }
    public void Close() => inner.Close();
    public int ReadByte() => inner.ReadByte();

    public Task WriteByteAsync(byte value, CancellationToken cancellationToken) =>
        WriteAsync([value], 0, 1, cancellationToken);

    public Task WriteAsync(string value, CancellationToken cancellationToken)
    {
        byte[] bytes = ByteStringConverter.ConvertStringToByteArray(value, null);
        return WriteAsync(bytes, 0, bytes.Length, cancellationToken);
    }

    public Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken cancellationToken) =>
        SendAsync(() =>
        {
            if (encoder is null)
            {
                return new(bytes, offset, count);
            }

            encoder.Write(bytes, offset, count);
            encoder.Flush();
            return BufferedBytes;
        }, cancellationToken);

    internal Task OfferAsync(CancellationToken token) => SendAsync(() =>
    {
        if (Mccp4Protocol.LegacyPending(negotiation) || negotiation.OfferEnable(Mccp4Protocol.Option) is null)
        {
            return default;
        }

        Offered = true;
        FailedOffer = false;
        return new([255, (byte)Commands.Will, Mccp4Protocol.Option]);
    }, token, controlBytes: 3);

    internal Task BeginAsync((string Name, int WindowLog) encoding, CancellationToken token) => SendAsync(() =>
    {
        if (Sending || !negotiation.IsEnabledByUs(Mccp4Protocol.Option))
        {
            return default;
        }

        if (encoding.Name == "zstd")
        {
            CompressionStream stream = new(buffer, leaveOpen: true);
            encoder = stream;
            stream.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, encoding.WindowLog);
        }
        else
        {
            encoder = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true);
        }

        return new(EnvironmentProtocol.FrameSubnegotiation(Mccp4Protocol.Option,
            [Mccp4Protocol.Begin, .. Encoding.ASCII.GetBytes(encoding.Name)]));
    }, token, controlBytes: encoding.Name.Length + 6);

    internal Task StopAsync(bool refused, CancellationToken token, bool noMatch = false) => SendAsync(() =>
    {
        // MCCP4 shutdown completes with a plain WONT. No subsequent DONT is required.
        bool active = Sending;
        var state = negotiation[Mccp4Protocol.Option].Us;
        if (!active && state == NegotiationState.SideState.No)
        {
            return default;
        }

        negotiation.ReceivedDont(Mccp4Protocol.Option);
        FailedOffer = (refused || noMatch) && !active;
        // A refusal of WILL needs no reply. Once DO has been received,
        // DONT needs WONT even if ACCEPT has not arrived yet.
        if (refused && state == NegotiationState.SideState.WantYes)
        {
            return default;
        }

        encoder?.Dispose();
        encoder = null;
        buffer.Write([255, (byte)Commands.Wont, Mccp4Protocol.Option]);
        return BufferedBytes;
    }, token, controlBytes: 3);

    private ArraySegment<byte> BufferedBytes => new(buffer.GetBuffer(), 0, (int)buffer.Length);

    // The same gate covers the last plain marker, all compressed writes,
    // and the footer plus WONT. No writer can observe a partial switch.
    private async Task SendAsync(Func<ArraySegment<byte>> prepare, CancellationToken token, int controlBytes = 0)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ArraySegment<byte> wire;
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (failed)
                {
                    throw new InvalidOperationException("Cannot resume MCCP4 after a failed write.");
                }

                // Reuse the buffer only after the previous write has finished.
                // A concurrent Dispose can append a footer but cannot overwrite it.
                buffer.SetLength(0);
                wire = prepare();
            }

            if (wire is { Array: { } data, Count: > 0 })
            {
                await inner.WriteAsync(data, wire.Offset, wire.Count, token).ConfigureAwait(false);
                if (controlBytes != 0)
                {
                    noteWritten?.Invoke(controlBytes);
                }
            }
        }
        catch
        {
            // The codec may have advanced past bytes that never reached the peer.
            failed = true;
            Close();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            encoder?.Dispose();
            buffer.Dispose();
            Decoder?.Dispose();
        }
    }
}
