namespace telnet_cs.IO;

using System.Buffers;
using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.Zip.Compression;
using telnet_cs.Protocol;
using ZstdSharp;
using ZstdSharp.Unsafe;

/// <summary>Incremental decoder. Feed one wire byte at a time so the following WONT stays plain.</summary>
internal sealed class Mccp4Decoder : IDisposable
{
    private readonly Inflater? inflater;
    private readonly Decompressor? zstd;
    private readonly byte[] input = new byte[1];
    private readonly byte[] output = new byte[128 * 1024];
    private int position;
    private int available;
    private long consumed;
    private long produced;
    private long pendingInput;

    internal Mccp4Decoder(bool useZstd)
    {
        if (useZstd)
        {
            zstd = new();
            zstd.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, Mccp4Protocol.MaxWindowLog);
        }
        else
        {
            inflater = new();
        }
    }

    internal bool Ended { get; private set; }
    internal bool HasOutput => position < available;
    internal int Take() => position < available ? output[position++] : -1;

    internal void Decode(byte next, int maxOutput, int maxRatio, int maxInput)
    {
        input[0] = next;
        consumed++;
        pendingInput++;
        position = 0;

        // A single new byte can complete at most one Zstandard block
        // (128 KiB). The whole block fits, including at a frame boundary.
        if (zstd is not null)
        {
            var status = zstd.UnwrapStream(input, output, out _, out available);
            if (status is OperationStatus.InvalidData or OperationStatus.DestinationTooSmall)
            {
                throw new InvalidDataException("Invalid MCCP4 Zstandard frame.");
            }

            Ended = status == OperationStatus.Done;
        }
        else if (inflater is not null)
        {
            try
            {
                inflater.SetInput(input);
                available = MccpDecompressor.Inflate(inflater, output, inflater.TotalIn, inflater.TotalOut);
            }
            catch (SharpZipBaseException ex)
            {
                throw new InvalidDataException("Invalid MCCP4 deflate stream.", ex);
            }

            Ended = inflater.IsFinished;
            if (inflater.IsNeedingDictionary)
            {
                throw new InvalidDataException("MCCP4 deflate requires an unsupported dictionary.");
            }
        }

        produced += available;
        if ((maxOutput > 0 && available > maxOutput) ||
            (maxInput > 0 && pendingInput > maxInput) ||
            (maxRatio > 0 && produced >= 65536 && produced > consumed * maxRatio))
        {
            throw new InvalidDataException("MCCP4 decompression limit exceeded.");
        }

        // Input is consumed incrementally. Bound stalled input without
        // imposing a lifetime transfer limit on a healthy session.
        if (available > 0)
        {
            pendingInput = 0;
        }
    }

    public void Dispose() => zstd?.Dispose();
}
