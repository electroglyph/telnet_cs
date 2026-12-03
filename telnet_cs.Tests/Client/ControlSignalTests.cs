namespace telnet_cs.Tests
{
    using System;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using FluentAssertions;
    using Xunit;
    using telnet_cs.Client;
    using telnet_cs.IO;
    using telnet_cs.Protocol;

    public class ControlSignalTests
    {
        private static async Task<Client> MakeClient(ScriptedStream stream)
        {
            return await Client.CreateAsync(stream, TimeSpan.FromSeconds(30), new CancellationToken());
        }

        private static async Task<(string Output, ScriptedStream Stream)> ReadWithStreamAsync(params int[] reads)
        {
            ScriptedStream stream = new(reads);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1);
            var output = await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
            return (output, stream);
        }

        public static TheoryData<Commands, byte> SendableCommands => new()
    {
      { Commands.NoOperation, 241 },
      { Commands.Break, 243 },
      { Commands.InterruptProcess, 244 },
      { Commands.AbortOutput, 245 },
      { Commands.AreYouThere, 246 },
      { Commands.EraseCharacter, 247 },
      { Commands.EraseLine, 248 },
      { Commands.GoAhead, 249 },
    };

        [Theory]
        [MemberData(nameof(SendableCommands))]
        public async Task SendCommand_WritesIacFramedPair(Commands command, byte code)
        {
            using ScriptedStream stream = new();
            using var sut = await MakeClient(stream);
            await sut.SendCommand(command);
            stream.ByteWrites.Should().ContainSingle(w => w.SequenceEqual(new byte[] { 255, code }));
        }

        public static TheoryData<Commands> RejectedCommands => new()
    {
      Commands.Do,
      Commands.Dont,
      Commands.Will,
      Commands.Wont,
      Commands.Subnegotiation,
      Commands.SubnegotiationEnd,
      Commands.InterpretAsCommand,
      Commands.DataMark, // DM travels out-of-band via SendSynchAsync, never in-band.
      (Commands)99,
    };

        [Theory]
        [MemberData(nameof(RejectedCommands))]
        public async Task SendCommand_RejectsNegotiationVerbs(Commands command)
        {
            using ScriptedStream stream = new();
            using var sut = await MakeClient(stream);
            var before = stream.ByteWrites.Count;
            Func<Task> act = () => sut.SendCommand(command);
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            stream.ByteWrites.Should().HaveCount(before);
        }

        [Fact]
        public async Task Ayt_ConsumedSilently()
        {
            // Decided: AYT earns no proof-alive bytes — answering would inject
            // peer-visible data outside any framing the caller controls.
            var (output, stream) = await ReadWithStreamAsync(255, 246);
            output.Should().BeEmpty();
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task ReadAsync_AytAnswerEnabled_WritesPrintableLine()
        {
            using ScriptedStream stream = new(65, 255, 246, 66);
            using ByteStreamHandler handler = new(stream) { AnswerAreYouThere = true };
            (await handler.ReadAsync(TimeSpan.FromMilliseconds(50))).Should().Be("AB");
            stream.ByteWrites.Should().ContainSingle().Which.Should().Equal("[yes]\r\n"u8.ToArray());
        }

        [Fact]
        public async Task Ao_IsConsumedSilently()
        {
            var (output, stream) = await ReadWithStreamAsync(255, 245);
            output.Should().BeEmpty();
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task Ec_LeavesBufferUntouched()
        {
            // Decided: EC is consumed without editing — the delivery buffer is
            // the application's byte record, not a terminal line.
            var (output, _) = await ReadWithStreamAsync(65, 66, 255, 247);
            output.Should().Be("AB");
        }

        [Fact]
        public async Task Ec_OnEmptyBuffer_IsNoop()
        {
            var (output, _) = await ReadWithStreamAsync(255, 247);
            output.Should().BeEmpty();
        }

        [Fact]
        public async Task El_LeavesBufferUntouched()
        {
            var (output, _) = await ReadWithStreamAsync(65, 66, 13, 10, 67, 68, 255, 248);
            output.Should().Be("AB\r\nCD");
        }

        [Fact]
        public async Task El_WithoutNewline_LeavesBufferUntouched()
        {
            var (output, _) = await ReadWithStreamAsync(65, 66, 255, 248);
            output.Should().Be("AB");
        }

        [Fact]
        public async Task El_OnEmptyBuffer_IsNoop()
        {
            var (output, _) = await ReadWithStreamAsync(255, 248);
            output.Should().BeEmpty();
        }

        private static async Task<string> ReadWithEncodingAsync(Encoding encoding, params int[] reads)
        {
            using ScriptedStream stream = new(reads);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1) { TextEncoding = encoding };
            return await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
        }

        [Fact]
        public async Task Ec_LeavesRawBytesUntouched()
        {
            // Decoded from rawBytes (not sb): with no editing, all three stand.
            (await ReadWithEncodingAsync(Encoding.Latin1, 65, 66, 67, 255, 247)).Should().Be("ABC");
        }

        [Fact]
        public async Task El_LeavesRawBytesUntouched()
        {
            (await ReadWithEncodingAsync(Encoding.Latin1, 65, 66, 13, 10, 67, 255, 248)).Should().Be("AB\r\nC");
        }

        [Fact]
        public async Task Brk_ConsumedSilently()
        {
            // Decided: out-of-band signals are consumed, never marker text.
            var (output, _) = await ReadWithStreamAsync(255, 243);
            output.Should().BeEmpty();
        }

        [Theory]
        [InlineData(241)] // NOP
        [InlineData(242)] // DM in normal mode stays a NOP
        public async Task SwallowedCommands_StaySilent(int verb)
        {
            var (output, stream) = await ReadWithStreamAsync(255, verb);
            output.Should().BeEmpty();
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task StraySe_IsDeliveredAsDataWithoutReply()
        {
            // Decided (conflict 16): a bare IAC SE with no open SB block
            // delivers 0xF0 as data (telnetlib3 parity), never a reply.
            var (output, stream) = await ReadWithStreamAsync(255, 240);
            output.Should().Be("ð");
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task GaUnsuppressed_RaisesNotification()
        {
            // RFC 858 §5: with SGA never negotiated, GA is the NVT turn-taking
            // signal — surfaced through the hook, never as data or wire replies.
            using ScriptedStream stream = new(255, 249);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1);
            var fired = 0;
            sut.GoAheadReceived = () => fired++;
            var output = await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
            output.Should().BeEmpty();
            fired.Should().Be(1);
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task GaUnsuppressed_SurfacesThroughClient()
        {
            using (GlobalStateGuard.SkipProactive(true))
            {
                using ScriptedStream stream = new(255, 249);
                using var sut = await MakeClient(stream);
                var fired = 0;
                sut.GoAheadReceived += (_, _) => fired++;
                (await sut.ReadAsync(TimeSpan.FromMilliseconds(100))).Should().BeEmpty();
                fired.Should().Be(1);
            }
        }

        [Fact]
        public async Task GaSuppressedWhenSgaAgreed_Silent()
        {
            // Peer WILL SGA (agreed): inbound GA is a NOP — silent, no event.
            using ScriptedStream stream = new(255, 251, 3, 255, 249);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1);
            var fired = 0;
            sut.GoAheadReceived = () => fired++;
            var output = await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
            output.Should().BeEmpty();
            fired.Should().Be(0);
            stream.ByteWrites.Should().ContainSingle().Which.Should().Equal(new byte[] { 255, 253, 3 });
        }

        [Fact]
        public async Task SendSynch_RequiresTcpStream()
        {
            using ScriptedStream stream = new();
            using var sut = await MakeClient(stream);
            Func<Task> act = () => sut.SendSynchAsync();
            await act.Should().ThrowAsync<NotSupportedException>();
        }
    }
}
