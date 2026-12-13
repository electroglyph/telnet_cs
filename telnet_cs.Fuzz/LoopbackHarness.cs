namespace telnet_cs.Fuzz;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using telnet_cs.Client;
using telnet_cs.Protocol;
using telnet_cs.Server;

/// <summary>Paired local endpoints. Input controls settings and data, never the destination.</summary>
internal static class LoopbackHarness
{
    public static async Task<(long Outbound, long Hash)> RunAsync(FuzzInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        int flags = input.Bytes.FirstOrDefault();
        bool tls = (flags & 1) != 0;
        bool sniff = (flags & 2) != 0;
        using var certificate = tls || sniff ? CreateCertificate() : null;
        var options = new TelnetServerOptions
        {
            ListenAddress = IPAddress.Loopback,
            ServerCertificate = certificate,
            TlsAutoDetect = sniff ? TimeSpan.FromMilliseconds(250) : Timeout.InfiniteTimeSpan,
            MaxConcurrentSessions = (flags & 4) == 0 ? 1 : 2,
            MaxConnectionsPerIp = 1,
            DisableAllNegotiation = (flags & 8) != 0,
            StatusInterval = null,
            RequestLinemode = (flags & 16) != 0,
            OfferMccp4 = tls,
            Log = static _ => { },
        };
        if ((flags & 32) != 0)
        {
            options.GetServerCertificate = () => certificate;
        }

        using TelnetServer server = new(0, options);
        server.Start();
        var settings = new TelnetClientOptions
        {
            UseTls = tls,
            TlsHost = "localhost",
            TlsValidationCallback = (_, peer, _, _) => peer is not null && peer.Equals(certificate),
            WindowWidth = flags * 257,
            WindowHeight = input.Bytes.Length,
            TerminalTypes = ["xterm", "ANSI", $"MTTS {flags}"],
            AcceptMccp4 = true,
        };
        var timeout = TimeSpan.FromSeconds(3);
        var accept = server.AcceptTcpAsync(cancellationToken);
        using var client = await Client.ConnectAsync("127.0.0.1", server.Port, settings, cancellationToken, timeout).ConfigureAwait(false);
        client.MillisecondReadDelay = 1;
        string data = Convert.ToHexString(input.Bytes.AsSpan(0, Math.Min(input.Bytes.Length, 512)));
        await client.WriteAsync($"{data}!", cancellationToken).ConfigureAwait(false);
        using var pending = await accept.ConfigureAwait(false);
        var session = await server.NegotiateAsync(pending, cancellationToken).ConfigureAwait(false);
        session.MillisecondReadDelay = 1;
        if (session.IsTls != tls || await server.WaitForClientAsync(cancellationToken).ConfigureAwait(false) != session)
        {
            throw new InvalidDataException("Accept queue or TLS selection mismatch.");
        }

        string request = await session.TerminatedReadAsync("!", timeout, 1, cancellationToken).ConfigureAwait(false);
        await session.WriteWithEchoAsync($"{data}?", (flags & 64) != 0, cancellationToken).ConfigureAwait(false);
        string reply = await client.TerminatedReadAsync("?", timeout, 1, cancellationToken).ConfigureAwait(false);
        if (request != $"{data}!" || reply != $"{data}?" ||
            (tls && client.Negotiation.IsEnabledByPeer((int)Options.Mccp4)))
        {
            throw new InvalidDataException("Loopback exchange changed data or negotiated compression over TLS.");
        }

        if (!tls && (flags & 16) != 0)
        {
            await client.SendSynchAsync(cancellationToken).ConfigureAwait(false);
            if (await session.ReceiveUrgentAsync(cancellationToken).ConfigureAwait(false) != (byte)Commands.DataMark)
            {
                throw new InvalidDataException("Synch did not deliver an urgent data mark.");
            }
        }

        if ((flags & 128) != 0)
        {
            options.AcceptFilter = static _ => new(false, "busy");
        }

        using System.Net.Sockets.TcpClient second = new();
        await second.ConnectAsync(IPAddress.Loopback, server.Port, cancellationToken).ConfigureAwait(false);
        try
        {
            using var unexpected = await server.AcceptTcpAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException("Second connection bypassed admission policy.");
        }
        catch (ConnectionRefusedByFilterException) when (options.AcceptFilter is not null && server.RejectedFilterCount == 1)
        {
        }
        catch (SessionCapacityException) when (options.AcceptFilter is null && options.MaxConcurrentSessions == 1 && server.RejectedCapacityCount == 1)
        {
        }
        catch (PerIpCapacityException) when (options.AcceptFilter is null && options.MaxConcurrentSessions == 2 && server.RejectedPerIpCount == 1)
        {
        }

        server.Stop();
        return (session.Context.CharsSent, FuzzSignature.ForLongs(FuzzSignature.ForText(reply),
            tls ? 1 : 0, server.RejectedCapacityCount, server.RejectedPerIpCount, server.RejectedFilterCount));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create();
        var now = DateTimeOffset.UtcNow;
        return new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }
}
