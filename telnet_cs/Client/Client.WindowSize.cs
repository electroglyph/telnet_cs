namespace telnet_cs.Client;

using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Protocol;

public partial class Client
{
    /// <summary>
    /// Re-sends the NAWS terminal size (bare <c>IAC SB NAWS … IAC SE</c>,
    /// RFC 1073 carries no IS verb inside NAWS) when it changed since the
    /// last report. Sends nothing unless we are the WILL-sender: a server
    /// <c>DON'T</c> after accept suppresses further updates (the RFC's anti-loop rule), as does a never-negotiated
    /// option. Change <see cref="TelnetClientOptions.WindowWidth"/>/
    /// <see cref="TelnetClientOptions.WindowHeight"/> before calling; a 0
    /// dimension is sent as-is (RFC 1073 "unspecified"). .NET exposes no
    /// console-resize event, so polling via this method is the detection
    /// mechanism.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the send.</param>
    /// <returns>An awaitable Task.</returns>
    public Task RefreshWindowSizeAsync(CancellationToken cancellationToken = default)
    {
        var size = NawsProtocol.GetEffectiveSize(Settings.WindowWidth, Settings.WindowHeight);
        return SendFrameLockedAsync(
            () =>
            {
                lock (nawsLock)
                {
                    return Negotiation.IsEnabledByUs((int)Options.WindowSize) && lastSentNaws != size
                        ? NawsProtocol.BuildSubnegotiation(size.Width, size.Height)
                        : null;
                }
            },
            cancellationToken,
            _ => RecordNawsSize(size.Width, size.Height));
    }

    private void RecordNawsSize(ushort width, ushort height)
    {
        lock (nawsLock)
        {
            lastSentNaws = (width, height);
        }
    }

    private readonly Lock nawsLock = new();
    private (ushort Width, ushort Height)? lastSentNaws;
}
