namespace telnet_cs.Server;

using telnet_cs.IO;
using telnet_cs.Protocol;
using telnet_cs.Transport;

/// <summary>
/// Server-role subnegotiation requesters for TSPEED, XDISPLOC, ENVIRON, NEW_ENVIRON, CHARSET, SEND-LOCATION and LINEFLOW-MODE, plus the per-option completion predicates. Split from <see cref="ServerSession"/> collectors; wire behavior is unchanged.
/// </summary>
public partial class ServerSession
{
    /// <summary>
    /// Requests the peer's terminal speed (RFC 1079). If the automatic
    /// probe is pending, this call waits for its reply. If this call
    /// sends first, it also satisfies the automatic probe.
    /// </summary>
    /// <returns>
    /// The normalized <c>"&lt;tx&gt;,&lt;rx&gt;"</c> pair, which may be a
    /// stored answer, or <see langword="null"/> if the peer has not agreed
    /// to TSPEED, another explicit call is waiting, the request times out,
    /// or the reply is malformed.
    /// </returns>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    public async Task<string?> RequestTerminalSpeedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.TerminalSpeed))
        {
            WriteLog("Cannot send SB TSPEED SEND without receipt of WILL TSPEED.");
            return null;
        }

        bool send;
        bool preStored;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                if (expectingTerminalSpeed)
                {
                    return null;
                }

                // Whichever path runs first supplies the initial SEND.
                send = !tspeedProbePending;
                tspeedProbeSent = true;
                preStored = clientTerminalSpeed is not null;
                if (!preStored)
                {
                    tspeedProbePending = false;
                    expectingTerminalSpeed = true;
                }
            }
        }

        if (send)
        {
            await SendSbAsync(Options.TerminalSpeed, [], cancellationToken).ConfigureAwait(false);
        }

        if (preStored)
        {
            lock (collectorLock)
            {
                return clientTerminalSpeed;
            }
        }

        await PollForResponseAsync(IsTerminalSpeedDone, timeout, cancellationToken).ConfigureAwait(false);
        lock (collectorLock)
        {
            expectingTerminalSpeed = false;
            return clientTerminalSpeed;
        }
    }

    /// <summary>
    /// Asks the peer for its X display location (RFC 1096: <c>SEND</c>, one
    /// <c>IS</c>). Returns the display string, or null on timeout, on a
    /// malformed answer, or when a previous request is still outstanding
    /// (single-active rule, like <see cref="RequestTerminalSpeedAsync"/>:
    /// overlapping calls share the in-flight SEND). Also feeds the
    /// effective-display recency rule (see
    /// <see cref="ClientEffectiveDisplay"/>).
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    public async Task<string?> RequestXDisplayAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.XDisplay))
        {
            WriteLog("Cannot send SB XDISPLOC SEND without receipt of WILL XDISPLOC.");
            return null;
        }

        bool preStored;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                if (expectingXDisplay)
                {
                    return null;
                }

                // See RequestTerminalSpeedAsync: a pre-stored answer is
                // returned after the SEND without waiting.
                preStored = clientXDisplay is not null;
                if (!preStored)
                {
                    clientXDisplay = null;
                    expectingXDisplay = true;
                }
            }
        }

        await SendSbAsync(Options.XDisplay, [], cancellationToken).ConfigureAwait(false);
        if (preStored)
        {
            lock (collectorLock)
            {
                return clientXDisplay;
            }
        }

        await PollForResponseAsync(IsXDisplayDone, timeout, cancellationToken).ConfigureAwait(false);
        lock (collectorLock)
        {
            expectingXDisplay = false;
            return clientXDisplay;
        }
    }

    /// <summary>
    /// Asks the peer for environment variables (RFC 1408: <c>SEND</c>, one
    /// <c>IS</c>). Later spontaneous INFO updates also land in
    /// <see cref="ClientEnvironment"/>. Returns the variables known when
    /// the answer arrives or the timeout elapses.
    /// Long payloads are split at complete entry boundaries, with up to
    /// <see cref="MaxEnvironBatchBytes"/> encoded entry bytes per frame.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="types">The SEND payload after the SEND byte. Use VAR or
    /// USERVAR followed by an optional escaped name. Null or empty requests
    /// the defaults.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <exception cref="ArgumentException">An entry exceeds the ENVIRON frame budget.</exception>
    public async Task<IReadOnlyDictionary<string, string>> RequestEnvironmentAsync(TimeSpan timeout, byte[]? types = null, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.OldEnvironment))
        {
            WriteLog("Cannot send SB OLD_ENVIRON SEND without receipt of WILL OLD_ENVIRON.");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var batches = BuildEnvironmentBatches(types);
        bool preSatisfied;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                // Answers the pump filed before this request started satisfy
                // it (like every other requester): SEND anyway, skip the wait.
                preSatisfied = clientEnvironment.Count is > 0;
                expectingEnvironment = true;
            }
        }

        try
        {
            foreach (byte[] batch in batches)
            {
                await SendSbAsync(Options.OldEnvironment, batch, cancellationToken).ConfigureAwait(false);
            }

            if (!preSatisfied)
            {
                await PollForResponseAsync(IsEnvironmentDone, timeout, cancellationToken).ConfigureAwait(false);
            }

            lock (collectorLock)
            {
                return new Dictionary<string, string>(clientEnvironment, StringComparer.Ordinal);
            }
        }
        finally
        {
            lock (collectorLock)
            {
                expectingEnvironment = false;
            }
        }
    }

    /// <summary>
    /// Asks the peer for environment variables in new form (RFC 1572:
    /// <c>SEND</c>, one <c>IS</c>). Later spontaneous INFO updates also
    /// land in <see cref="ClientNewEnvironment"/>. Returns the variables
    /// known when the answer arrives or the timeout elapses.
    /// Long type lists are split like <see cref="RequestEnvironmentAsync"/>.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="types">The SEND payload after the SEND byte. Use VAR or
    /// USERVAR followed by an optional escaped name. Null or empty requests
    /// the defaults.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <exception cref="ArgumentException">An entry exceeds the ENVIRON frame budget.</exception>
    public async Task<IReadOnlyDictionary<string, string>> RequestNewEnvironmentAsync(TimeSpan timeout, byte[]? types = null, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.NewEnvironment))
        {
            WriteLog("Cannot send SB NEW_ENVIRON SEND without receipt of WILL NEW_ENVIRON.");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var batches = BuildEnvironmentBatches(types);
        bool preSatisfied;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                preSatisfied = clientNewEnvironment.Count is > 0;
                expectingNewEnvironment = true;
            }
        }

        try
        {
            foreach (byte[] batch in batches)
            {
                await SendSbAsync(Options.NewEnvironment, batch, cancellationToken).ConfigureAwait(false);
            }

            if (!preSatisfied)
            {
                await PollForResponseAsync(IsNewEnvironmentDone, timeout, cancellationToken).ConfigureAwait(false);
            }

            lock (collectorLock)
            {
                return new Dictionary<string, string>(clientNewEnvironment, StringComparer.Ordinal);
            }
        }
        finally
        {
            lock (collectorLock)
            {
                expectingNewEnvironment = false;
            }
        }
    }

    // Option and SEND consume two bytes of the 240-byte SB payload budget.
    private const int MaxEnvironBatchBytes = 238;

    private static List<byte[]> BuildEnvironmentBatches(byte[]? types)
    {
        if (types is null or [])
        {
            return [[]];
        }

        List<byte[]> batches = [];
        int batchStart = 0;
        int batchSize = 0;
        int entryStart = 0;
        for (int index = 0; index <= types.Length; index++)
        {
            if (index < types.Length)
            {
                if (types[index] == EnvironmentProtocol.Esc && index + 1 < types.Length)
                {
                    index++;
                    continue;
                }

                if (index == 0 || types[index] is not (EnvironmentProtocol.Var or EnvironmentProtocol.UserVar))
                {
                    continue;
                }
            }

            ReadOnlySpan<byte> entry = types.AsSpan(entryStart, index - entryStart);
            int entrySize = entry.Length + entry.Count((byte)Commands.InterpretAsCommand);
            if (entrySize > MaxEnvironBatchBytes)
            {
                throw new ArgumentException("An ENVIRON SEND entry exceeds the frame budget.", nameof(types));
            }

            if (batchSize + entrySize > MaxEnvironBatchBytes)
            {
                batches.Add(types[batchStart..entryStart]);
                batchStart = entryStart;
                batchSize = 0;
            }

            batchSize += entrySize;
            entryStart = index;
        }

        batches.Add(types[batchStart..]);
        return batches;
    }

    /// <summary>
    /// Asks the peer for a character set (RFC 2066: <c>REQUEST</c>, one
    /// <c>ACCEPTED</c>/<c>REJECTED</c>). Returns the accepted name, or null
    /// on timeout or rejection.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    public async Task<string?> RequestCharsetAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.CharacterSet) &&
            !Negotiation.IsEnabledByUs((int)Options.CharacterSet))
        {
            WriteLog("Cannot send SB CHARSET REQUEST without CHARSET being active.");
            return null;
        }

        bool preStored;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                // An ACCEPTED the pump latched before this request started
                // satisfies it (still REQUEST, the peer answers again).
                preStored = clientCharset is not null;
                if (!preStored)
                {
                    clientCharset = null;
                    expectingCharset = true;
                }
            }
        }

        await SendFrameAsync((int)Options.CharacterSet, CharsetProtocol.BuildRequest(Settings.CharsetOffers), cancellationToken).ConfigureAwait(false);
        if (preStored)
        {
            lock (collectorLock)
            {
                return clientCharset;
            }
        }

        await PollForResponseAsync(IsCharsetDone, timeout, cancellationToken).ConfigureAwait(false);
        lock (collectorLock)
        {
            expectingCharset = false;
            return clientCharset;
        }
    }

    /// <summary>
    /// Asks the peer for its location (RFC 779: <c>DO SNDLOC</c>, one
    /// spontaneous SB). Returns the location string, or null on timeout.
    /// The peer volunteers the SB after WILL, so no SEND goes out here.
    /// </summary>
    /// <param name="timeout">The maximum time to wait for the answer.</param>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    public async Task<string?> RequestSendLocationAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        bool preStored;
        using (await AcquireWireForRequestAsync(cancellationToken).ConfigureAwait(false))
        {
            lock (collectorLock)
            {
                // A volunteered location the pump filed before this request
                // started satisfies it (still DO, the peer volunteers again).
                preStored = clientLocation is not null;
                if (!preStored)
                {
                    clientLocation = null;
                    expectingLocation = true;
                }
            }
        }

        await RequestEnableAsync(Options.SendLocation, cancellationToken).ConfigureAwait(false);
        if (preStored)
        {
            lock (collectorLock)
            {
                return clientLocation;
            }
        }

        await PollForResponseAsync(IsLocationDone, timeout, cancellationToken).ConfigureAwait(false);
        lock (collectorLock)
        {
            expectingLocation = false;
            return clientLocation;
        }
    }

    /// <summary>
    /// Sends the LFLOW restart mode (RFC 1372) as a server: RESTART_ANY
    /// when <paramref name="restartOnAny"/> is true, else RESTART_XON.
    /// Returns <c>false</c> (sending nothing) unless the peer enabled
    /// LFLOW (WILL) first, mirroring the reference server-only guard.
    /// </summary>
    /// <param name="restartOnAny">Whether any character restarts output.</param>
    /// <param name="cancellationToken">A token to cancel the send.</param>
    public async Task<bool> SendLineflowModeAsync(bool restartOnAny, CancellationToken cancellationToken = default)
    {
        if (!Negotiation.IsEnabledByPeer((int)Options.RemoteFlowControl))
        {
            WriteLog("Cannot send LFLOW without receipt of WILL LFLOW.");
            return false;
        }

        var mode = restartOnAny ? LineflowProtocol.RestartAny : LineflowProtocol.RestartXon;
        return await SendFrameAsync((int)Options.RemoteFlowControl, [mode], cancellationToken).ConfigureAwait(false);
    }

    private bool IsTerminalTypeDone()
    {
        lock (collectorLock)
        {
            return !expectingTerminalType;
        }
    }

    private bool IsTerminalSpeedDone()
    {
        lock (collectorLock)
        {
            return !expectingTerminalSpeed;
        }
    }

    private bool IsEnvironmentDone()
    {
        lock (collectorLock)
        {
            return !expectingEnvironment;
        }
    }

    private bool IsNewEnvironmentDone()
    {
        lock (collectorLock)
        {
            return !expectingNewEnvironment;
        }
    }

    private bool IsCharsetDone()
    {
        lock (collectorLock)
        {
            return !expectingCharset;
        }
    }

    private bool IsLocationDone()
    {
        lock (collectorLock)
        {
            return !expectingLocation;
        }
    }

    private bool IsXDisplayDone()
    {
        lock (collectorLock)
        {
            return !expectingXDisplay;
        }
    }
}
