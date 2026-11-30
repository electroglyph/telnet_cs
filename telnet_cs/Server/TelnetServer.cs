namespace telnet_cs.Server;

using System;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using telnet_cs.Transport;

/// <summary>
/// Listens for inbound Telnet connections and accepts them as
/// <see cref="ServerSession"/> instances. All protocol behavior lives in
/// the session; this class owns only the listen socket lifecycle.
/// </summary>
public sealed partial class TelnetServer : IDisposable
{
    private readonly System.Net.Sockets.TcpListener listener;
    private readonly TelnetServerOptions options;
    private readonly Lock statusLock = new();
    private readonly List<SessionRecord> sessions = [];
    private readonly HashSet<ServerSession> pendingSessions = [];
    private long listenerGeneration;
    private readonly System.Threading.Channels.Channel<ServerSession> newClients =
        System.Threading.Channels.Channel.CreateBounded<ServerSession>(
            new System.Threading.Channels.BoundedChannelOptions(1000)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite,
            });
    private System.Threading.Timer? statusTimer;
    private int boundPort;
    private bool disposed;
    private int reservations;
    private readonly Dictionary<string, int> reservationsPerIp = [with(StringComparer.Ordinal)];
    private long rejectedCapacity;
    private long rejectedPerIp;
    private long rejectedFilter;
    private long queueDropped;

    /// <summary>
    /// Initialises a new instance of the <see cref="TelnetServer"/> class
    /// with default <see cref="TelnetServerOptions"/>.
    /// </summary>
    /// <param name="port">The port to listen on. Use 0 for an OS-assigned
    /// (ephemeral) port, then read <see cref="Port"/> after <see cref="Start"/>.</param>
    public TelnetServer(int port)
      : this(port, new())
    {
    }

    /// <summary>
    /// Initialises a new instance of the <see cref="TelnetServer"/> class.
    /// </summary>
    /// <param name="port">The port to listen on. Use 0 for an OS-assigned
    /// (ephemeral) port, then read <see cref="Port"/> after <see cref="Start"/>.</param>
    /// <param name="options">The server settings. The reference is kept.
    /// Snapshotted options (for example <c>HandshakeTimeout</c>) apply to
    /// subsequently accepted sessions only; explicitly live options are
    /// read per-read. See <c>docs/server.md</c> for the per-option table.</param>
    public TelnetServer(int port, TelnetServerOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ListenAddress);
        this.options = options;
        listener = new System.Net.Sockets.TcpListener(options.ListenAddress, port);
    }

    /// <summary>
    /// Gets the server settings.
    /// </summary>
    public TelnetServerOptions Settings => options;

    /// <summary>
    /// Gets the bound port, or 0 when not listening. Valid once <see cref="Start"/>
    /// has run (this is how callers discover the OS-assigned port when
    /// constructed with 0); 0 before <see cref="Start"/> and again after
    /// <see cref="Stop"/> or <see cref="Dispose"/>.
    /// </summary>
    public int Port => boundPort;

    /// <summary>
    /// Gets the count of refused accepts due to
    /// <see cref="TelnetServerOptions.MaxConcurrentSessions"/>.
    /// </summary>
    public long RejectedCapacityCount => Interlocked.Read(ref rejectedCapacity);

    /// <summary>
    /// Gets the count of refused accepts due to
    /// <see cref="TelnetServerOptions.MaxConnectionsPerIp"/>.
    /// </summary>
    public long RejectedPerIpCount => Interlocked.Read(ref rejectedPerIp);

    /// <summary>
    /// Gets the count of refused accepts due to
    /// <see cref="TelnetServerOptions.AcceptFilter"/>.
    /// </summary>
    public long RejectedFilterCount => Interlocked.Read(ref rejectedFilter);

    /// <summary>
    /// Gets the count of dropped <c>WaitForClientAsync</c> notifications
    /// (bounded queue full under <c>DropWrite</c>).
    /// </summary>
    public long QueueDroppedCount => Interlocked.Read(ref queueDropped);

    /// <summary>
    /// Starts listening with <see cref="TelnetServerOptions.Backlog"/>.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Backlog);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxConcurrentSessions);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxConnectionsPerIp);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBufferedTextChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxTerminatedReadChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxReplLineLength);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxEnvironVars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxEnvironValueChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxEnvironKeyChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxTtypeChars);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxMudListItems);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxMudListBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxMudKeys);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDecompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDecompressionRatio);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxCompressedBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLoginAttempts, 1);
        lock (statusLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Timer? timer = null;
            if (statusTimer is null && options.StatusInterval is { } interval && interval > TimeSpan.Zero)
            {
                timer = new(_ => ReportStatus(), null, interval, interval);
            }

            try
            {
                listener.Start(options.Backlog);
                boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                statusTimer ??= timer;
            }
            catch
            {
                timer?.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Stops listening, closes accepted sessions, including sessions awaiting
    /// negotiation, and clears the bound port. <see cref="Start"/> re-arms
    /// the listener and status timer. Callers retain ownership of sessions.
    /// </summary>
    public void Stop() => StopListener(disposing: false);

    private void StopListener(bool disposing)
    {
        List<ServerSession> live;
        lock (statusLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = disposing;
            listenerGeneration++;
            statusTimer?.Dispose();
            statusTimer = null;
            boundPort = 0;
            listener.Stop();
            live = [.. pendingSessions];
            pendingSessions.Clear();
            foreach (var record in sessions)
            {
                if (record.Session.TryGetTarget(out var session))
                {
                    live.Add(session);
                }
            }

            sessions.Clear();
            if (disposing)
            {
                newClients.Writer.TryComplete();
            }
        }

#pragma warning disable CA1031 // A failed close must not prevent the remaining transports from closing.
        foreach (var session in live)
        {
            try
            {
                session.CloseForServerStop();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
#pragma warning restore CA1031 // Do not catch general exception types
    }

    /// <summary>
    /// Waits for the next accepted client (the reference
    /// <c>wait_for_client</c>): every <see cref="AcceptSessionAsync"/>
    /// enqueues its session on a bounded (1000, newest-dropped) queue
    /// that this drains in accept order (oldest-first FIFO).
    /// Queued notifications survive <see cref="Stop"/> and <see cref="Start"/>,
    /// so a notification can refer to a session that has since closed.
    /// Ownership: <see cref="AcceptSessionAsync"/> returns ownership and
    /// additionally offers a notification to this queue. An accept-loop
    /// that discards the return value and transfers ownership via this
    /// method loses the session when its notification is dropped, so the
    /// two patterns must not be mixed on one server. The accept-returned
    /// session stays connected even when its notification is dropped.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>The session from the next accept notification.</returns>
    public Task<ServerSession> WaitForClientAsync(CancellationToken cancellationToken = default)
    {
        return newClients.Reader.ReadAsync(cancellationToken).AsTask();
    }

    /// <summary>
    /// Accepts one inbound connection and wraps it in a
    /// <see cref="ServerSession"/> that owns its stream: disposing the
    /// session releases the accepted socket. The session emits the server
    /// opening preset (see <see cref="ServerSession.SendOpeningPresetAsync"/>)
    /// before this returns; a fully toggled-off preset sends nothing.
    /// Admission control (<c>MaxConcurrentSessions</c>,
    /// <c>MaxConnectionsPerIp</c>, <c>AcceptFilter</c>)
    /// runs before any
    /// TLS handshake or preset bytes: refused accepts dispose the socket
    /// with no bytes sent and throw <see cref="SessionCapacityException"/>,
    /// <see cref="PerIpCapacityException"/>, or
    /// <see cref="ConnectionRefusedByFilterException"/> (all deriving
    /// from <see cref="InvalidOperationException"/>).
    /// Throws <see cref="TimeoutException"/> when the TLS handshake or
    /// the opening preset exceeds <c>HandshakeTimeout</c> (logged as
    /// <c>handshake-timeout:</c>; the socket is disposed).
    /// Throws <see cref="InvalidOperationException"/> if the listener was
    /// never started.
    /// This is <see cref="AcceptTcpAsync"/> followed by
    /// <see cref="NegotiateAsync"/>; use the split path to inspect or
    /// configure the session between admission and the first preset byte.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the accept.</param>
    /// <returns>The accepted session.</returns>
    public async Task<ServerSession> AcceptSessionAsync(CancellationToken cancellationToken = default)
    {
        var session = await AcceptTcpAsync(cancellationToken).ConfigureAwait(false);
        return await NegotiateAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops listening and closes accepted sessions.
    /// </summary>
    public void Dispose() => StopListener(disposing: true);
}
