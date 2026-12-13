namespace telnet_cs.Tests;

using System.Text;
using FluentAssertions;
using telnet_cs.Client;
using telnet_cs.Protocol;
using Xunit;

public class Mccp4Tests
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(50);

    private static void Feed(ScriptedStream stream, params ReadOnlySpan<byte> bytes) =>
        stream.Enqueue([.. bytes.ToArray().Select(b => (int)b)]);

    [Theory]
    [InlineData("deflate", "789ccb48cdc9c90700062c0215")]
    [InlineData("zstd", "28b52ffd200529000068656c6c6f")]
    public async Task ReadAsync_SplitMccp4BeginAndIndependentFrame_ResumesPlainText(string name, string hex)
    {
        // Python 3.14 zlib.compress and compression.zstd.compress of b"hello".
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, [255, 251, 88, 255, 250, 88, 2, .. Encoding.ASCII.GetBytes(name), 255]);
        (await client.ReadAsync(Slice)).Should().BeEmpty();
        byte[] expected = [255, 253, 88, 255, 250, 88, 1, .. "zstd,deflate"u8, 255, 240];
        stream.ByteWrites.SelectMany(b => b).Should().Equal(expected);
        var compressed = Convert.FromHexString(hex);
        Feed(stream, 240, compressed[0]);
        (await client.ReadAsync(Slice)).Should().BeEmpty();
        Feed(stream, [.. compressed.AsSpan(1), 255, 252, 88, .. " world"u8]);
        (await client.ReadAsync(Slice)).Should().Be("hello world");
        client.Negotiation.IsEnabledByPeer(88).Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_UnknownMccp4Subcommand_EchoesCodeWithoutRefusalLoop()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.AcceptMccp4 = true;
        client.Settings.EnableMccp4Zstd = false;
        Feed(stream, 255, 251, 88, 255, 250, 88, 3, 42, 255, 240, 255, 250, 88, 252, 3, 255, 240);
        await client.ReadAsync(Slice);
        byte[] expected = [255, 253, 88, 255, 250, 88, 1, .. "deflate"u8, 255, 240, 255, 250, 88, 252, 3, 255, 240];
        stream.ByteWrites.SelectMany(b => b).Should().Equal(expected);
    }

    [Fact]
    public async Task OfferMccp4Async_NoCommonEncoding_SendsPlainWont()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, 255, 250, 88, 1, .. "x-test,none"u8, 255, 240]);
        await client.ReadAsync(Slice);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 251, 88, 255, 252, 88);
        client.Negotiation.IsEnabledByUs(88).Should().BeFalse();
    }

    [Theory]
    [InlineData("zstd;wlog=10,deflate", "zstd", 10)]
    [InlineData("zstd;wlog=30,deflate", "deflate", 0)]
    [InlineData("zstd;wlog=10;strat=3,zstd", "zstd", 23)]
    [InlineData("x-test;xs=\"a,b\",deflate", "deflate", 0)]
    public void Select_ConstrainedVariants_PicksFirstSupportedEncoding(string list, string expected, int window)
    {
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes(list), true).Should().Be((expected, window));
    }

    [Theory]
    [InlineData("zstd")]
    [InlineData("deflate")]
    public async Task StopMccp4Async_ConcurrentWrites_ProducesSingleCompleteFrame(string name)
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        byte[] encoding = Encoding.ASCII.GetBytes(name);
        Feed(stream, [255, 253, 88, 255, 250, 88, 1, .. encoding, 255, 240]);
        await client.ReadAsync(Slice);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => client.WriteAsync($"{i:D2}"))));
        await client.StopMccp4Async();
        byte[] wire = [.. stream.ByteWrites.SelectMany(b => b)];
        byte[] marker = [255, 251, 88, 255, 250, 88, 2, .. encoding, 255, 240];
        wire.Should().StartWith(marker).And.EndWith([255, 252, 88]);
        using MemoryStream input = new(wire[marker.Length..^3]);
        using Stream decoder = name == "zstd"
            ? new ZstdSharp.DecompressionStream(input)
            : new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
        using StreamReader reader = new(decoder);
        var decoded = await reader.ReadToEndAsync();
        decoded.Chunk(2).Select(c => new string(c)).Should().BeEquivalentTo(Enumerable.Range(0, 16).Select(i => $"{i:D2}"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ReadAsync_DisabledOrTls_RefusesMccp4(bool enabled, bool tls)
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.UseTls = tls;
        client.Settings.OfferMccp4 = enabled;
        client.Settings.AcceptMccp4 = enabled;
        await client.OfferMccp4Async();
        Feed(stream, 255, 251, 88);
        await client.ReadAsync(Slice);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 254, 88);
    }

    [Theory]
    [InlineData("gzip", "00")]
    [InlineData("deflate", "00000000")]
    [InlineData("deflate", "789c0d5afb6dc73945fe")] // Invalid Huffman code lengths.
    [InlineData("deflate", "789c1c5d1870027101ac088c4892c4ad21f91f462b000d5657f00d68dd56c812ec14c9272185f26ad2a3")]
    [InlineData("zstd", "28b52ffd0078000000")]
    [InlineData("deflate", "789ccb48cdc9c90700062c021541")]
    public async Task ReadAsync_InvalidMccp4Stream_ClosesConnection(string name, string hex)
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, [255, 251, 88, 255, 250, 88, 2, .. Encoding.ASCII.GetBytes(name), 255, 240, .. Convert.FromHexString(hex)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_CrossedLegacyOffer_RefusesStacking()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, 255, 251, 86, 255, 251, 87);
        await client.ReadAsync(Slice);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 251, 88, 255, 254, 86, 255, 254, 87);
    }

    [Theory]
    [InlineData("zstd")]
    [InlineData("deflate")]
    public async Task StopMccp4Async_NoApplicationData_FinishesEmptyStream(string encoding)
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        client.Settings.AcceptMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, 255, 250, 88, 1, .. Encoding.ASCII.GetBytes(encoding), 255, 240]);
        await client.ReadAsync(Slice);
        await client.StopMccp4Async();
        Feed(stream, [.. stream.ByteWrites.SelectMany(b => b), .. "after"u8]);
        (await client.ReadAsync(Slice)).Should().Be("after");
        client.Negotiation.IsEnabledByPeer(88).Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_Mccp4Duplex_DifferentCodecsPreserveEscapedIacAndCommands()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        client.Settings.AcceptMccp4 = true;
        await client.OfferMccp4Async();
        client.Settings.TextEncoding = Encoding.Latin1;
        Feed(stream, [255, 251, 88, 255, 253, 88, 255, 250, 88, 1, .. "deflate"u8, 255, 240,
            255, 250, 88, 2, .. "zstd"u8, 255, 240,
            .. Convert.FromHexString("28b52ffd2006310000fffffff14142"), 255, 252, 88]);
        (await client.ReadAsync(Slice)).Should().Be("\u00ffAB");
        byte[] begin = [255, 250, 88, 2, .. "deflate"u8, 255, 240];
        stream.ByteWrites.Should().Contain(b => b.SequenceEqual(begin));
        client.Negotiation.IsEnabledByUs(88).Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_BeginWithoutWill_ClosesConnection()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, [255, 250, 88, 2, .. "deflate"u8, 255, 240]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_Mccp4ExceedsServerOutputCap_ClosesConnection()
    {
        using ScriptedStream stream = new();
        using Server.ServerSession session = new(stream,
            new() { AcceptMccp4 = true, MaxDecompressedBytes = 4 }, CancellationToken.None);
        // Python compression.zstd.compress(b"x" * 32) emits one block that expands all at once.
        Feed(stream, [255, 251, 88, 255, 250, 88, 2, .. "zstd"u8, 255, 240,
            .. Convert.FromHexString("28b52ffd2020450000107878010022c002")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_Mccp4RefusedInReverse_StillAcceptsIncomingCompression()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None);
        client.Settings.OfferMccp4 = true;
        client.Settings.AcceptMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 251, 88, 255, 254, 88, 255, 250, 88, 2, .. "deflate"u8, 255, 240,
            .. Convert.FromHexString("789ccb48cdc9c90700062c0215"), 255]);
        (await client.ReadAsync(Slice)).Should().Be("hello");
        client.Negotiation.IsEnabledByUs(88).Should().BeFalse();
        client.Negotiation.IsEnabledByPeer(88).Should().BeTrue();
        Feed(stream, 252, 88, 65);
        (await client.ReadAsync(Slice)).Should().Be("A");
        client.Negotiation.IsEnabledByPeer(88).Should().BeFalse();
    }
}
