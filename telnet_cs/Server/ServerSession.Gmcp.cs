namespace telnet_cs.Server;

using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Protocol;

public partial class ServerSession
{
    /// <summary>Raised on the read path for a GMCP message after the peer accepts the server's offer.</summary>
    public event Action<string, JsonNode?>? GmcpReceived;

    /// <summary>Whether the peer has agreed to the server's GMCP offer.</summary>
    public bool GmcpEnabled => Negotiation.IsEnabledByUs((int)Options.Gmcp);

    /// <summary>Offers server-side GMCP using WILL GMCP.</summary>
    public Task OfferGmcpAsync(CancellationToken cancellationToken = default)
        => OfferEnableAsync(Options.Gmcp, cancellationToken);

    /// <summary>Sends a GMCP package and optional JSON body on the serialized write path.</summary>
    /// <param name="body">UTF-8 package and optional JSON, without Telnet framing or IAC escaping.</param>
    /// <param name="cancellationToken">Cancels the wait or write.</param>
    /// <returns>True if sent. Returns false if GMCP is disabled or the session cannot send.</returns>
    public Task<bool> SendGmcpAsync(byte[] body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!GmcpEnabled)
        {
            return Task.FromResult(false);
        }

        // Snapshot the caller's bytes now, then recheck agreement under the
        // send gate in case DONT arrived while another write was in progress.
        var frame = EnvironmentProtocol.FrameSubnegotiation((int)Options.Gmcp, body);
        return SendFrameLockedAsync(() => GmcpEnabled ? frame : null, cancellationToken, Context.NoteWritten);
    }
}
