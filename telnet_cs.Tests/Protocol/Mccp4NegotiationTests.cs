namespace telnet_cs.Tests;

using System.Text;
using FluentAssertions;
using telnet_cs.Client;
using telnet_cs.Protocol;
using telnet_cs.Server;
using Xunit;

public class Mccp4NegotiationTests
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(50);
    private static readonly byte[] Deflate = Convert.FromHexString("789ccb48cdc9c90700062c0215");
    private static readonly byte[] Zstd = Convert.FromHexString("28b52ffd200529000068656c6c6f");
    private static readonly byte[] Will = [255, 251, 88];
    private static readonly byte[] Wont = [255, 252, 88];

    private static void Feed(ScriptedStream stream, params ReadOnlySpan<byte> bytes) =>
        stream.Enqueue([.. bytes.ToArray().Select(b => (int)b)]);

    private static byte[] Begin(string name) => [255, 250, 88, 2, .. Encoding.ASCII.GetBytes(name), 255, 240];

    [Fact]
    public async Task CreateAsync_ExplicitOffer_UsesReceiverSettingsFromFirstRead()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None,
            [(Commands.Will, Options.Mccp4)], skipProactiveNegotiation: false);
        client.Settings.AcceptMccp4 = true;
        client.Settings.EnableMccp4Zstd = false;
        Feed(stream, Will);
        await client.ReadAsync(Slice);
        byte[] expected = [.. Will, 255, 253, 88, 255, 250, 88, 1, .. "deflate"u8, 255, 240];
        stream.ByteWrites.SelectMany(b => b).Should().Equal(expected);
    }

    [Fact]
    public async Task ReadAsync_SettingsChangedAfterAccept_HonorsCurrentListAndRefreshesNextOffer()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, Will);
        await client.ReadAsync(Slice);
        client.Settings.EnableMccp4Zstd = false;
        Feed(stream, [.. Begin("zstd"), .. Zstd, .. Wont, .. Will]);
        (await client.ReadAsync(Slice)).Should().Be("hello");
        byte[] expected = [255, 250, 88, 1, .. "deflate"u8, 255, 240];
        stream.ByteWrites.Last().Should().Equal(expected);
        client.Settings.EnableMccp4Zstd = true;
        Feed(stream, [.. Begin("zstd"), .. Zstd, .. Wont]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
    }

    [Fact]
    public async Task OfferMccp4Async_RefusalBeforeAdvancedPreset_DoesNotRepeatAutomaticOffer()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new()
        {
            OfferMccp4 = true,
            OfferMccp2 = true,
            RequestCharacterSet = false,
        }, CancellationToken.None);
        await session.OfferMccp4Async();
        stream.Enqueue(255, 254, 88, 255, 251, 24);
        await session.ReadAsync(Slice);
        byte[] wire = [.. stream.ByteWrites.SelectMany(b => b)];
        Wire.CountFrames(wire, Will).Should().Be(1);
        Wire.CountFrames(wire, 255, 251, 86).Should().Be(1);
    }

    [Fact]
    public async Task CreateAsync_Mccp4WithOriginalCompressOption_OnlyOffersMccp4()
    {
        using var guard = GlobalStateGuard.SkipProactive(true);
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice, CancellationToken.None,
            [(Commands.Will, Options.Mccp1), (Commands.Will, Options.Mccp4)], false);
        await client.RequestEnableAsync(Options.Mccp1);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(Will);
    }

    [Fact]
    public async Task OfferMccp4Async_OriginalCompressPending_RefusesCompetingOffers()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.OfferMccp4 = true;
        client.Settings.AcceptMccp4 = true;
        client.Negotiation.RequestEnable(85);
        await client.OfferMccp4Async();
        Feed(stream, Will);
        await client.ReadAsync(Slice);
        stream.ByteWrites.SelectMany(b => b).Should().Equal(255, 254, 88);
    }

    [Fact]
    public async Task ReadAsync_EverySplitAcrossTwoCodecSessions_PreservesBothBoundaries()
    {
        byte[] wire = [.. Will, .. Begin("deflate"), .. Deflate, .. Wont, 65,
            .. Will, .. Begin("zstd"), .. Zstd, .. Wont, 66];
        for (int split = 1; split < wire.Length; split++)
        {
            using ScriptedStream stream = new();
            using var client = await Client.CreateAsync(stream, Slice);
            client.MillisecondReadDelay = 0;
            client.Settings.AcceptMccp4 = true;
            Feed(stream, wire.AsSpan(0, split));
            string first = await client.ReadAsync(TimeSpan.Zero);
            Feed(stream, wire.AsSpan(split));
            string second = await client.ReadAsync(TimeSpan.Zero);
            $"{first}{second}".Should().Be("helloAhelloB", "the wire split after byte {0}", split);
            client.Negotiation.IsEnabledByPeer(88).Should().BeFalse();
        }
    }

    [Fact]
    public async Task ReadAsync_ZstdWindowAtAndAboveEightMiB_EnforcesExactLimit()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        // RFC 8878 window descriptors 0x68 and 0x69 specify 8 and 9 MiB.
        Feed(stream, [.. Will, .. Begin("zstd"), .. Convert.FromHexString("28b52ffd006829000068656c6c6f"), .. Wont]);
        (await client.ReadAsync(Slice)).Should().Be("hello");
        Feed(stream, [.. Will, .. Begin("zstd"), .. Convert.FromHexString("28b52ffd006929000068656c6c6f"), .. Wont]);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadAsync(Slice));
    }

    [Fact]
    public async Task RequestDisableAsync_BeginAlreadyInFlight_DecodesThroughFooterAndWont()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, Will);
        await client.ReadAsync(Slice);
        await client.RequestDisableAsync(Options.Mccp4);
        stream.ByteWrites.Last().Should().Equal(255, 254, 88);
        Feed(stream, [.. Begin("deflate"), .. Deflate, .. Wont, .. " plain"u8]);
        (await client.ReadAsync(Slice)).Should().Be("hello plain");
        client.Negotiation[88].Him.Should().Be(NegotiationState.SideState.No);
    }

    [Fact]
    public async Task ReadAsync_OversizedServerBegin_ClosesBeforeProcessingPlaintext()
    {
        using ScriptedStream stream = new();
        using ServerSession session = new(stream, new() { AcceptMccp4 = true }, CancellationToken.None);
        Feed(stream, [.. Will, 255, 250, 88, 2, .. new byte[4097], 255, 240, .. "tail"u8]);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadAsync(Slice));
        stream.Connected.Should().BeFalse();
        stream.Available.Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_WithdrawnReceiverPermission_DeclinesTheNextOffer()
    {
        using ScriptedStream stream = new();
        using var client = await Client.CreateAsync(stream, Slice);
        client.Settings.AcceptMccp4 = true;
        Feed(stream, Will);
        await client.ReadAsync(Slice);
        client.Settings.AcceptMccp4 = false;
        Feed(stream, [.. Begin("zstd"), .. Zstd, .. Wont, .. Will]);
        (await client.ReadAsync(Slice)).Should().Be("hello");
        stream.ByteWrites.Last().Should().Equal(255, 254, 88);
    }
}
