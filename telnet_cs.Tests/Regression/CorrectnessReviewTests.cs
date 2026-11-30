namespace telnet_cs.Tests;

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FakeItEasy;
using telnet_cs.Client;
using telnet_cs.Encodings;
using telnet_cs.Fuzz;
using telnet_cs.IO;
using telnet_cs.Protocol;
using telnet_cs.Server;
using telnet_cs.Transport;
using Xunit;
using TcpClient = System.Net.Sockets.TcpClient;

[Collection("Serial")]
public sealed class CorrectnessReviewTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Utf8CharacterSplitAcrossReads_PreservesDecoderState(bool server)
    {
        using ScriptedStream stream = new(0xC3);
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new() { TextEncoding = Encoding.UTF8 }, CancellationToken.None)
            : await Client.CreateAsync(stream, Budget);
        if (session is Client client)
        {
            client.Settings.TextEncoding = Encoding.UTF8;
        }

        string first = await session.ReadAsync(Budget, CancellationToken.None);
        stream.Enqueue(0xA9);
        string second = await session.ReadAsync(Budget, CancellationToken.None);

        Assert.Empty(first);
        Assert.Equal("é", second);
    }

    [Fact]
    public async Task ReadAsync_CharsetAcceptedInEarlierRead_UsesAgreedEncoding()
    {
        using ScriptedStream stream = new(Wire.Iac, Wire.Do, (int)Options.CharacterSet);
        using var client = await Client.CreateAsync(stream, Budget);
        client.Settings.TextEncoding = Encoding.Latin1;
        byte[] request = EnvironmentProtocol.FrameSubnegotiation(
            (int)Options.CharacterSet, CharsetProtocol.BuildRequest(["UTF-8"]));
        stream.Enqueue([.. request.Select(static octet => (int)octet)]);
        await client.ReadAsync(TimeSpan.FromMilliseconds(40));
        byte[] accepted = [Wire.Iac, Wire.Sb, (byte)Options.CharacterSet, 2, .. "UTF-8"u8, Wire.Iac, Wire.Se];
        Assert.Contains(stream.ByteWrites, frame => frame.SequenceEqual(accepted));

        stream.Enqueue(0xC3, 0xA9, (int)'!');
        Assert.Equal("é!", await client.ReadAsync(Budget));
    }

    [Fact]
    public async Task ReadAsync_SyncTermFontSelectedInEarlierRead_UsesSelectedEncoding()
    {
        const string selection = "\u001b[0;32 D";
        const byte data = 0xC1;
        using ScriptedStream stream = new(selection);
        using var client = await Client.CreateAsync(stream, Budget);
        client.Settings.TextEncoding = null;
        await client.ReadAsync(Budget);
        stream.Enqueue(data);

        Assert.Equal(Encoding.GetEncoding("petscii").GetString([data]), await client.ReadAsync(Budget));
    }

    [Fact]
    public async Task ReadAsync_SyncTermFontSelection_PreservesControlSequence()
    {
        const string selection = "\u001b[0;32 D";
        using ScriptedStream stream = new(selection);
        using var client = await Client.CreateAsync(stream, Budget);
        client.Settings.TextEncoding = null;

        Assert.Equal(selection, await client.ReadAsync(Budget));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Big5ArtByteAtEof_FlushesDecoder(bool server)
    {
        var (sender, receiver) = InMemoryPipe.Create();
        using (sender)
        using (receiver)
        {
            Big5BbsEncoding encoding = new();
            using TelnetSessionBase session = server
                ? new ServerSession(receiver, new() { TextEncoding = encoding }, CancellationToken.None)
                : await Client.CreateAsync(receiver, Budget);
            if (session is Client client)
            {
                client.Settings.TextEncoding = encoding;
            }

            Assert.Equal("░", encoding.GetString([0xB0]));
            await sender.WriteByteAsync(0xB0, CancellationToken.None);
            string beforeEof = await session.ReadAsync(Budget, CancellationToken.None);
            Assert.Equal(0, receiver.Available);
            sender.Close();

            Assert.Equal("░", beforeEof + await session.ReadAsync(Budget, CancellationToken.None));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestEnableAsync_PreCanceledFirstAttempt_AllowsRetry(bool server)
    {
        using ScriptedStream stream = new(string.Empty);
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new(), CancellationToken.None)
            : await Client.CreateAsync(stream, Budget);
        Func<Options, CancellationToken, Task> request = session switch
        {
            ServerSession serverSession => serverSession.RequestEnableAsync,
            Client client => client.RequestEnableAsync,
            _ => throw new InvalidOperationException(),
        };
        var error = await Record.ExceptionAsync(
            () => request(Options.WindowSize, new CancellationToken(canceled: true)));
        Assert.True(error is null or OperationCanceledException);
        Assert.Empty(stream.ByteWrites);

        await request(Options.WindowSize, CancellationToken.None);

        byte[] frame = [Wire.Iac, Wire.Do, (byte)Options.WindowSize];
        Assert.Contains(stream.ByteWrites, write => write.SequenceEqual(frame));
    }

    [Theory]
    [InlineData("regex")]
    [InlineData("strings")]
    [InlineData("regexes")]
    public async Task TerminatedReadAsync_ServerOverloads_PreservePipelinedSuffix(string overload)
    {
        using ScriptedStream stream = new("one>two");
        using ServerSession session = new(stream, new(), CancellationToken.None);

        string first = overload switch
        {
            "regex" => await session.TerminatedReadAsync(new Regex(">"), Budget),
            "strings" => await session.TerminatedReadAsync([">", "!"], Budget),
            "regexes" => await session.TerminatedReadAsync([new Regex(">"), new Regex("!")], Budget),
            _ => throw new ArgumentOutOfRangeException(nameof(overload)),
        };

        string next = await session.ReadAsync(TimeSpan.FromMilliseconds(100));
        Assert.Equal(("one>", "two"), (first, next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminatedReadAsync_CrNulInPipelinedSuffix_RawReadPreservesBytes(bool server)
    {
        using ScriptedStream stream = new("one>two\r\0three");
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new(), CancellationToken.None)
            : await Client.CreateAsync(stream, Budget);

        string first = session switch
        {
            ServerSession serverSession => await serverSession.TerminatedReadAsync(">", Budget),
            Client client => await client.TerminatedReadAsync(">", Budget),
            _ => throw new InvalidOperationException(),
        };

        Assert.Equal("one>", first);
        Assert.Equal("two\r\0three", await session.ReadAsync(Budget, CancellationToken.None));
    }

    [Fact]
    public async Task ReadExactlyAsync_CancellationDuringRead_ThrowsCancellation()
    {
        using CancellationTokenSource cancellation = new();
        using ScriptedStream stream = new(Wire.Iac, (int)Commands.GoAhead);
        using var client = await Client.CreateAsync(stream, Budget);
        client.GoAheadReceived += (_, _) => cancellation.Cancel();

        var error = await Record.ExceptionAsync(
            () => client.ReadExactlyAsync(1, Budget, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task ReadAsync_DisposeFromGoAheadHandler_CompletesPendingRead()
    {
        using ScriptedStream stream = new(Wire.Iac, (int)Commands.GoAhead);
        using var client = await Client.CreateAsync(stream, Budget);
        client.GoAheadReceived += (_, _) => client.Dispose();

        string? result = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            result = await client.ReadAsync(Budget);
        });

        Assert.False(client.IsConnected);
        Assert.Null(error);
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    [Trait("CorrectnessReview", "Observation")]
    public async Task WaitForClientAsync_AfterRestart_ReturnsQueuedClosedSessionFirst()
    {
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        using TelnetServer server = new(0, new()
        {
            ListenAddress = IPAddress.Loopback,
            DisableAllNegotiation = true,
        });
        server.Start();
        using TcpClient firstPeer = new();
        await firstPeer.ConnectAsync(IPAddress.Loopback, server.Port, cancellation.Token);
        using var first = await server.AcceptSessionAsync(cancellation.Token);
        server.Stop();
        Assert.False(first.IsConnected);
        server.Start();
        using TcpClient secondPeer = new();
        await secondPeer.ConnectAsync(IPAddress.Loopback, server.Port, cancellation.Token);
        using var second = await server.AcceptSessionAsync(cancellation.Token);

        var notification = await server.WaitForClientAsync(cancellation.Token);
        Assert.Same(first, notification);
        Assert.False(notification.IsConnected);
        Assert.Same(second, await server.WaitForClientAsync(cancellation.Token));
        Assert.True(second.IsConnected);
    }

    [Fact]
    public async Task Stop_SessionAwaitingNegotiation_ClosesAcceptedTransport()
    {
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        using TelnetServer server = new(0, new() { ListenAddress = IPAddress.Loopback });
        server.Start();
        using TcpClient peer = new();
        await peer.ConnectAsync(IPAddress.Loopback, server.Port, cancellation.Token);
        using var pending = await server.AcceptTcpAsync(cancellation.Token);
        Assert.True(pending.IsConnected);

        server.Stop();

        using CancellationTokenSource eofTimeout = new(TimeSpan.FromMilliseconds(300));
        int? bytesRead = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            bytesRead = await peer.GetStream().ReadAsync(new byte[1], eofTimeout.Token);
        });
        Assert.True(!pending.IsConnected && bytesRead == 0,
            $"Session connected: {pending.IsConnected}. Peer read: {bytesRead}. Error: {error?.GetType().Name}.");
    }

    [Fact]
    public async Task RunReplAsync_PipelinedShortCommands_AppliesLimitPerLine()
    {
        using CancellationTokenSource cancellation = new(Budget);
        using ScriptedStream stream = new("help\nhelp\nquit\n");
        using ServerSession session = new(
            stream, new() { MaxReplLineLength = 8, NeverSendGa = true }, CancellationToken.None);

        await ServerShells.RunReplAsync(session, cancellation.Token);

        string output = Encoding.ASCII.GetString(stream.ByteWrites.SelectMany(static bytes => bytes).ToArray());
        Assert.True(!output.Contains("Line too long.", StringComparison.Ordinal) &&
            output.Contains("Goodbye.", StringComparison.Ordinal), output);
    }

    [Fact]
    public async Task WriteAsync_AfterFailedCompressedWrite_DoesNotReportUndecodableDataAsSent()
    {
        var inner = A.Fake<IByteStream>();
        byte[] sent = [];
        int writes = 0;
        A.CallTo(() => inner.WriteAsync(A<byte[]>._, A<int>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((byte[] buffer, int offset, int count, CancellationToken _) =>
            {
                if (writes++ == 0)
                {
                    return Task.FromException(new IOException("Simulated write failure before any bytes were delivered."));
                }

                sent = buffer.AsSpan(offset, count).ToArray();
                return Task.CompletedTask;
            });
        using MccpWriteFilter filter = new(inner, new());
        await Assert.ThrowsAsync<IOException>(() => filter.WriteAsync("first", CancellationToken.None));
        var retryError = await Record.ExceptionAsync(() => filter.WriteAsync("second", CancellationToken.None));
        if (retryError is IOException or InvalidOperationException)
        {
            return;
        }

        Assert.Null(retryError);
        using MemoryStream wire = new(sent);
        using ZLibStream inflate = new(wire, CompressionMode.Decompress);
        using MemoryStream decoded = new();
        await inflate.CopyToAsync(decoded, CancellationToken.None);
        Assert.Equal("second", Encoding.ASCII.GetString(decoded.ToArray()));
    }

    [Fact]
    public void Feed_EraseSupplementaryCharacter_RemovesEntireCharacter()
    {
        LinemodeBuffer buffer = new();
        foreach (char character in "A🙂")
        {
            buffer.Feed(character);
        }

        buffer.Feed('\u007f');
        var line = buffer.Feed('\n');

        Assert.Equal("A\n"u8.ToArray(), line.Data);
    }

    [Fact]
    public void CreateAtascii_EditingExportedMap_DoesNotChangeDefaultTranslation()
    {
        var arrow = InputFilter.AtasciiSequences.Single(
            static entry => entry.Key.AsSpan().SequenceEqual("\u001b[A"u8));
        byte original = arrow.Value[0];
        try
        {
            arrow.Value[0] = 0;
            byte[] translated = InputFilter.CreateAtascii().Feed("\u001b[A"u8);

            Assert.Equal([0x1C], translated);
        }
        finally
        {
            arrow.Value[0] = original;
        }
    }

    [Theory]
    [InlineData("atascii")]
    [InlineData("petscii")]
    [InlineData("atarist")]
    [InlineData("big5bbs")]
    public void GetEncoder_ExplicitEncoderFallback_UsesReplacement(string name)
    {
        var encoder = Assert.IsAssignableFrom<Encoding>(TelnetEncodingProvider.Instance.GetEncoding(name)).GetEncoder();
        encoder.Fallback = new EncoderReplacementFallback("?");
        byte[] output = new byte[16];

        int written = encoder.GetBytes("🙂".ToCharArray(), 0, 2, output, 0, flush: true);

        Assert.Equal("?"u8.ToArray(), output[..written]);
    }

    [Theory]
    [InlineData("atascii")]
    [InlineData("petscii")]
    [InlineData("atarist")]
    [InlineData("big5bbs")]
    public void GetBytes_FallbackSetOnWritableEncodingClone_UsesReplacement(string name)
    {
        var original = Assert.IsAssignableFrom<Encoding>(TelnetEncodingProvider.Instance.GetEncoding(name));
        var clone = Assert.IsAssignableFrom<Encoding>(original.Clone());
        clone.EncoderFallback = new EncoderReplacementFallback("?");

        Assert.Equal("?"u8.ToArray(), clone.GetBytes("🙂"));
    }

    [Fact]
    public void GetMaxByteCount_Big5MultibyteReplacement_BoundsActualOutput()
    {
        var encoding = Assert.IsAssignableFrom<Encoding>(TelnetEncodingProvider.Instance.GetEncoding(
            "big5bbs", new EncoderReplacementFallback("中文"), DecoderFallback.ExceptionFallback));

        byte[] encoded = encoding.GetBytes("☃");
        Assert.Equal(encoding.GetBytes("中文"), encoded);
        Assert.InRange(encoding.GetMaxByteCount(1), encoded.Length, int.MaxValue);
    }

    [Fact]
    public void GetMaxByteCount_AtasciiPendingCarriageReturn_BoundsNextChunk()
    {
        AtasciiEncoding encoding = new();
        var encoder = encoding.GetEncoder();
        byte[] output = new byte[16];
        Assert.Equal(0, encoder.GetBytes(['\r'], 0, 1, output, 0, flush: false));
        int nextCount = encoder.GetBytes(['A'], 0, 1, output, 0, flush: true);

        Assert.Equal([0x9B, 0x41], output[..nextCount]);
        Assert.InRange(encoding.GetMaxByteCount(1), nextCount, int.MaxValue);
    }

    [Fact]
    public void Observe_ExistingCorpus_PreservesEarlierFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string existing = Path.Combine(directory.FullName, "novel-000000.bin");
            File.WriteAllBytes(existing, "first"u8.ToArray());
            CoverageTracker tracker = new(directory.FullName);

            tracker.Observe("second"u8.ToArray(), 0, 0);

            var contents = directory.GetFiles("*.bin")
                .Select(static file => File.ReadAllText(file.FullName))
                .Order(StringComparer.Ordinal);
            Assert.Equal(["first", "second"], contents);
            Assert.Equal("first", File.ReadAllText(existing));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RequestXDisplayAsync_BufferedApplicationText_StillReadsReply()
    {
        using ScriptedStream stream = new("prompt>next");
        using ServerSession session = new(stream, new(), CancellationToken.None);
        Assert.Equal("prompt>", await session.TerminatedReadAsync(">", Budget));
        session.Negotiation.ReceivedWill((int)Options.XDisplay, agree: true);
        byte[] reply = EnvironmentProtocol.FrameSubnegotiation((int)Options.XDisplay, [0, .. "screen:0"u8]);
        stream.Enqueue([.. reply.Select(static value => (int)value)]);

        string? display = await session.RequestXDisplayAsync(TimeSpan.FromMilliseconds(150));

        Assert.Equal("next", await session.ReadAsync(Budget));
        await session.ReadAsync(TimeSpan.FromMilliseconds(50));
        Assert.Equal("screen:0", session.ClientXDisplay);
        Assert.Equal("screen:0", display);
    }

    [Theory]
    [InlineData(Options.OldEnvironment)]
    [InlineData(Options.NewEnvironment)]
    public async Task RequestEnvironmentAsync_BatchedNames_PreservesEachRequestedName(Options option)
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new() { RequestNewEnvironment = false }, CancellationToken.None);
        session.Negotiation.ReceivedWill((int)option, agree: true);
        await session.ReadAsync(TimeSpan.FromMilliseconds(50));
        int writesBeforeRequest = stream.ByteWrites.Count;
        var names = Enumerable.Range(0, 40)
            .Select(static index => FormattableString.Invariant($"K{index:D4}"))
            .ToArray();
        byte[] variables =
        [
            .. names.SelectMany(static name => (byte[])[EnvironmentProtocol.UserVar, .. Encoding.ASCII.GetBytes(name)]),
        ];
        _ = option switch
        {
            Options.OldEnvironment => await session.RequestEnvironmentAsync(TimeSpan.Zero, variables),
            Options.NewEnvironment => await session.RequestNewEnvironmentAsync(TimeSpan.Zero, variables),
            _ => throw new ArgumentOutOfRangeException(nameof(option)),
        };

        byte[] header = [Wire.Iac, Wire.Sb, (byte)option, EnvironmentProtocol.Send];
        var requests = stream.ByteWrites
            .Skip(writesBeforeRequest)
            .Where(frame => frame.AsSpan().StartsWith(header))
            .ToArray();
        Assert.True(requests.Length > 1);
        Assert.All(requests, static frame => Assert.Equal([Wire.Iac, Wire.Se], frame[^2..]));
        Assert.Equal(variables, requests.SelectMany(static frame => frame[4..^2]).ToArray());
        var requestedNames = requests
            .SelectMany(static frame => EnvironmentProtocol.ParseEntries(
                EnvironmentProtocol.BuildResponse(
                    EnvironmentProtocol.Is, frame[4..^2], null, null, null)))
            .Select(static entry => entry.Name)
            .ToArray();

        Assert.Equal(names, requestedNames);
    }

    [Fact]
    public async Task SendLineflowModeAsync_PreCanceledSend_ReportsNoFrameSent()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new(), CancellationToken.None);
        session.Negotiation.ReceivedWill((int)Options.RemoteFlowControl, agree: true);

        bool sent = await session.SendLineflowModeAsync(true, new CancellationToken(canceled: true));

        Assert.Empty(stream.ByteWrites);
        Assert.False(sent);
    }

    [Fact]
    public async Task CreateAsync_ConnectedStreamAndPreCanceledToken_ThrowsCancellation()
    {
        using ScriptedStream stream = new();
        Assert.True(stream.Connected);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var client = await Client.CreateAsync(stream, Budget, new CancellationToken(canceled: true));
        });
    }

    [Fact]
    public async Task ReadExactlyAsync_ZeroCharacters_ReturnsEmptyWithoutConsumingInput()
    {
        using ScriptedStream stream = new("x");
        using var client = await Client.CreateAsync(stream, Budget);

        Assert.Empty(await client.ReadExactlyAsync(0, Budget));
        Assert.Equal("x", await client.ReadExactlyAsync(1, Budget));
    }

    [Fact]
    public async Task Start_StatusIntervalRejected_LeavesListenerStopped()
    {
        using TelnetServer server = new(0, new()
        {
            ListenAddress = IPAddress.Loopback,
            StatusInterval = TimeSpan.FromDays(60),
        });

        Assert.Throws<ArgumentOutOfRangeException>(server.Start);
        int port = server.Port;
        if (port != 0)
        {
            using TcpClient peer = new();
            using CancellationTokenSource cancellation = new(Budget);
            await peer.ConnectAsync(IPAddress.Loopback, port, cancellation.Token);
        }

        Assert.True(port == 0, $"A new loopback TCP connection succeeded on port {port} after Start threw.");
    }

    [Fact]
    public void GetBytes_Big5UnpairedSurrogateWithReplacement_EncodesFallback()
    {
        var encoding = Assert.IsAssignableFrom<Encoding>(TelnetEncodingProvider.Instance.GetEncoding(
            "big5bbs", new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback));

        Assert.Equal("A?B"u8.ToArray(), encoding.GetBytes("A\uD83DB"));
    }

    [Fact]
    public void GetBytes_Big5SliceStartingAtLowSurrogate_EncodesFallback()
    {
        var encoding = Assert.IsAssignableFrom<Encoding>(TelnetEncodingProvider.Instance.GetEncoding(
            "big5bbs", new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback));
        byte[] bytes = new byte[8];

        int written = encoding.GetBytes("🙂", 1, 1, bytes, 0);

        Assert.Equal("?"u8.ToArray(), bytes[..written]);
    }

    [Fact]
    public void GetBytes_Big5SliceEndingAtHighSurrogate_FallsBackWithinSlice()
    {
        Big5BbsEncoding encoding = new();
        byte[] bytes = new byte[8];

        var error = Assert.Throws<EncoderFallbackException>(() => encoding.GetBytes("🙂", 0, 1, bytes, 0));

        Assert.False(error.IsUnknownSurrogate());
        Assert.Equal('\uD83D', error.CharUnknown);
    }

    [Fact]
    public async Task RefreshWindowSizeAsync_ConcurrentCallsWithSameSize_EmitOneReport()
    {
        using var stream = A.Fake<IByteStream>();
        A.CallTo(() => stream.Connected).Returns(true);
        TaskCompletionSource writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<byte[]> frames = new();
        var writes = A.CallTo(() => stream.WriteAsync(
            A<byte[]>._, A<int>._, A<int>._, A<CancellationToken>._));
        writes.ReturnsLazily((byte[] buffer, int offset, int count, CancellationToken _) =>
        {
            frames.Enqueue(buffer.AsSpan(offset, count).ToArray());
            writeStarted.TrySetResult();
            return releaseWrite.Task;
        });
        using CancellationTokenSource cancellation = new(Budget);
        using var client = await Client.CreateAsync(stream, Budget);
        client.Negotiation.ReceivedDo((int)Options.WindowSize, agree: true);
        client.Settings.WindowWidth = 80;
        client.Settings.WindowHeight = 24;
        Task first = client.RefreshWindowSizeAsync(cancellation.Token);
        await writeStarted.Task.WaitAsync(cancellation.Token);
        Task second = client.RefreshWindowSizeAsync(cancellation.Token);
        releaseWrite.SetResult();

        await Task.WhenAll(first, second).WaitAsync(cancellation.Token);
        byte[] expected = [Wire.Iac, Wire.Sb, (byte)Options.WindowSize, 0, 80, 0, 24, Wire.Iac, Wire.Se];
        Assert.All(frames, frame => Assert.Equal(expected, frame));
        Assert.Single(frames);
    }

    [Fact]
    [Trait("CorrectnessReview", "Observation")]
    public async Task WriteAsync_Mccp2Active_CountsTelnetBytesBeforeCompression()
    {
        using ScriptedStream stream = new(Wire.Iac, Wire.Do, (int)Options.Mccp2);
        using ServerSession session = new(
            stream, new() { OfferMccp2 = true, RequestCharacterSet = false }, CancellationToken.None);
        byte[] start = [Wire.Iac, Wire.Sb, (byte)Options.Mccp2, Wire.Iac, Wire.Se];
        await LiveExchange.PumpSessionUntilAsync(
            session, () => stream.ByteWrites.Any(frame => frame.SequenceEqual(start)), Budget);
        Assert.Contains(stream.ByteWrites, frame => frame.SequenceEqual(start));
        long sentBefore = session.Context.CharsSent;
        int wireBefore = stream.ByteWrites.Sum(static frame => frame.Length);

        string payload = new('a', 300);
        await session.WriteAsync(payload, CancellationToken.None);

        int emitted = stream.ByteWrites.Sum(static frame => frame.Length) - wireBefore;
        Assert.InRange(emitted, 1, payload.Length - 1);
        Assert.Equal(payload.Length, session.Context.CharsSent - sentBefore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminatedReadAsync_TerminatorArrivesAfterDeadline_ThrowsTimeout(bool server)
    {
        using ScriptedStream stream = new();
        using TelnetSessionBase session = server
            ? new ServerSession(stream, new(), CancellationToken.None)
            : await Client.CreateAsync(stream, Budget);
        var wait = TimeSpan.FromMilliseconds(50);
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(5));
        Task<string> read = session switch
        {
            Client client => client.TerminatedReadAsync(">", wait, 2000, cancellation.Token),
            ServerSession serverSession => serverSession.TerminatedReadAsync(">", wait, 2000, cancellation.Token),
            _ => throw new InvalidOperationException(),
        };
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token);
        stream.Enqueue('>');

        string? result = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            result = await read.WaitAsync(cancellation.Token);
        });
        Assert.True(error is TimeoutException,
            $"Read returned \"{result}\" or raised {error?.GetType().Name ?? "no exception"}.");
    }
}
