namespace telnet_cs.Transport;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Keep authentication reads within a TLS record. Otherwise SslStream can
/// read ahead into the first application record with the final handshake
/// message, leaving no socket bytes to trigger the session's first read.
/// </summary>
internal sealed class TlsHandshakeStream(System.Net.Sockets.NetworkStream transport) : Stream
{
    private readonly byte[] _header = new byte[5];
    private int _headerBytes;
    private int _payloadRemaining;

    internal bool Authenticated { get; set; }

    private int ReadLimit(int requested) => Authenticated ? requested :
        Math.Min(requested, _payloadRemaining > 0 ? _payloadRemaining : _header.Length - _headerBytes);

    private void Advance(ReadOnlySpan<byte> bytes)
    {
        if (Authenticated)
        {
            return;
        }

        if (_payloadRemaining > 0)
        {
            _payloadRemaining -= bytes.Length;
            return;
        }

        bytes.CopyTo(_header.AsSpan(_headerBytes));
        _headerBytes += bytes.Length;
        if (_headerBytes == _header.Length)
        {
            _payloadRemaining = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(3));
            _headerBytes = 0;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        int count = transport.Read(buffer[..ReadLimit(buffer.Length)]);
        Advance(buffer[..count]);
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count = await transport.ReadAsync(buffer[..ReadLimit(buffer.Length)], cancellationToken).ConfigureAwait(false);
        Advance(buffer.Span[..count]);
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => transport.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => transport.Write(buffer);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        transport.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        transport.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Flush() => transport.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => transport.FlushAsync(cancellationToken);

    public override bool CanRead => transport.CanRead;

    public override bool CanWrite => transport.CanWrite;

    public override bool CanTimeout => transport.CanTimeout;

    public override int ReadTimeout
    {
        get => transport.ReadTimeout;
        set => transport.ReadTimeout = value;
    }

    public override int WriteTimeout
    {
        get => transport.WriteTimeout;
        set => transport.WriteTimeout = value;
    }

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            transport.Dispose();
        }

        base.Dispose(disposing);
    }
}
