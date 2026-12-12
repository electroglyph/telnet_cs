namespace telnet_cs.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using FakeItEasy;
using telnet_cs.Client;
using telnet_cs.IO;
using telnet_cs.Protocol;
using telnet_cs.Server;
using telnet_cs.Transport;
using Xunit;

[Collection("Serial")]
public sealed class StreamBoundaryTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(40);

    private static void QueueBytes(ScriptedStream stream, params ReadOnlySpan<byte> bytes) =>
        stream.Enqueue([.. bytes.ToArray().Select(static b => (int)b)]);

    private static byte[] Request(string name) =>
        EnvironmentProtocol.FrameSubnegotiation(42, CharsetProtocol.BuildRequest([name]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_CharsetChangeInOneRead_DecodesEachRunSeparately(bool server)
    {
        using ScriptedStream stream = new();
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new() { TextEncoding = Encoding.Latin1 }, default)
            : await Client.CreateAsync(stream, Budget);
        if (session is Client client)
        {
            client.Settings.TextEncoding = Encoding.Latin1;
        }

        QueueBytes(stream, [255, 253, 42, 0xe9, .. Request("UTF-8"), 0xc3, 0xa9]);
        Assert.Equal("éé", await session.ReadAsync(Slice, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_AfterPeerCharsetRequest_UsesAcceptedCharset(bool server)
    {
        using ScriptedStream stream = new();
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new() { TextEncoding = Encoding.Latin1 }, default)
            : await Client.CreateAsync(stream, Budget);
        if (session is Client client)
        {
            client.Settings.TextEncoding = Encoding.Latin1;
        }

        QueueBytes(stream, [255, 253, 0, 255, 253, 42, .. Request("UTF-8")]);
        await session.ReadAsync(Slice, default);
        byte[] accepted = [255, 250, 42, 2, .. "UTF-8"u8, 255, 240];
        Assert.Contains(stream.ByteWrites, frame => frame.SequenceEqual(accepted));
        if (session is ServerSession peer)
        {
            await peer.WriteAsync("é");
        }
        else
        {
            await ((Client)session).WriteAsync("é");
        }

        Assert.Contains(stream.ByteWrites, frame => frame.AsSpan().SequenceEqual("é"u8));
    }

    [Fact]
    public async Task ReadAsync_ServerAcceptsPeerRequest_KeepsCharsetOnNextRead()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new() { TextEncoding = Encoding.Latin1 }, default);
        QueueBytes(stream, [255, 253, 42, .. Request("UTF-8"), 0xc3]);
        Assert.Empty(await session.ReadAsync(Slice));
        stream.Enqueue(0xa9);
        Assert.Equal("é", await session.ReadAsync(Slice));
    }

    [Fact]
    public async Task ReadAsync_MudFramesAcrossReads_KeepNegotiatedLatin1()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new() { TextEncoding = Encoding.Latin1 }, default);
        byte[] frame = EnvironmentProtocol.FrameSubnegotiation(200, "Test é"u8.ToArray());
        QueueBytes(stream, [255, 253, 42, .. Request("ISO-8859-1"), .. frame]);
        await session.ReadAsync(Slice);
        QueueBytes(stream, frame);
        await session.ReadAsync(Slice);
        Assert.Equal(["Ã©", "Ã©"], session.AtcpData.Select(static item => item.Value));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadAsync_SynchAcrossReads_ResumesAtDataMark(bool replaceHandler, bool splitBeforeIac)
    {
        using ScriptedStream stream = new(65);
        using ByteStreamHandler first = new(stream);
        first.EnterSynchDiscard();
        if (!splitBeforeIac)
        {
            stream.Enqueue(255);
        }

        Assert.Empty(await first.ReadAsync(Slice));
        using ByteStreamHandler second = new(stream) { FramingState = first.FramingState };
        if (splitBeforeIac)
        {
            stream.Enqueue(67, 255);
        }

        stream.Enqueue(242, 66);
        Assert.Equal("B", await (replaceHandler ? second : first).ReadAsync(Slice));
    }

    [Fact]
    public async Task SendSynchAsync_PublicSenderAndReceiver_DeliverFollowingText()
    {
        using CancellationTokenSource deadline = new(Budget);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpByteStream outbound = new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
        using telnet_cs.Transport.TcpClient tcp = new(socket);
        using TcpByteStream inbound = new(tcp);
        using var sender = await Client.CreateAsync(outbound, Budget);
        using var receiver = await Client.CreateAsync(inbound, Budget);
        await sender.SendSynchAsync(deadline.Token);
        await sender.WriteAsync("after", deadline.Token);
        Assert.Equal("after", await receiver.ReadAsync(TimeSpan.FromMilliseconds(250), deadline.Token));
    }

    [Fact]
    public async Task TerminatedReadAsync_ClosedStream_StopsPolling()
    {
        var stream = A.Fake<IByteStream>();
        A.CallTo(() => stream.Connected).Returns(true);
        using var client = await Client.CreateAsync(stream, Budget);
        int probes = 0;
        A.CallTo(() => stream.Connected).ReturnsLazily(() =>
        {
            probes++;
            return false;
        });
        await Assert.ThrowsAsync<TimeoutException>(() => client.TerminatedReadAsync(">", Slice));
        Assert.InRange(probes, 1, 10);
    }

    [Fact]
    public async Task ReadExactlyAsync_QueuedReader_DeadlineIncludesGateWait()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Budget);
        using CancellationTokenSource stop = new(Budget);
        var prior = client.ReadAsync(Budget, stop.Token);
        var exact = client.ReadExactlyAsync(1, Slice);
        var completed = await Task.WhenAny(exact, Task.Delay(500));
        await stop.CancelAsync();
        await prior;
        Assert.Same(exact, completed);
        stream.Enqueue('Z');
        await Assert.ThrowsAsync<TimeoutException>(() => exact);
        Assert.Equal("Z", await client.ReadAsync(Slice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminatedReadAsync_OverLimitWithDelimiter_PreservesNextLine(bool server)
    {
        using ScriptedStream stream = new("AAAAAAAAAAA\nok\n");
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new() { MaxTerminatedReadChars = 10 }, default)
            : await Client.CreateAsync(stream, Budget);
        if (session is Client client)
        {
            client.MaxTerminatedReadChars = 10;
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.TerminatedReadAsync("\n", Budget));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => ((ServerSession)session).TerminatedReadAsync("\n", Budget));
        }

        Assert.Equal("ok\n", await session.ReadAsync(Slice, default));
    }

    [Fact]
    public async Task TerminatedReadAsync_SplitCrLfAtLimit_AcceptsWholeDelimiter()
    {
        using ScriptedStream stream = new(">AAAAAAAAAA\r");
        using var client = await Client.CreateAsync(stream, Budget);
        client.MaxTerminatedReadChars = 10;
        Assert.Equal(">", await client.TerminatedReadAsync(">", Budget));
        stream.Enqueue(10);
        Assert.Equal("AAAAAAAAAA\r\n", await client.TerminatedReadAsync("\r\n", Budget));
    }

    [Theory]
    [InlineData('\u0015')]
    [InlineData('\u0017')]
    public void Feed_EraseSupplementaryCharacter_EchoesOneErase(char key)
    {
        LinemodeBuffer buffer = new();
        foreach (char unit in "𝄞")
        {
            buffer.Feed(unit);
        }

        Assert.Equal("\b \b", buffer.Feed(key).Echo);
        Assert.Empty(buffer.Flush());
    }
}
