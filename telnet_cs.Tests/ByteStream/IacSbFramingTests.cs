namespace telnet_cs.Tests
{
    using System;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using FluentAssertions;
    using Xunit;
    using telnet_cs.IO;

    /// <summary>
    /// Byte-stream framing edge cases: split subnegotiation buffers, interrupted
    /// subnegotiation, and IAC handling in option positions, pinned against the
    /// telnetlib3 framing behavior.
    /// </summary>
    public class IacSbFramingTests
    {
        private static async Task<(string Output, byte[] Writes)> ReadScriptedAsync(params int[] reads)
        {
            using ScriptedStream stream = new(reads);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1);
            var output = await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
            return (output, stream.ByteWrites.SelectMany(w => w).ToArray());
        }

        [Fact]
        public async Task SplitEmptySbProbe_DiscardsWithoutPhantomData()
        {
            // Split empty SB across feed boundaries is discarded without phantom data.
            // Reference: stream_writer.py:767 (cmd persists while in
            // iac_mbs), :769-776 (IAC toggle + SB-escape path), :795-828
            // (SB kept across feed_byte calls; :808-816 discards
            // IAC SB IAC SE with an empty buffer), :1019-1021 (is_oob).
            // Repro (client writer, feed_byte one-by-one): feed
            // FF FA FF -> inband=b'' sent=b'' iac=True cmd=SB sb=b'';
            // then feed F0 41 -> inband=b'A' sent=b''. Total inband=b'A',
            // sent=b'' — the lone SE never becomes data.
            using ScriptedStream stream = new(255, 250, 255);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler sut = new(stream, cts, 1);
            (await sut.ReadAsync(TimeSpan.FromMilliseconds(50))).Should().BeEmpty();
            stream.Enqueue(240, 65);
            var second = await sut.ReadAsync(TimeSpan.FromMilliseconds(50));
            second.Should().Be("A");
            stream.ByteWrites.SelectMany(w => w).ToArray().Should().BeEmpty();
        }

        [Fact]
        public async Task InterruptedSb_DispatchesInnerNegotiationWithoutDataLeak()
        {
            // An SB interrupted by IAC dispatches the inner negotiation without leaking buffered data.
            // Reference: stream_writer.py:795-807 (warns "interrupted by
            // IAC", clears _sb_buffer), :847-888 (dispatches the inner
            // verb; :852-857 DO path + pending clear), :2096-2097
            // (DO SGA -> WILL).
            // Repro (both roles): feed FF FA 1F 41 42 FF FD 03 43
            // (IAC SB NAWS "AB" IAC DO SGA "C") -> inband=b'C' (0x43),
            // sent=FF FB 03. No "AB"/0x03 leak; inner DO answered WILL SGA.
            var (output, writes) = await ReadScriptedAsync(255, 250, 31, 65, 66, 255, 253, 3, 67);
            output.Should().Be("C");
            writes.Should().Equal(255, 251, 3);
        }

        [Fact]
        public async Task InterruptProcess_DoesNotTruncatePendingRead()
        {
            // IAC IP is consumed and logged without truncating the pending read.
            // Reference: stream_writer.py:1609-1611 (handle_ip only
            // log.debug — no send, no state change).
            // Repro (both roles): feed FF F4 41 42 (IAC IP "AB") ->
            // inband=b'AB' sent=b''. IP is consumed and logged; the
            // in-flight read keeps delivering.
            var (output, writes) = await ReadScriptedAsync(255, 244, 65, 66);
            output.Should().Be("AB");
            writes.Should().BeEmpty();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task ReadAsync_InterruptedOption_PreservesFollowingText(int split)
        {
            int[] wire = [255, 253, 255, 104, 105];
            using ScriptedStream stream = new(wire[..split]);
            using CancellationTokenSource cts = new();
            using ByteStreamHandler handler = new(stream, cts, 1);
            var first = await handler.ReadAsync(TimeSpan.FromMilliseconds(50));
            stream.Enqueue(wire[split..]);
            var second = await handler.ReadAsync(TimeSpan.FromMilliseconds(50));
            (first + second).Should().Be("hi");
            stream.ByteWrites.Should().BeEmpty();
        }

        [Fact]
        public async Task ReadAsync_InterruptedNestedOption_DispatchesNewVerb()
        {
            var (output, writes) = await ReadScriptedAsync(255, 250, 24, 1, 255, 253, 255, 251, 104);
            output.Should().BeEmpty();
            writes.Should().Equal(255, 254, 104);
        }
    }
}
