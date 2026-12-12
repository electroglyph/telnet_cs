namespace telnet_cs.Tests;

using System.Text;
using FakeItEasy;
using telnet_cs.Protocol;
using telnet_cs.Server;
using telnet_cs.Transport;
using Xunit;

public sealed class ServerGmcpTests
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(80);

    [Fact]
    public async Task SendGmcpAsync_AgreedOffer_FramesAndEscapesBodyOnce()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, CancellationToken.None);
        await session.OfferGmcpAsync();
        await session.OfferGmcpAsync();
        byte[] offer = [255, 251, 201];
        Assert.Single(stream.ByteWrites, bytes => bytes.SequenceEqual(offer));
        Assert.False(await session.SendGmcpAsync("Test"u8.ToArray()));

        stream.Enqueue(255, 253, 201);
        await session.ReadAsync(Slice);
        long before = session.Context.CharsSent;
        Assert.True(await session.SendGmcpAsync([.. "Test "u8, 255]));
        byte[] expected = [255, 250, 201, .. "Test "u8, 255, 255, 255, 240];
        Assert.Contains(stream.ByteWrites, bytes => bytes.SequenceEqual(expected));
        Assert.Equal(expected.Length, session.Context.CharsSent - before);
    }

    [Fact]
    public async Task GmcpReceived_OnlyDispatchesValidMessagesDuringAgreement()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, CancellationToken.None);
        List<(string Package, int? Size)> received = [];
        session.GmcpReceived += (package, data) => received.Add((package, data?["cols"]?.GetValue<int>()));
        await session.OfferGmcpAsync();
        byte[] frame = [255, 250, 201, .. """Map.Size {"cols":37}"""u8, 255, 240];
        byte[] input = [.. frame, 255, 253, 201, 255, 250, 201, .. "Bad {"u8, 255, 240,
            .. frame, 255, 254, 201, .. frame, .. "ok"u8];
        stream.Enqueue([.. input.Select(static b => (int)b)]);
        Assert.Equal("ok", await session.ReadAsync(Slice));
        Assert.Equal(("Map.Size", (int?)37), Assert.Single(received));
        Assert.False(session.GmcpEnabled);
        Assert.False(await session.SendGmcpAsync("Test"u8.ToArray()));
    }

    [Fact]
    public async Task GmcpReceived_Latin1Terminal_DecodesUtf8Json()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new() { TextEncoding = Encoding.Latin1 }, default);
        string? name = null;
        session.GmcpReceived += (_, data) => name = data?.GetValue<string>();
        await session.OfferGmcpAsync();
        byte[] input = [255, 253, 201, 255, 253, 42, 255, 250, 42, 1, .. ";ISO-8859-1"u8, 255, 240,
            255, 250, 201, .. "Map.Name \"café\""u8, 255, 240, 0xe9];
        stream.Enqueue([.. input.Select(static b => (int)b)]);
        Assert.Equal("é", await session.ReadAsync(Slice));
        Assert.Equal("café", name);
    }

    [Fact]
    public async Task SendGmcpAsync_DisabledWhileQueued_SkipsFrame()
    {
        using var stream = A.Fake<IByteStream>();
        A.CallTo(() => stream.Connected).Returns(true);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = A.CallTo(() => stream.WriteAsync(A<byte[]>._, A<int>._, A<int>._, A<CancellationToken>._));
        writes.Returns(release.Task);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(3));
        using ServerSession session = new(stream, new() { RequestCharacterSet = false }, deadline.Token);
        session.Negotiation.ReceivedDo((int)Options.Gmcp, agree: true);
        Task first = session.WriteAsync("text", deadline.Token);
        Task<bool> queued = session.SendGmcpAsync("Test"u8.ToArray(), deadline.Token);
        session.Negotiation.ReceivedDont((int)Options.Gmcp);
        release.SetResult();
        await first.WaitAsync(deadline.Token);
        Assert.False(await queued.WaitAsync(deadline.Token));
        writes.MustHaveHappenedOnceExactly();
    }
}
