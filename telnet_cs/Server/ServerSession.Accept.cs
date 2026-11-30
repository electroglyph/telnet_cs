namespace telnet_cs.Server;

public partial class ServerSession
{
    // Accept-split state (see TelnetServer.AcceptTcpAsync): admission
    // stamps the owning server plus its reservation here, and
    // TelnetServer.NegotiateAsync claims it exactly once. Disposing an
    // unnegotiated session releases the reservation back to the server,
    // so an abandoned split accept never leaks capacity.
    private readonly Lock pendingAcceptLock = new();
    private TelnetServer? pendingServer;
    private PendingNegotiation? pendingNegotiation;
    private System.Action? releasePendingReservation;

    internal void SetPendingNegotiation(TelnetServer server, PendingNegotiation pending, System.Action release)
    {
        System.ArgumentNullException.ThrowIfNull(server);
        System.ArgumentNullException.ThrowIfNull(release);
        lock (pendingAcceptLock)
        {
            pendingServer = server;
            pendingNegotiation = pending;
            releasePendingReservation = release;
        }
    }

    internal bool TryClaimPendingNegotiation(TelnetServer server, out PendingNegotiation pending)
    {
        lock (pendingAcceptLock)
        {
            if (!ReferenceEquals(pendingServer, server) || pendingNegotiation is not { } state)
            {
                pending = default;
                return false;
            }

            pending = state;
            pendingServer = null;
            pendingNegotiation = null;
            releasePendingReservation = null;
            return true;
        }
    }

    private void ReleasePendingNegotiation()
    {
        Action? release;
        lock (pendingAcceptLock)
        {
            release = releasePendingReservation;
            pendingServer = null;
            pendingNegotiation = null;
            releasePendingReservation = null;
        }

        release?.Invoke();
    }
}
