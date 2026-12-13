namespace telnet_cs.IO;

using System.Runtime.InteropServices;
using telnet_cs.Protocol;

public partial class ByteStreamHandler
{
    internal bool OfferMccp4OnWill { get; set; }

    private async Task HandleMccp4Async(List<byte> payload)
    {
        if (byteStream is not Mccp4Stream stream || SilenceNegotiation || IsTlsActive)
        {
            return;
        }

        var token = internalCancellation.Token;
        var body = CollectionsMarshal.AsSpan(payload)[1..];
        switch (payload[0])
        {
            case Mccp4Protocol.Accept:
                if (!Negotiation.IsEnabledByUs(Mccp4Protocol.Option) || stream.Sending)
                {
                    return;
                }

                if (Mccp4Protocol.Select(body, stream.Zstd) is { } encoding)
                {
                    await stream.BeginAsync(encoding, token).ConfigureAwait(false);
                }
                else
                {
                    await stream.StopAsync(false, token, noMatch: true).ConfigureAwait(false);
                }

                break;
            case Mccp4Protocol.Begin:
                // Our ACCEPT lists bare names, so BEGIN cannot add parameters.
                bool zstd = stream.AdvertisedZstd is true && body.SequenceEqual("zstd"u8);
                if (stream.AdvertisedZstd is null || stream.Decoder is not null
                    || Negotiation[Mccp4Protocol.Option].Him is not (NegotiationState.SideState.Yes or NegotiationState.SideState.WantNo)
                    || Mccp4Protocol.LegacyPending(Negotiation) || (!zstd && !body.SequenceEqual("deflate"u8)))
                {
                    stream.AbortInput();
                    throw new InvalidDataException("Unexpected MCCP4 BEGIN or unadvertised encoding.");
                }

                stream.AdvertisedZstd = null;
                stream.Decoder = new(zstd);
                break;
            case Mccp4Protocol.Negative:
                break;
            default:
                if (Mccp4Protocol.Pending(Negotiation, Mccp4Protocol.Option) && !ShouldSuppressStormSbReply(Mccp4Protocol.Option))
                {
                    await SendNegotiation(Mccp4Protocol.Option, [Mccp4Protocol.Negative, payload[0]]).ConfigureAwait(false);
                }

                break;
        }
    }

    private void CheckMccp4EndOfInput()
    {
        if (byteStream is Mccp4Stream stream && (stream.Decoder is not null || stream.ExpectedWontByte != 0))
        {
            stream.AbortInput();
            throw new InvalidDataException("MCCP4 input ended before the codec footer and WONT.");
        }
    }

    private int ReadMccp4Byte(Mccp4Stream stream)
    {
        try
        {
            while (stream.Decoder is { } decoder)
            {
                int ready = decoder.Take();
                if (ready >= 0)
                {
                    return ready;
                }

                if (decoder.Ended)
                {
                    decoder.Dispose();
                    stream.Decoder = null;
                    stream.ExpectedWontByte = 1;
                    break;
                }

                int next = ReadMccp4WireByte(stream);
                if (next < 0)
                {
                    return -1;
                }

                decoder.Decode((byte)next,
                    IsServerRole ? MaxDecompressedBytes : 256 * 1024,
                    IsServerRole ? MaxDecompressionRatio : 100,
                    IsServerRole ? MaxCompressedBytes : 8 * 1024 * 1024);
            }

            ReadOnlySpan<byte> wont = [255, (byte)Commands.Wont, Mccp4Protocol.Option];
            int raw = ReadMccp4WireByte(stream);
            if (raw >= 0)
            {
                if (raw != wont[stream.ExpectedWontByte - 1])
                {
                    throw new InvalidDataException("Expected plain WONT MCCP4 after compression ended.");
                }

                stream.ExpectedWontByte = stream.ExpectedWontByte == wont.Length ? 0 : stream.ExpectedWontByte + 1;
            }

            return raw;
        }
        catch (InvalidDataException)
        {
            stream.AbortInput();
            throw;
        }
    }

    private int ReadMccp4WireByte(Mccp4Stream stream)
    {
        if (stream.Available == 0)
        {
            return -1;
        }

        try
        {
            int value = TakeWireByte();
            NoteInboundByte(value);
            return value;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }
}
