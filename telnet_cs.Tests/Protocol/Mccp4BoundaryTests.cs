namespace telnet_cs.Tests;

using System.IO.Compression;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using telnet_cs.Client;
using telnet_cs.IO;
using telnet_cs.Protocol;
using telnet_cs.Transport;
using Xunit;

public class Mccp4BoundaryTests
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(30);
    private static readonly byte[] Start = [255, 251, 88, 255, 250, 88, 2, .. "deflate"u8, 255, 240];
    private static readonly byte[] Accept = [255, 250, 88, 1, .. "deflate"u8, 255, 240];

    private static void Feed(ScriptedStream stream, params ReadOnlySpan<byte> bytes) =>
        stream.Enqueue([.. bytes.ToArray().Select(b => (int)b)]);

    [Theory]
    [InlineData("zstd;windowLog=\"11\"", 11)]
    [InlineData("zstd;wlog=9,zstd", 23)]
    [InlineData("zstd;unknown=1,zstd;", 23)]
    [InlineData("zstd;wlog=wrong,zstd", 23)]
    [InlineData("zstd;wlog,zstd", 23)]
    [InlineData("x-test;k=\"a\\\",b\",zstd", 23)]
    public void Select_QuotedOrUnsupportedParameters_PreservesOrder(string input, int expected)
    {
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes(input), true).Should().Be(("zstd", expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData("zstd;wlog=+12")]
    [InlineData("deflate\r\n")]
    [InlineData("zstd=oops")]
    [InlineData("x-test;k=\"open,deflate")]
    [InlineData("deflate;mode=1")]
    public void Select_InvalidOrUnsupportedVariant_DoesNotRelaxConstraints(string input)
    {
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes(input), true).Should().BeNull();
    }

    [Fact]
    public void Select_EncodingListBoundaries_EnforcesByteAndParameterLimits()
    {
        string entry = new('x', Mccp4Protocol.MaxListBytes - 8);
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes($"{entry},deflate"), true).Should().Be(("deflate", 0));
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes($"x{entry},deflate"), true).Should().BeNull();
        Mccp4Protocol.Select(Encoding.ASCII.GetBytes($"zstd{new string(';', 17)},deflate"), true).Should().Be(("deflate", 0));
    }

    [Fact]
    public async Task CreateAsync_LegacyFirst_PrioritizesMccp4AndSuppressesDuplicates()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None,
            [(Commands.Do, Options.Mccp2), (Commands.Will, Options.Mccp4), (Commands.Will, Options.Mccp3)], false);
        await client.OfferMccp4Async();
        await client.RequestEnableAsync(Options.Mccp4);
        await client.RequestEnableAsync(Options.Mccp2);
        await client.RequestEnableAsync(Options.Mccp3);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 251, 88);
        client.Negotiation.IsEnabledByPeer(86).Should().BeFalse();
    }

    [Theory]
    [InlineData(86)]
    [InlineData(87)]
    public async Task OfferMccp4Async_LegacyAlreadyPending_DoesNotStack(int legacy)
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.OfferMccp4 = true;
        client.Settings.AcceptMccp4 = true;
        await client.RequestEnableAsync((Options)legacy);
        await client.OfferMccp4Async();
        Feed(stream, 255, 251, 88);
        await client.ReadAsync(Slice);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 253, (byte)legacy, 255, 254, 88);
    }

    [Fact]
    public async Task StopMccp4Async_DontBetweenDoAndAccept_AcknowledgesOnceAndIgnoresStaleAccept()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        await client.StopMccp4Async();
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, 255, 254, 88, 255, 254, 88, .. Accept]);
        await client.ReadAsync(Slice);
        await client.StopMccp4Async();
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 251, 88, 255, 252, 88);
    }

    [Fact]
    public async Task ReadAsync_DuplicateAccept_DoesNotRestartCodec()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, .. Accept, .. Accept]);
        await client.ReadAsync(Slice);
        stream.ByteWrites.Should().HaveCount(2);
    }

    [Fact]
    public async Task ReadAsync_OversizedAccept_ClosesWithoutSelectingPrefix()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, 255, 250, 88, 1, .. "deflate,"u8, .. new byte[4096], 255, 240]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
    }

    [Theory]
    [InlineData("78bb062c02152b492d2e0100045d01c1")]
    [InlineData("789cfbff27020005500254")]
    public async Task ReadAsync_DeflateDictionaryOrCompressedWont_ClosesSession(string hex)
    {
        // Python zlib with zdict=b"hello", or a WONT inside compressed data.
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, [.. Start, .. Convert.FromHexString(hex)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
    }

    [Theory]
    [InlineData("789c")]
    [InlineData("789ccb48cdc9c90700062c0215fffc")]
    public async Task ReadAsync_DisconnectBeforeFooterOrWont_ReportsTruncationOnce(string hex)
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, [.. Start, .. Convert.FromHexString(hex)]);
        await client.ReadAsync(Slice);
        stream.Close();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        (await client.ReadAsync(Slice)).Should().BeEmpty();
    }

    [Fact]
    public void Decode_StalledInputOrExcessiveExpansion_EnforcesLimits()
    {
        using Mccp4Decoder stalled = new(true);
        stalled.Decode(0x28, 0, 0, 1);
        Assert.Throws<InvalidDataException>(() => stalled.Decode(0xb5, 0, 0, 1));
        using Mccp4Decoder decoder = new(false);
        using MemoryStream data = new();
        using (ZLibStream writer = new(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            writer.Write(new byte[65536]);
        }

        Assert.Throws<InvalidDataException>(() =>
        {
            foreach (byte b in data.ToArray())
            {
                decoder.Decode(b, 0, 100, 0);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decode_MultipleLargeBlocks_DrainsEveryByte(bool zstd)
    {
        byte[] input = new byte[3 * 128 * 1024];
        new Random(123).NextBytes(input.AsSpan(0, 65536));
        using MemoryStream data = new();
        using (Stream writer = zstd
            ? new ZstdSharp.CompressionStream(data, leaveOpen: true)
            : new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
        {
            writer.Write(input);
        }

        using Mccp4Decoder decoder = new(zstd);
        using MemoryStream result = new();
        foreach (byte b in data.ToArray())
        {
            decoder.Decode(b, 0, 0, 0);
            while (decoder.Take() is >= 0 and var value)
            {
                result.WriteByte((byte)value);
            }
        }

        decoder.Ended.Should().BeTrue();
        result.ToArray().AsSpan().SequenceEqual(input).Should().BeTrue();
    }

    [Fact]
    public async Task WriteAsync_WriteFailure_PreventsRetryOnAdvancedEncoder()
    {
        var inner = A.Fake<IByteStream>();
        NegotiationState state = new();
        using Mccp4Stream view = new(inner, state);
        state.ReceivedDo(88, true);
        await view.BeginAsync(("deflate", 0), CancellationToken.None);
        A.CallTo(() => inner.WriteAsync(A<byte[]>._, 0, A<int>._, A<CancellationToken>._)).Throws<IOException>();
        await Assert.ThrowsAsync<IOException>(() => view.WriteAsync("message", CancellationToken.None));
        A.CallTo(() => inner.Close()).MustHaveHappenedOnceExactly();
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.WriteByteAsync(1, CancellationToken.None));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ReadAsync_DisabledMccp4_IgnoresUnsolicitedSubnegotiation(bool plain, bool silent, bool tls)
    {
        using ScriptedStream inner = new();
        NegotiationState state = new();
        using Mccp4Stream stream = new(inner, state);
        using ByteStreamHandler handler = new(plain ? inner : stream)
        {
            Negotiation = state,
            SilenceNegotiation = silent,
            IsTlsActive = tls,
        };
        Feed(inner, [.. Accept, .. "text"u8]);
        (await handler.ReadAsync(Slice)).Should().Be("text");
        inner.ByteWrites.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TransientFailureInsideFrame_PreservesDecoder(bool timeout)
    {
        var inner = A.Fake<IByteStream>();
        Queue<byte> bytes = new(Convert.FromHexString("789ccb48cdc9c90700062c0215fffc58"));
        A.CallTo(() => inner.Connected).Returns(true);
        A.CallTo(() => inner.Available).ReturnsLazily(() => bytes.Count);
        A.CallTo(() => inner.ReadByte()).ReturnsLazily(() => (int)bytes.Dequeue());
        A.CallTo(() => inner.ReadByte()).Throws(timeout ? new IOException() : new InvalidOperationException()).Once();
        NegotiationState state = new();
        state.ReceivedWill(88, true);
        using Mccp4Stream stream = new(inner, state) { Decoder = new(false) };
        using ByteStreamHandler handler = new(stream) { Negotiation = state };
        (await handler.ReadAsync(Slice)).Should().Be("hello");
        state.IsEnabledByPeer(88).Should().BeFalse();
    }

    [Fact]
    public async Task BeginAsync_StaleOrRepeatedActivation_EmitsOneMarkerAndCountsOnlyTelnetBytes()
    {
        using ScriptedStream inner = new();
        NegotiationState state = new();
        int count = 0;
        using Mccp4Stream stream = new(inner, state, n => count += n);
        await stream.OfferAsync(CancellationToken.None);
        await stream.BeginAsync(("deflate", 0), CancellationToken.None);
        count.Should().Be(3);
        state.ReceivedDo(88, true);
        await stream.BeginAsync(("deflate", 0), CancellationToken.None);
        await stream.BeginAsync(("zstd", 23), CancellationToken.None);
        count.Should().Be(16);
        await stream.StopAsync(false, CancellationToken.None);
        count.Should().Be(19);
        inner.ByteWrites.Should().HaveCount(3);
        stream.Dispose();
    }

    [Fact]
    public async Task ReadAsync_UnknownIacSubcommand_DoublesEchoedIac()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, 255, 251, 88, 255, 250, 88, 255, 255, 255, 240);
        await client.ReadAsync(Slice);
        stream.ByteWrites.Last().Should().Equal(255, 250, 88, 252, 255, 255, 255, 240);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_OversizedUnnegotiatedSubcommand_IgnoresFrame(bool enabled)
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = enabled;
        Feed(stream, [255, 250, 88, 1, .. new byte[4097], 255, 240, 65]);
        (await client.ReadAsync(Slice)).Should().Be("A");
        stream.ByteWrites.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadAsync_LegacyMarkerDuringMccp4Negotiation_DoesNotStartLegacyInflater()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, 255, 251, 88, 255, 250, 86, 255, 240, 65);
        (await client.ReadAsync(Slice)).Should().Be("A");
        client.Negotiation.IsEnabledByPeer(88).Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_Mccp4PipeEofAfterIac_ClosesTransport()
    {
        var (reader, writer) = InMemoryPipe.Create();
        using (reader)
        using (writer)
        using (var client = await Client.CreateAsync(reader, Slice))
        {
            client.Settings.AcceptMccp4 = true;
            await writer.WriteByteAsync(255, CancellationToken.None);
            writer.Close();
            (await client.ReadAsync(Slice)).Should().BeEmpty();
            reader.Connected.Should().BeFalse();
        }
    }

    [Fact]
    public async Task CreateAsync_OnlyLegacyAndUnrelatedOptions_PreservesOriginalOrder()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None,
            [(Commands.Do, Options.Mccp2), (Commands.Will, Options.TerminalType)], false);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 253, 86, 255, 251, 24);
    }

    [Fact]
    public async Task ReadAsync_PeerClosesAfterFinalBlockWithoutWont_DetectsTruncationInSameRead()
    {
        using ScriptedStream inner = new();
        Feed(inner, Convert.FromHexString("28b52ffd2020450000107878010022c002"));
        inner.Connected = false;
        NegotiationState state = new();
        using Mccp4Stream stream = new(inner, state) { Decoder = new(true) };
        using ByteStreamHandler handler = new(stream) { Negotiation = state };
        await Assert.ThrowsAsync<InvalidDataException>(() => handler.ReadAsync(Slice));
        inner.Available.Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_ZstdWindowConstraint_RestrictsActualFrameHeader()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.OfferMccp4 = true;
        await client.OfferMccp4Async();
        Feed(stream, [255, 253, 88, 255, 250, 88, 1, .. "zstd;wlog=10,deflate"u8, 255, 240]);
        await client.ReadAsync(Slice);
        await client.WriteAsync(new string('x', 4096));
        await client.StopMccp4Async();
        byte[] begin = [255, 250, 88, 2, .. "zstd"u8, 255, 240];
        stream.ByteWrites[1].Should().Equal(begin);
        // RFC 8878 §3.1.1.1.2. Window descriptor zero gives a 1 KiB window.
        stream.ByteWrites[2].Should().StartWith([0x28, 0xb5, 0x2f, 0xfd, 0, 0]);
    }

    [Fact]
    public async Task StopAsync_CancelledWhileWaitingForWriter_LeavesEncoderRunning()
    {
        var inner = A.Fake<IByteStream>();
        NegotiationState state = new();
        using Mccp4Stream stream = new(inner, state);
        state.ReceivedDo(88, true);
        await stream.BeginAsync(("deflate", 0), CancellationToken.None);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => inner.WriteAsync(A<byte[]>._, 0, A<int>._, A<CancellationToken>._)).Returns(release.Task);
        Task write = stream.WriteByteAsync(65, CancellationToken.None);
        using CancellationTokenSource pending = new();
        Task stop = stream.StopAsync(false, pending.Token);
        await pending.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(TimeSpan.FromSeconds(2)));
        release.SetResult();
        await write;
        stream.Sending.Should().BeTrue();
        await stream.StopAsync(false, CancellationToken.None);
        stream.Sending.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_CompressedWont_DiscardsRemainingDecodedBlock()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        // Python compression.zstd.compress(b"\xff\xfc\x58" + b"x" * 100).
        Feed(stream, [255, 251, 88, 255, 250, 88, 2, .. "zstd"u8, 255, 240,
            .. Convert.FromHexString("28b52ffd206755000020fffc58780100200544")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
        (await client.ReadAsync(Slice)).Should().BeEmpty();
    }
}
