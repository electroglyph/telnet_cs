namespace telnet_cs.Tests;

using telnet_cs.Fuzz;
using telnet_cs.IO;
using telnet_cs.Protocol;
using telnet_cs.Server;
using Xunit;

[Collection("Serial")]
public sealed class WireSweepTests
{
    [Theory]
    [InlineData("client")]
    [InlineData("parser")]
    [InlineData("session")]
    public void GenerateForTarget_WireSweep_CoversCommandsFramesAndOptions(string target)
    {
        HashSet<string> actual = [];
        foreach (int index in Enumerable.Range(0, Corpus.WireCases.Length))
        {
            FuzzInput Generate(int limit) => Mutator.GenerateForTarget(target, 107, index * 4, limit);
            var input = Generate(65536);
            actual.Add(Convert.ToHexString(input.Bytes));
            foreach (int limit in new[] { 1, 3, 11, 65536 })
            {
                var sample = Generate(limit);
                Assert.Equal(input.Bytes.Take(limit), sample.Bytes);
                Assert.Equal(Generate(limit).Splits, sample.Splits);
                Assert.All(Feed.Chunks(sample), chunk => Assert.True(chunk.Length > 0));
                Assert.Equal(sample.Bytes, Feed.Chunks(sample).SelectMany(chunk =>
                    sample.Bytes.Skip(chunk.Start).Take(chunk.Length)));
            }
        }

        void Require(params byte[] frame) => Assert.Contains(Convert.ToHexString(frame), actual);
        foreach (var command in Enum.GetValues<Commands>())
        {
            if ((byte)command is < 250 or 255)
            {
                Require(255, (byte)command);
            }
        }

        foreach (var frame in Corpus.Entries)
        {
            if (frame is [255, 250, var option, .., 255, 240])
            {
                Require([255, 251, option, .. frame]);
                Require([255, 253, option, .. frame]);
            }
        }

        foreach (byte option in Enumerable.Range(0, 256).Select(i => (byte)i))
        {
            Require(255, 251, option, 255, 253, option, 255, 252, option, 255, 254, option);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadAsync_Extensions_DeliversExactBodiesAcrossReadBoundaries(bool server, bool fragmented)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));
        using ByteStreamHandler handler = new(stream, guard, 1) { IsServerRole = server };
        List<string> events = [];
        handler.GmcpReceived = (name, data) => events.Add($"{name}={data?["hp"]}");
        handler.MsdpReceived = data => events.Add($"hp={data["HP"]}");
        handler.MsspReceived = data => events.Add($"name={data["NAME"]}");
        handler.AtcpReceived = (name, value) => events.Add($"{name}={value}");
        handler.ZmpReceived = (name, args) => events.Add($"{name}={string.Join(",", args)}");
        handler.MspReceived = body => events.Add(Convert.ToHexString(body));
        handler.MxpReceived = body => events.Add(Convert.ToHexString(body));
        handler.ComPortReceived = body => events.Add(Convert.ToHexString(body));
        handler.LineflowReceived = mode => events.Add($"flow={mode}");
        handler.Negotiation.ReceivedDo(33, true);
        byte[] bytes = [
            255, 250, 201, .. """Char.Vitals {"hp":7}"""u8, 255, 240,
            255, 250, 69, 1, .. "HP"u8, 2, 55, 255, 240,
            255, 250, 70, 1, .. "NAME"u8, 2, 65, 255, 240,
            255, 250, 200, .. "Room.Exits ne"u8, 255, 240,
            255, 250, 93, .. "test\0a\0"u8, 255, 240,
            255, 250, 90, 65, 255, 240, 255, 250, 91, 66, 255, 240,
            255, 250, 44, 1, 255, 255, 2, 255, 240,
            255, 250, 33, 0, 255, 240, 255, 250, 33, 9, 255, 240,
        ];
        await DeliverAsync(stream, handler, bytes, fragmented);
        Assert.Equal(["Char.Vitals=7", "hp=7", "name=A", "Room.Exits=ne", "test=a", "41", "42", "01FF02", "flow=0"], events);
        Assert.False(handler.LineflowEnabled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadAsync_CrossedOffersAndQueuedDisable_KeepDirectionsIndependent(bool server, bool fragmented)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));
        using ByteStreamHandler handler = new(stream, guard, 1) { IsServerRole = server };
        var state = handler.Negotiation;
        Assert.Equal(Commands.Do, state.RequestEnable(3));
        Assert.Equal(Commands.Will, state.OfferEnable(3));
        Assert.Null(state.OfferDisable(3));
        await DeliverAsync(stream, handler, [255, 251, 3, 255, 253, 3, 255, 254, 3, 255, 251, 3], fragmented);
        Assert.True(state.IsEnabledByPeer(3));
        Assert.False(state.IsEnabledByUs(3));
        Assert.Equal(new byte[] { 255, 252, 3 }, stream.ByteWrites.SelectMany(b => b));
    }

    [Fact]
    public async Task LoadAsync_SavedFailure_ReplaysSameChunkBoundaries()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            FuzzInput original = new([255, 251, 3, 255, 252, 3], [1, 2, 4]);
            await CrashReporter.SaveAsync(directory.FullName, "parser", 7, 2, original,
                new InvalidDataException(), CancellationToken.None);
            var replay = await CrashReporter.LoadAsync(directory.GetFiles("*.bin").Single().FullName, CancellationToken.None);
            Assert.Equal(original.Bytes, replay.Bytes);
            Assert.Equal(original.Splits, replay.Splits);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestTerminalSpeedAsync_PendingRequest_ConsumesReplyOnce(bool waitForProbe)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(5));
        using ServerSession session = new(stream, guard.Token);
        session.Negotiation.ReceivedWill(32, true);
        byte[] request = [255, 250, 32, 1, 255, 240];
        async Task WaitForSendAsync()
        {
            while (!stream.ByteWrites.Any(frame => frame.SequenceEqual(request)))
            {
                await Task.Delay(1, guard.Token);
            }
        }

        if (waitForProbe)
        {
            await WaitForSendAsync();
        }

        var pending = session.RequestTerminalSpeedAsync(TimeSpan.FromSeconds(4), guard.Token);
        await WaitForSendAsync();

        Assert.Null(await session.RequestTerminalSpeedAsync(TimeSpan.FromSeconds(1), guard.Token));
        stream.Enqueue(255, 250, 32, 0, 57, 54, 48, 48, 44, 57, 54, 48, 48, 255, 240);
        Assert.Equal("9600,9600", await pending);
        Assert.Single(stream.ByteWrites, frame => frame.SequenceEqual(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Tls_RefusesCompressionInBothDirections(bool server)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));
        using ByteStreamHandler handler = new(stream, guard, 1) { IsServerRole = server, IsTlsActive = true };
        foreach (byte option in new byte[] { 86, 87, 88 })
        {
            await DeliverAsync(stream, handler, [255, 251, option, 255, 253, option, 255, 252, option, 255, 254, option], true);
            Assert.False(handler.Negotiation.IsEnabledByUs(option));
            Assert.False(handler.Negotiation.IsEnabledByPeer(option));
        }

        byte[] expected = [255, 254, 86, 255, 252, 86, 255, 254, 87, 255, 252, 87, 255, 254, 88, 255, 252, 88];
        Assert.Equal(expected, stream.ByteWrites.SelectMany(b => b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_RepeatedStatusAndLinemode_AnswersEachRequest(bool server)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));
        using ByteStreamHandler handler = new(stream, guard, 1) { IsServerRole = server };
        handler.Negotiation.ReceivedDo(5, true);
        byte[] send = [255, 250, 5, 1, 255, 240];
        byte[] status = [255, 250, 5, 0, 255, 240];
        await DeliverAsync(stream, handler, [.. send, .. send], true);
        handler.Negotiation.ReceivedDo(34, true);
        await DeliverAsync(stream, handler, [255, 250, 34, 1, 3, 255, 240], true);
        byte[] expected = [.. status, .. status, 255, 250, 34, 1, 7, 255, 240];
        Assert.Equal(expected, stream.ByteWrites.SelectMany(b => b));
    }

    [Fact]
    public async Task RequestNewEnvironmentAsync_ThenCharset_DeliversRepliesToPendingCollectors()
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(10));
        using ServerSession session = new(stream, new TelnetServerOptions { CharsetOffers = ["UTF-8"] }, guard.Token);
        session.Negotiation.ReceivedWill(39, true);
        session.Negotiation.ReceivedWill(42, true);
        var timeout = TimeSpan.FromSeconds(4);

        async Task AnswerAsync(byte[] request, byte[] reply)
        {
            while (!stream.ByteWrites.Any(frame => frame.SequenceEqual(request)))
            {
                await Task.Delay(1, guard.Token);
            }

            stream.Enqueue([.. reply.Select(b => (int)b)]);
        }

        var environment = session.RequestNewEnvironmentAsync(timeout, cancellationToken: guard.Token);
        await AnswerAsync([255, 250, 39, 1, 255, 240], [255, 250, 39, 0, 0, .. "TERM"u8, 1, .. "ansi"u8, 255, 240]);
        Assert.Equal("ansi", (await environment)["TERM"]);
        var charset = session.RequestCharsetAsync(timeout, guard.Token);
        await AnswerAsync([255, 250, 42, 1, .. " UTF-8"u8, 255, 240], [255, 250, 42, 2, .. "UTF-8"u8, 255, 240]);
        Assert.Equal("UTF-8", await charset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_LegacyCompression_RestartsAfterPlainText(bool server)
    {
        using ScriptedStream stream = new();
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(5));
        using ByteStreamHandler handler = new(stream, guard, 1) { IsServerRole = server };
        byte option = server ? (byte)87 : (byte)86;
        handler.Negotiation.ReceivedWill(option, true);
        List<int> starts = [];
        handler.Mccp2StartReceived = () => starts.Add(86);
        handler.Mccp3StartReceived = () => starts.Add(87);
        byte[] compressed = Convert.FromHexString("789ccb48cdc9c90700062c0215");
        foreach (int pass in Enumerable.Range(1, 2))
        {
            stream.Enqueue(255, 250, option, 255);
            Assert.Empty(await handler.ReadAsync(TimeSpan.FromMilliseconds(25)));
            stream.Enqueue([240, .. compressed.Select(b => (int)b)]);
            Assert.Equal("hello", await handler.ReadAsync(TimeSpan.FromMilliseconds(100)));
            stream.Enqueue(33);
            Assert.Equal("!", await handler.ReadAsync(TimeSpan.FromMilliseconds(100)));
            Assert.Equal(Enumerable.Repeat((int)option, pass), starts);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RunAsync_Loopback_CompletesWithinDeadline(int flags)
    {
        using CancellationTokenSource guard = new(TimeSpan.FromSeconds(15));
        await LoopbackHarness.RunAsync(new([(byte)flags, 255], []), guard.Token).WaitAsync(guard.Token);
    }

    private static async Task DeliverAsync(ScriptedStream stream, ByteStreamHandler handler, byte[] bytes, bool fragmented)
    {
        foreach (var chunk in bytes.Chunk(fragmented ? 1 : bytes.Length))
        {
            stream.Enqueue([.. chunk.Select(b => (int)b)]);
            await handler.ReadAsync(TimeSpan.FromMilliseconds(10));
        }
    }
}
