namespace telnet_cs.Tests;

using FluentAssertions;
using telnet_cs.Client;
using telnet_cs.Protocol;
using telnet_cs.Server;
using Xunit;

public class Mccp4IntegrationTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mccp4_TwoWayCompression_StopAndRestartOneDirection(bool zstd)
    {
        var options = new TelnetServerOptions
        {
            OfferMccp4 = true,
            AcceptMccp4 = true,
            EnableMccp4Zstd = zstd,
            RequestCharacterSet = false,
        };
        var (client, session, guard) = await LiveExchange.CreatePairAsync(options, settings =>
        {
            settings.AcceptMccp4 = true;
            settings.OfferMccp4 = true;
        });
        using (guard)
        using (client)
        using (session)
        {
            await session.SendOpeningPresetAsync();
            await LiveExchange.PumpUntilAsync(client, session,
                () => session.Negotiation.IsEnabledByUs(88) && client.Negotiation.IsEnabledByUs(88), Budget);
            client.Negotiation.IsEnabledByUs(88).Should().BeTrue();
            session.Negotiation.IsEnabledByUs(88).Should().BeTrue();
            string message = new('x', 1000);
            await session.WriteAsync(message, CancellationToken.None);
            (await client.ReadAsync(Budget)).Should().Be(message);
            await client.WriteAsync("up", CancellationToken.None);
            (await session.ReadAsync(Budget)).Should().Be("up");
            await client.RequestDisableAsync(Options.Mccp4);
            await LiveExchange.PumpUntilAsync(client, session,
                () => client.Negotiation[88].Him == NegotiationState.SideState.No, Budget);
            session.Negotiation.IsEnabledByUs(88).Should().BeFalse();
            client.Negotiation.IsEnabledByUs(88).Should().BeTrue();
            await session.WriteAsync("plain", CancellationToken.None);
            (await client.ReadAsync(Budget)).Should().Be("plain");
            await session.OfferMccp4Async();
            await LiveExchange.PumpUntilAsync(client, session, () => session.Negotiation.IsEnabledByUs(88), Budget);
            session.Negotiation.IsEnabledByUs(88).Should().BeTrue();
            await session.WriteAsync("again", CancellationToken.None);
            await session.StopMccp4Async();
            await session.WriteAsync("!", CancellationToken.None);
            (await client.ReadAsync(Budget)).Should().Be("again!");
        }
    }

    [Fact]
    public async Task Mccp4_Refused_ServerFallsBackToConfiguredMccp2()
    {
        var (client, session, guard) = await LiveExchange.CreatePairAsync(new()
        {
            OfferMccp4 = true,
            OfferMccp2 = true,
            RequestCharacterSet = false,
        });
        using (guard)
        using (client)
        using (session)
        {
            await session.SendOpeningPresetAsync();
            await LiveExchange.PumpUntilAsync(client, session, () => session.Negotiation.IsEnabledByUs(86), Budget);
            session.Negotiation.WasRefusedByUs(88).Should().BeTrue();
            session.Negotiation.IsEnabledByUs(86).Should().BeTrue();
            await session.WriteAsync("legacy", CancellationToken.None);
            (await client.ReadAsync(Budget)).Should().Be("legacy");
        }
    }

    [Fact]
    public async Task ConnectAsync_ProactiveMccp4_CompressesClientOutputOverTcp()
    {
        using var guard = GlobalStateGuard.SkipProactive(false);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using TelnetServer server = new(0, new TelnetServerOptions
        {
            AcceptMccp4 = true,
            RequestTerminalType = false,
            RequestCharacterSet = false,
        });
        server.Start();
        var accepting = server.AcceptSessionAsync(deadline.Token);
        using var client = await Client.ConnectAsync("127.0.0.1", server.Port,
            new TelnetClientOptions { OfferMccp4 = true }, deadline.Token, Budget);
        using var session = await accepting;
        await LiveExchange.PumpUntilAsync(client, session, () => client.Negotiation.IsEnabledByUs(88), Budget);
        client.Negotiation.IsEnabledByUs(88).Should().BeTrue();
        session.Negotiation.IsEnabledByPeer(88).Should().BeTrue();
        await client.WriteAsync("client output", deadline.Token);
        await client.StopMccp4Async(deadline.Token);
        (await session.ReadAsync(Budget, deadline.Token)).Should().Be("client output");
    }

    [Fact]
    public async Task Mccp4_PeerSendsWontInsteadOfBegin_ReleasesDeferredLegacyOffer()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new()
        {
            AcceptMccp4 = true,
            OfferMccp2 = true,
            RequestCharacterSet = false,
        }, CancellationToken.None);
        stream.Enqueue(255, 251, 88);
        await LiveExchange.PumpSessionUntilAsync(session, () => session.Negotiation[0].Us == NegotiationState.SideState.WantYes, Budget);
        session.Negotiation[0].Us.Should().Be(NegotiationState.SideState.WantYes);
        session.Negotiation.IsEnabledByPeer(88).Should().BeTrue();
        session.Negotiation[86].Us.Should().Be(NegotiationState.SideState.No);
        stream.Enqueue(255, 252, 88);
        await LiveExchange.PumpSessionUntilAsync(session, () => session.Negotiation[86].Us == NegotiationState.SideState.WantYes, Budget);
        Wire.CountFrames([.. stream.ByteWrites.SelectMany(b => b)], 255, 251, 86).Should().Be(1);
    }
}
