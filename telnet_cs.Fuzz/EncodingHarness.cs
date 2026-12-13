namespace telnet_cs.Fuzz;

using System.Text;

using telnet_cs.Encodings;

/// <summary>
/// Unit-level target: feeds fuzz bytes through every retro-codec incremental
/// decoder at the input's own split points (plus a final flush), stressing
/// split multibyte sequences and lead-byte-at-end states, plus the encode
/// direction and the provider lookups. Fresh codec instances per iteration,
/// so no state leaks across runs. Oracle: decoding with default fallbacks
/// must never throw; encoding unrepresentable characters is the documented
/// loud <see cref="EncoderFallbackException"/> and is consumed here.
/// </summary>
internal static class EncodingHarness
{
    private static readonly int[] Codepages = [80001, 80002, 80003, 80004];

    public static Task<(long Outbound, long Hash)> RunAsync(FuzzInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var hash = FuzzSignature.ForLongs(input.Bytes.Length);
        foreach (var codepage in Codepages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash = FuzzSignature.Mix(hash, DecodeSplit(codepage, input));
            EncodeAll(codepage, input, cancellationToken);
            hash = FuzzSignature.Mix(hash, EncodeSplit(codepage, input));
        }

        LookupAll(input, cancellationToken);
        return Task.FromResult((0L, hash));
    }

    private static void EncodeAll(int codepage, FuzzInput input, CancellationToken cancellationToken)
    {
        var encoding = TelnetEncodingProvider.Instance.GetEncoding(codepage);
        ArgumentNullException.ThrowIfNull(encoding);
        var text = FuzzText.Latin1(input.Bytes, 256);
        byte[] bytes;
        try
        {
            // The retro codecs fail loudly on unrepresentable characters
            // instead of emitting "?": that strict contract (also relied on
            // by the byte/string converter) is not a finding.
            bytes = encoding.GetBytes(text);
            _ = encoding.GetByteCount(text);
            var encoder = encoding.GetEncoder();
            _ = encoder.GetByteCount(text.ToCharArray(), 0, text.Length, flush: true);
        }
        catch (EncoderFallbackException)
        {
            bytes = [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        _ = encoding.GetCharCount(input.Bytes);
        _ = encoding.GetMaxByteCount(Math.Min(text.Length, 64));
        _ = encoding.GetMaxCharCount(Math.Min(input.Bytes.Length, 64));
        _ = encoding.GetString(input.Bytes);
        var decoder = encoding.GetDecoder();
        var chars = new char[Math.Max(16, encoding.GetMaxCharCount(Math.Max(1, bytes.Length)))];
        _ = decoder.GetChars(bytes, 0, bytes.Length, chars, 0, flush: true);
    }

    private static long EncodeSplit(int codepage, FuzzInput input)
    {
        var fallback = new EncoderReplacementFallback(input.Bytes.FirstOrDefault() % 2 == 0 ? "?" : string.Empty);
        var encoding = TelnetEncodingProvider.Instance.GetEncoding(codepage, fallback, DecoderFallback.ReplacementFallback);
        ArgumentNullException.ThrowIfNull(encoding);
        // Include split CRLF, non-BMP characters and unpaired surrogates even on short inputs.
        string text = $"{FuzzText.Latin1(input.Bytes, 128)}\r\n\U0001F600\uD800X\uDC00";
        var chars = text.ToCharArray();
        int split = (int)((ulong)FuzzSignature.ForBytes(input.Bytes) % (uint)chars.Length);
        var expected = encoding.GetBytes(text);
        var buffer = new byte[encoding.GetMaxByteCount(chars.Length) + 8];
        var encoder = encoding.GetEncoder();
        int count = encoder.GetByteCount(chars, 0, split, false);
        int first = encoder.GetBytes(chars, 0, split, buffer, 0, false);
        int last = encoder.GetBytes(chars, split, chars.Length - split, buffer, first, true);
        encoder.Reset();
        if (first != count || !expected.AsSpan().SequenceEqual(buffer.AsSpan(0, first + last)))
        {
            throw new InvalidDataException($"Split encode diverged on codepage {codepage} at {split}.");
        }

        return FuzzSignature.ForBytes(expected);
    }

    private static void LookupAll(FuzzInput input, CancellationToken cancellationToken)
    {
        var name = FuzzText.Latin1(input.Bytes, 24);
        if (name.Length == 0)
        {
            name = "atascii";
        }

        _ = TelnetEncodingProvider.Instance.GetEncoding(name);
        _ = TelnetEncodingProvider.Instance.GetEncoding(
            name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        if (input.Bytes.Length > 0)
        {
            _ = TelnetEncodingProvider.Instance.GetEncoding(input.Bytes[0]);
            _ = TelnetEncodingProvider.Instance.GetEncoding(
                80001 + (input.Bytes[0] % 6),
                EncoderFallback.ReplacementFallback,
                DecoderFallback.ReplacementFallback);
        }

        string[] aliases = ["atascii", "atari8bit", "atari-8bit", "petscii", "cbm", "commodore",
            "c64", "c128", "atarist", "atari", "big5bbs", "big5-bbs", "big5-pcman", "big5-pcmanx", "big5-ptt"];
        string alias = aliases[input.Bytes.FirstOrDefault() % aliases.Length];
        var codec = TelnetEncodingProvider.Instance.GetEncoding(alias, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        if (codec is null || TelnetEncodings.RequiresBinaryMode(alias) != (codec.WebName != "big5bbs"))
        {
            throw new InvalidDataException($"Unexpected encoding policy for {alias}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var count = 0;
        foreach (var info in TelnetEncodingProvider.Instance.GetEncodings())
        {
            _ = info.Name;
            if (++count > 8)
            {
                break;
            }
        }
    }

    private static long DecodeSplit(int codepage, FuzzInput input)
    {
        var encoding = TelnetEncodingProvider.Instance.GetEncoding(codepage);
        ArgumentNullException.ThrowIfNull(encoding);
        var decoder = encoding.GetDecoder();
        StringBuilder incremental = new();
        foreach (var (start, length) in Feed.Chunks(input))
        {
            if (length == 0)
            {
                continue;
            }

            var chars = new char[Math.Max(16, encoding.GetMaxCharCount(length))];
            var produced = decoder.GetChars(input.Bytes, start, length, chars, 0, flush: false);
            incremental.Append(chars, 0, produced);
        }

        var tail = new char[16];
        var flushed = decoder.GetChars([], 0, 0, tail, 0, flush: true);
        incremental.Append(tail, 0, flushed);
        decoder.Reset();

        // Differential oracle: split incremental decode must agree with the
        // one-shot decode of the same bytes. A divergence means decoder
        // state leaks across chunk boundaries.
        var oneShot = encoding.GetString(input.Bytes);
        if (!string.Equals(incremental.ToString(), oneShot, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Split decode diverged on codepage {codepage}: {input.Bytes.Length} bytes decoded to {incremental.Length} chars incrementally but {oneShot.Length} chars one-shot.");
        }

        return FuzzSignature.Mix(FuzzSignature.ForText(oneShot), oneShot.Length);
    }
}
