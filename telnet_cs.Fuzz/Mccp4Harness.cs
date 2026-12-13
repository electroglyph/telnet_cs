namespace telnet_cs.Fuzz;

using System.Text;
using telnet_cs.IO;
using telnet_cs.Protocol;

/// <summary>Negotiate both codecs, check the switch back to plain Telnet and probe damaged streams separately.</summary>
internal static class Mccp4Harness
{
    public static async Task<(long Outbound, long Hash)> RunAsync(FuzzInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        int flags = input.Bytes.FirstOrDefault();
        bool zstd = (flags & 1) != 0;
        bool server = (flags & 2) != 0;
        var codec = zstd ? "zstd" : "deflate";
        string offer = zstd ? $"other;q=\"a,b\",zstd;wlog={10 + flags % 14},deflate" : "unknown,deflate";
        _ = Mccp4Protocol.Select(input.Bytes, zstd);
        _ = Mccp4Protocol.Select(Encoding.ASCII.GetBytes($"zstd;{FuzzText.Latin1(input.Bytes, 4096)},deflate"), zstd);

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using MemoryStream capture = new();
        using FuzzStream sink = new() { Capture = capture };
        NegotiationState state = new();
        using Mccp4Stream sender = new(sink, state) { CanOffer = true, Zstd = zstd };
        using ByteStreamHandler writer = new(sender, guard, 1) { Negotiation = state, IsServerRole = !server };
        await sender.OfferAsync(cancellationToken).ConfigureAwait(false);
        sink.Enqueue([255, 253, 88, 255, 250, 88, 1, .. Encoding.ASCII.GetBytes(offer), 255, 240]);
        await writer.ReadAsync(TimeSpan.Zero).ConfigureAwait(false);
        if (!sender.Sending)
        {
            throw new InvalidDataException("MCCP4 offer did not start a supported encoder.");
        }

        // Keep even highly repetitive inputs below the ratio-check floor.
        var text = Convert.ToBase64String(input.Bytes, 0, Math.Min(input.Bytes.Length, 32768));
        byte[] plain = [.. Encoding.ASCII.GetBytes(text), 255, 241, 255, 255];
        int cut = input.Splits.FirstOrDefault() % plain.Length;
        await sender.WriteAsync(plain, 0, cut, cancellationToken).ConfigureAwait(false);
        await sender.WriteAsync(plain, cut, plain.Length - cut, cancellationToken).ConfigureAwait(false);
        await sender.StopAsync((flags & 4) != 0, cancellationToken).ConfigureAwait(false);
        await sender.WriteByteAsync((byte)'!', cancellationToken).ConfigureAwait(false);
        byte[] wire = capture.ToArray();
        byte[] prefix = [255, 251, 88, 255, 250, 88, 2, .. Encoding.ASCII.GetBytes(codec), 255, 240];
        if (!wire.AsSpan().StartsWith(prefix) || !wire.AsSpan().EndsWith((ReadOnlySpan<byte>)[255, 252, 88, (byte)'!']))
        {
            throw new InvalidDataException("Incorrect MCCP4 control frames.");
        }

        using FuzzStream source = new();
        NegotiationState peer = new();
        using Mccp4Stream receiver = new(source, peer) { Accept = true, Zstd = zstd };
        using ByteStreamHandler reader = new(receiver, guard, 1) { Negotiation = peer, IsServerRole = server };
        int split = (int)((ulong)FuzzSignature.ForBytes(input.Bytes) % (uint)wire.Length);
        source.Enqueue(wire.AsSpan(0, split));
        string first = await reader.ReadAsync(TimeSpan.Zero).ConfigureAwait(false);
        source.Enqueue(wire.AsSpan(split));
        string last = await reader.ReadAsync(TimeSpan.Zero).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (first + last != $"{text}ÿ!" || receiver.Decoder is not null || peer.IsEnabledByPeer(88))
        {
            throw new InvalidDataException("MCCP4 round trip changed text or left compression active.");
        }

        // Restart after WONT. An incomplete stream must fail closed at EOF.
        source.Enqueue(wire.AsSpan(0, prefix.Length + (split % (wire.Length - prefix.Length - 3))));
        source.EofOnDrain = true;
        try
        {
            await reader.ReadAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
        catch (InvalidDataException) when (receiver.Decoder is null && receiver.ExpectedWontByte == 0)
        {
            ProbeDecoder(input.Bytes, zstd, cancellationToken);
            var (count, hash) = source.OutboundSignature();
            return (count + wire.Length, FuzzSignature.Mix(hash, sink.OutboundSignature().Hash));
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidDataException("Truncated MCCP4 stream was accepted.");
    }

    private static void ProbeDecoder(byte[] bytes, bool zstd, CancellationToken token)
    {
        using Mccp4Decoder decoder = new(zstd);
        try
        {
            foreach (var b in bytes)
            {
                token.ThrowIfCancellationRequested();
                decoder.Decode(b, 16384, 32, 4096);
                while (decoder.HasOutput)
                {
                    decoder.Take();
                }

                if (decoder.Ended)
                {
                    break;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Arbitrary bytes need not form a valid compressed frame.
        }
    }
}
