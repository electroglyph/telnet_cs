namespace telnet_cs.Client;

using telnet_cs.IO;
using telnet_cs.Transport;

public abstract partial class TelnetSessionBase
{
    private Mccp4Stream? mccp4;

    // Each role already holds its write-view lock while selecting the stream.
    private protected IByteStream SelectCompressionStream(bool offer, bool accept, bool zstd, Action<int>? noteWritten = null)
    {
        if (mccp4 is null && !offer && !accept)
        {
            return ByteStream;
        }

        mccp4 ??= new(ByteStream, SessionNegotiation, noteWritten);
        mccp4.CanOffer = offer;
        mccp4.Accept = accept;
        mccp4.Zstd = zstd;
        return mccp4;
    }

    /// <summary>Offer or restart outbound MCCP4 when enabled in the session settings.</summary>
    public Task OfferMccp4Async(CancellationToken cancellationToken = default) =>
        WriteStream is Mccp4Stream stream && stream.CanOffer
            ? stream.OfferAsync(cancellationToken)
            : Task.CompletedTask;

    /// <summary>Finish outgoing MCCP4 and resume uncompressed Telnet without closing the connection.</summary>
    public Task StopMccp4Async(CancellationToken cancellationToken = default) =>
        WriteStream is Mccp4Stream stream
            ? stream.StopAsync(false, cancellationToken)
            : Task.CompletedTask;
}
