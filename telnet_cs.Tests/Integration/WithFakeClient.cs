namespace telnet_cs.Tests
{
    using System;
    using System.Diagnostics;
    using System.Diagnostics.CodeAnalysis;
    using System.Threading;
    using System.Threading.Tasks;
    using FakeItEasy;
    using FluentAssertions;
    using Xunit;
    using telnet_cs.Client;
    using telnet_cs.IO;
    using telnet_cs.Transport;

    [ExcludeFromCodeCoverage]
    public class WithFakeClient
    {
        [Fact]
        public async Task TerminatedReadAsync_SilentStream_WaitsFullTimeout()
        {
            var timeout = new TimeSpan(0, 0, 6);
            var millisecondTolerance = 750;
            var byteStream = A.Fake<IByteStream>();
            A.CallTo(() => byteStream.Connected).Returns(true);

            using (var sut = await Client.CreateAsync(byteStream, new TimeSpan(0, 0, 0, 0, 1), default))
            {
                var start = DateTime.Now;
                sut.MillisecondReadDelay = 1;
                Func<Task> act = () => sut.TerminatedReadAsync(".", timeout, 1);
                await act.Should().ThrowAsync<TimeoutException>();
                DateTime.Now.Subtract(start).Should().BeCloseTo(timeout.Add(TimeSpan.FromMilliseconds(millisecondTolerance)), TimeSpan.FromMilliseconds(millisecondTolerance));
            }
        }

        [Fact]
        public async Task TerminatedReadAsync_DelayedByteBeforeDeadline_ReturnsTerminator()
        {
            var responseDelay = TimeSpan.FromMilliseconds(100);
            var hasResponded = false;
            Stopwatch stopwatch = new();
            var byteStream = A.Fake<IByteStream>();
            A.CallTo(() => byteStream.Connected).Returns(true);
            A.CallTo(() => byteStream.Available).ReturnsLazily(() =>
                !hasResponded && stopwatch.Elapsed >= responseDelay ? 1 : 0);
            A.CallTo(() => byteStream.ReadByte()).ReturnsLazily(() =>
            {
                if (hasResponded || stopwatch.Elapsed < responseDelay)
                {
                    return -1;
                }

                hasResponded = true;
                return '.';
            });

            using var client = await Client.CreateAsync(byteStream, TimeSpan.FromSeconds(2));
            stopwatch.Start();

            string result = await client.TerminatedReadAsync(".", TimeSpan.FromSeconds(2), 500);

            Assert.Equal(".", result);
            Assert.True(stopwatch.Elapsed >= responseDelay);
        }

        [Fact]
        public async Task ReadAsync_CancelledToken_ReturnsPromptly()
        {
            var byteStream = A.Fake<IByteStream>();
            A.CallTo(() => byteStream.Connected).Returns(true);
            using (var cancellationToken = new CancellationTokenSource())
            {
                Stopwatch stopwatch = new();
                using (var sut = await Client.CreateAsync(byteStream, new TimeSpan(0, 0, 0, 0, 1), default))
                {
                    cancellationToken.CancelAfter(100);
                    await sut.ReadAsync(TimeSpan.FromMilliseconds(1000));

                    stopwatch.ElapsedMilliseconds.Should().BeLessThan(500);
                }
            }

            var socket = A.Fake<ISocket>();
            using (var networkStream = A.Fake<INetworkStream>())
            {
                A.CallTo(() => socket.GetStream()).Returns(networkStream);
                A.CallTo(() => socket.Connected).Returns(true);
                A.CallTo(() => socket.Available).Returns(1);
                using (TcpByteStream tcpByteStream = new(socket))
                {
                    A.CallTo(() => networkStream.ReadByte()).Returns(142);
                    tcpByteStream.Connected.Should().BeTrue();
                    using (var cancellationToken = new CancellationTokenSource())
                    {
                        Stopwatch stopwatch = new();
                        using (ByteStreamHandler sut = new(tcpByteStream, cancellationToken))
                        {

                            cancellationToken.CancelAfter(100);
                            await sut.ReadAsync(TimeSpan.FromMilliseconds(1000));

                            stopwatch.ElapsedMilliseconds.Should().BeLessThan(500);
                        }
                    }
                }
            }
        }
    }
}
