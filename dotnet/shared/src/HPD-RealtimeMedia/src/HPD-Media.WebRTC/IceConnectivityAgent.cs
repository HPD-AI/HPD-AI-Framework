#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Media.Stun;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

/// <summary>
/// Credentials, role, and tie-breaker shared by the connect-phase agent and the connected path.
/// The role can change once while connecting when a role conflict is resolved.
/// </summary>
internal sealed class IceAgentState
{
    private readonly object gate = new();
    private IceRole role;

    public IceAgentState(IceCredentials local, IceCredentials remote, IceRole role, ulong tieBreaker)
    {
        Local = local;
        Remote = remote;
        this.role = role;
        TieBreaker = tieBreaker;
        LocalKey = IceStunMessage.CreateShortTermKey(local.Password);
        RemoteKey = IceStunMessage.CreateShortTermKey(remote.Password);
        InboundUsername = local.UsernameFragment + ":" + remote.UsernameFragment;
        OutboundUsername = remote.UsernameFragment + ":" + local.UsernameFragment;
    }

    public IceCredentials Local { get; }

    public IceCredentials Remote { get; }

    public byte[] LocalKey { get; }

    public byte[] RemoteKey { get; }

    public ulong TieBreaker { get; }

    /// <summary>Gets the USERNAME a valid inbound check carries: <c>localUfrag:remoteUfrag</c>.</summary>
    public string InboundUsername { get; }

    /// <summary>Gets the USERNAME outbound checks carry: <c>remoteUfrag:localUfrag</c>.</summary>
    public string OutboundUsername { get; }

    public IceRole Role
    {
        get
        {
            lock (gate)
            {
                return role;
            }
        }
    }

    /// <summary>Switches role if it is still <paramref name="from"/>; concurrent conflicts switch once.</summary>
    public void SwitchRoleFrom(IceRole from)
    {
        lock (gate)
        {
            if (role == from)
            {
                role = from == IceRole.Controlling ? IceRole.Controlled : IceRole.Controlling;
            }
        }
    }
}

internal enum IceInboundRequestOutcome
{
    /// <summary>The datagram was not a valid check for this agent and was not answered.</summary>
    Ignored = 0,

    /// <summary>A success response was written.</summary>
    Answered = 1,

    /// <summary>A 487 role-conflict error response was written.</summary>
    RoleConflict = 2
}

internal readonly struct IceInboundRequest
{
    public required IceInboundRequestOutcome Outcome { get; init; }

    public uint Priority { get; init; }

    public bool UseCandidate { get; init; }
}

/// <summary>
/// Answers ICE connectivity checks (RFC 8445 section 7.3): authenticates USERNAME,
/// MESSAGE-INTEGRITY, and FINGERPRINT, resolves role conflicts by tie-breaker, and signs the reply.
/// </summary>
internal static class IceStunResponder
{
    public static IceInboundRequest Handle(
        IceAgentState state,
        ReadOnlySpan<byte> packet,
        in IceStunMessageView message,
        IPEndPoint source,
        Span<byte> response,
        out int responseLength)
    {
        responseLength = 0;
        var ignored = new IceInboundRequest { Outcome = IceInboundRequestOutcome.Ignored };
        if (message.Class != StunMessageClass.Request ||
            message.Method != StunMessage.BindingMethod ||
            !message.HasFingerprint ||
            !string.Equals(message.Username, state.InboundUsername, StringComparison.Ordinal) ||
            !IceStunMessage.VerifyIntegrity(packet, message, state.LocalKey))
        {
            return ignored;
        }

        // RFC 8445 section 7.3.1.1: resolve a role conflict before answering.
        IceRole role = state.Role;
        if (role == IceRole.Controlling && message.IceControlling is { } theirControlling)
        {
            if (state.TieBreaker >= theirControlling)
            {
                return WriteRoleConflict(state, message, response, out responseLength) ? new IceInboundRequest
                {
                    Outcome = IceInboundRequestOutcome.RoleConflict
                } : ignored;
            }

            state.SwitchRoleFrom(IceRole.Controlling);
        }
        else if (role == IceRole.Controlled && message.IceControlled is { } theirControlled)
        {
            if (state.TieBreaker >= theirControlled)
            {
                state.SwitchRoleFrom(IceRole.Controlled);
            }
            else
            {
                return WriteRoleConflict(state, message, response, out responseLength) ? new IceInboundRequest
                {
                    Outcome = IceInboundRequestOutcome.RoleConflict
                } : ignored;
            }
        }

        if (!IceStunMessage.TryWriteBindingSuccessResponse(
                response,
                message.TransactionId,
                source,
                state.LocalKey,
                out responseLength))
        {
            return ignored;
        }

        return new IceInboundRequest
        {
            Outcome = IceInboundRequestOutcome.Answered,
            Priority = message.Priority ?? 0,
            UseCandidate = message.UseCandidate
        };
    }

    private static bool WriteRoleConflict(
        IceAgentState state,
        in IceStunMessageView message,
        Span<byte> response,
        out int responseLength)
    {
        return IceStunMessage.TryWriteBindingErrorResponse(
            response,
            message.TransactionId,
            IceStunMessage.RoleConflictErrorCode,
            "Role Conflict",
            state.LocalKey,
            out responseLength);
    }
}

internal sealed class IceConnectivityAgentOptions
{
    /// <summary>Gets a value indicating whether the agent sends checks. ICE-lite agents only answer.</summary>
    public required bool SendChecks { get; init; }

    public required TimeSpan CheckInterval { get; init; }

    public required TimeSpan PairTimeout { get; init; }

    public required TimeSpan ConnectTimeout { get; init; }

    /// <summary>
    /// Gets the path still in use while this agent runs (an ICE restart or reconnect). Datagrams from
    /// its remote endpoint that are not this agent's checks are handed to it as they arrive, so media
    /// and the old path's consent keep flowing on the previous pair until the new one is selected.
    /// </summary>
    public IceSelectedPairPath? Previous { get; init; }

    /// <summary>
    /// Gets the TURN relays in use: UDP relays on the agent's own socket, whose server traffic the agent reads from the
    /// socket, and TCP or TLS relays, each read from its own connection. Relay pairs reach each remote candidate through
    /// a ChannelData channel bound on the relay.
    /// </summary>
    public IReadOnlyList<TurnRelayAllocation> Relays { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether only relay pairs are formed: nothing direct is checked, answered, or learned, so
    /// peers only ever see relayed addresses. With no relay there is then no pair at all.
    /// </summary>
    public bool RelayOnly { get; init; }

    /// <summary>
    /// Gets a value indicating whether local gathering has completed. While it has not, relays still arrive through
    /// <see cref="IceConnectivityAgent.AddRelay"/>, so the run does not fail just because every pair so far has failed
    /// (RFC 8838 section 8).
    /// </summary>
    public bool LocalCandidatesComplete { get; init; } = true;

    /// <summary>
    /// Gets the handler of datagrams from the shared socket that come from no relay of this agent: STUN and TURN server
    /// responses to gathering that still runs, and the control traffic of relays allocated meanwhile.
    /// </summary>
    public ServerDatagramHandler? ServerDatagram { get; init; }

    /// <summary>
    /// Gets what ICE-TCP connections share (RFC 6544, active side), or null when ICE-TCP is off: remote <c>tcp passive</c>
    /// candidates are then paired, and a check on such a pair opens its TCP connection.
    /// </summary>
    public IceTcpContext? Tcp { get; init; }
}

internal sealed class IceAgentResult
{
    public required IceCandidate Selected { get; init; }

    /// <summary>Gets the relay of the selected pair, or null for a direct pair.</summary>
    public TurnRelayAllocation? Relay { get; init; }

    /// <summary>Gets the ChannelData channel of a relayed selection.</summary>
    public ushort Channel { get; init; }

    /// <summary>Gets the TCP connection of a selected ICE-TCP pair, now owned by the caller; null for UDP and relayed pairs.</summary>
    public IceTcpConnection? TcpConnection { get; init; }

    /// <summary>Gets DTLS or SRTP datagrams that arrived from the selected endpoint before selection.</summary>
    public required IReadOnlyList<byte[]> EarlyDatagrams { get; init; }

    /// <summary>
    /// Gets the time from a connectivity check's request to its success response on the selected pair, when the check was sent once, or null.
    /// A check that was retransmitted gives no sample, because its response may answer any of the transmissions (RFC 6298 section 3, Karn's rule).
    /// </summary>
    public TimeSpan? RoundTrip { get; init; }
}

/// <summary>
/// Runs ICE for one local socket until a pair is selected: answers authenticated checks, sends
/// paced checks with retransmission, learns peer-reflexive candidates, resolves role conflicts, and
/// nominates (controlling) or waits for nomination (controlled). With TURN relays it also checks relay
/// pairs, one per remote candidate and relay: each gets a ChannelData channel on its relay (binding it
/// installs the permission), checks and responses travel as ChannelData, and TURN control responses
/// are handed to their allocation. UDP relays share the agent's socket; TCP and TLS relays are read
/// from their own connections, and a relay whose connection is lost fails its pairs. With ICE-TCP (RFC 6544, active side)
/// each remote <c>tcp passive</c> candidate is a pair whose check opens a TCP connection (within the pair timeout), sends
/// one STUN request over it with RFC 4571 framing (no retransmission on a reliable transport, section 7.1), and keeps
/// reading it; a connection that closes fails its pair. Pairs rank direct UDP before ICE-TCP before relayed.
/// </summary>
internal sealed class IceConnectivityAgent
{
    /// <summary>The PRIORITY of a peer-reflexive candidate learned from our checks (RFC 8445 5.1.2.1).</summary>
    private const uint PeerReflexivePriority = (110u << 24) | (65535u << 8) | 255u;
    private const int MaxEarlyDatagrams = 32;
    private static readonly TimeSpan InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxRetransmissionTimeout = TimeSpan.FromMilliseconds(1600);

    /// <summary>
    /// How long a controlling agent holds a succeeded pair's nomination while a more preferred pair (direct before relayed,
    /// a UDP relay before TCP before TLS) is still being checked.
    /// </summary>
    private static readonly TimeSpan NominationGrace = TimeSpan.FromMilliseconds(500);
    private readonly Stopwatch runClock = new();
    private TimeSpan? firstSuccessAt;

    private readonly Socket socket;
    private readonly IceAgentState state;
    private readonly IceConnectivityAgentOptions options;
    private readonly Action<IcePathEventKind, string, IPEndPoint?> onPathEvent;
    private readonly Action<IceCandidate> onPeerReflexiveCandidate;
    private readonly object gate = new();
    private readonly Dictionary<PairKey, CandidatePair> pairs = new();
    private readonly Dictionary<(TurnRelayAllocation Relay, ushort Channel), CandidatePair> channelPairs = new();
    private readonly Queue<CandidatePair> triggered = new();
    private readonly Dictionary<StunTransactionId, PendingCheck> pending = new();
    private readonly List<(PairKey Source, byte[] Datagram)> earlyDatagrams = [];
    private readonly List<Task> checks = [];
    private readonly SemaphoreSlim wake = new(0);
    private readonly List<TurnRelayAllocation> relays;
    private readonly List<IceCandidate> remoteCandidates = [];
    private readonly List<(CandidatePair Pair, IceTcpConnection Connection)> tcpConnections = [];
    private TurnRelayAllocation[] socketRelays;
    private int peerReflexiveCount;
    private CancellationToken bindCancellation;
    private bool running;
    private volatile bool remoteCandidatesEnded;
    private volatile bool localCandidatesComplete;

    public IceConnectivityAgent(
        Socket socket,
        IceAgentState state,
        IceConnectivityAgentOptions options,
        IEnumerable<IceCandidate> remoteCandidates,
        Action<IcePathEventKind, string, IPEndPoint?> onPathEvent,
        Action<IceCandidate> onPeerReflexiveCandidate)
    {
        this.socket = socket;
        this.state = state;
        this.options = options;
        this.onPathEvent = onPathEvent;
        this.onPeerReflexiveCandidate = onPeerReflexiveCandidate;
        relays = [.. options.Relays];
        socketRelays = [.. relays.Where(static relay => !relay.Connection.IsReliable)];
        localCandidatesComplete = options.LocalCandidatesComplete;
        foreach (IceCandidate candidate in remoteCandidates)
        {
            AddRemoteCandidate(candidate);
        }
    }

    private enum PairState
    {
        Waiting,
        InProgress,
        Succeeded,
        Failed
    }

    private enum CheckOutcome
    {
        Succeeded,
        RoleConflict,
        Failed,
        TimedOut
    }

    /// <summary>Adds a trickled remote candidate to the checklist; safe while <see cref="RunAsync"/> runs.</summary>
    public void AddRemoteCandidate(IceCandidate candidate)
    {
        if (candidate.EndPoint is null || candidate.EndPoint.AddressFamily != socket.AddressFamily)
        {
            return;
        }

        if (candidate.IsTcp)
        {
            // RFC 6544 section 6.2: our active candidate pairs with a remote passive one only; relays carry UDP only.
            if (options.Tcp is null || options.RelayOnly || candidate.TcpType != IceTcpType.Passive)
            {
                return;
            }

            lock (gate)
            {
                var key = new PairKey(candidate.EndPoint, Relay: null, Tcp: true);
                pairs.TryAdd(key, new CandidatePair(candidate, relay: null, tcp: true));
            }

            _ = wake.Release();
            return;
        }

        lock (gate)
        {
            remoteCandidates.Add(candidate);
            if (!options.RelayOnly)
            {
                var direct = new PairKey(candidate.EndPoint, Relay: null);
                pairs.TryAdd(direct, new CandidatePair(candidate, relay: null));
            }

            foreach (TurnRelayAllocation relay in relays)
            {
                AddRelayPairLocked(candidate, relay);
            }
        }

        _ = wake.Release();
    }

    /// <summary>
    /// Adds a relay allocated while the agent runs (trickle ICE: gathering goes on during checks): it is paired with every
    /// remote candidate, its channels are bound, and a TCP or TLS relay's connection is read from now on. Safe while
    /// <see cref="RunAsync"/> runs; a relay added after the run is used by the next one.
    /// </summary>
    public void AddRelay(TurnRelayAllocation relay)
    {
        lock (gate)
        {
            if (relays.Contains(relay))
            {
                return;
            }

            relays.Add(relay);
            if (!relay.Connection.IsReliable)
            {
                Volatile.Write(ref socketRelays, [.. socketRelays, relay]);
            }
            else if (running)
            {
                checks.Add(ReceiveRelayStreamAsync(relay, bindCancellation));
            }

            foreach (IceCandidate candidate in remoteCandidates)
            {
                AddRelayPairLocked(candidate, relay);
            }
        }

        _ = wake.Release();
    }

    /// <summary>Records whether local gathering has completed; see <see cref="IceConnectivityAgentOptions.LocalCandidatesComplete"/>.</summary>
    public void SetLocalCandidatesComplete(bool complete)
    {
        localCandidatesComplete = complete;
        _ = wake.Release();
    }

    private void AddRelayPairLocked(IceCandidate candidate, TurnRelayAllocation relay)
    {
        var relayed = new PairKey(candidate.EndPoint!, relay);
        if (!pairs.TryGetValue(relayed, out CandidatePair? pair))
        {
            pair = new CandidatePair(candidate, relay);
            pairs[relayed] = pair;
            if (relay.IsExpired)
            {
                pair.State = PairState.Failed;
            }
        }

        if (running)
        {
            StartBindLocked(pair);
        }
    }

    /// <summary>Gets a value indicating whether the last run ended because every pair failed after end-of-candidates.</summary>
    public bool FailedAfterEndOfCandidates { get; private set; }

    /// <summary>
    /// Records that the remote side ended its candidates (RFC 8838); from then on the run ends as
    /// soon as every pair has failed. Safe while <see cref="RunAsync"/> runs.
    /// </summary>
    public void EndRemoteCandidates()
    {
        remoteCandidatesEnded = true;
        _ = wake.Release();
    }

    /// <summary>
    /// Runs until a pair is selected (result), or until it fails (null): the connect timeout passes,
    /// or the remote side has ended its candidates and every pair has failed.
    /// </summary>
    public async Task<IceAgentResult?> RunAsync(CancellationToken cancellationToken)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clock = Stopwatch.StartNew();
        runClock.Restart();
        Task receive = ReceiveLoopAsync(run.Token);
        var streamReceives = new List<Task>();
        if (options.Previous is { TcpConnection: { } previousTcp } previousPath)
        {
            // The selected pair is ICE-TCP: its connection is read here and handed to the path still in use.
            streamReceives.Add(ReceivePreviousTcpAsync(previousPath, previousTcp, run.Token));
        }

        CandidatePair? chosen = null;
        lock (gate)
        {
            foreach (TurnRelayAllocation relay in relays)
            {
                if (relay.Connection.IsReliable)
                {
                    streamReceives.Add(ReceiveRelayStreamAsync(relay, run.Token));
                }
            }

            // Channel binds need the receive loops: their responses arrive on the socket or the relay's connection.
            bindCancellation = run.Token;
            running = true;
            foreach (CandidatePair pair in pairs.Values)
            {
                if (pair.Relay is not null)
                {
                    StartBindLocked(pair);
                }
            }
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TrySelect(out CandidatePair? selected))
                {
                    chosen = selected;
                    return new IceAgentResult
                    {
                        Selected = selected!.Remote,
                        Relay = selected.Relay,
                        Channel = selected.Channel,
                        TcpConnection = selected.Tcp ? selected.Connection : null,
                        EarlyDatagrams = TakeEarlyDatagrams(selected.Key),
                        RoundTrip = selected.RoundTrip
                    };
                }

                if (clock.Elapsed >= options.ConnectTimeout || receive.IsCompleted)
                {
                    return null;
                }

                if (remoteCandidatesEnded && localCandidatesComplete && AllPairsFailed())
                {
                    FailedAfterEndOfCandidates = true;
                    return null;
                }

                if (options.SendChecks)
                {
                    StartNextCheck(run.Token);
                    StartNominationIfReady(run.Token);
                }

                _ = await wake.WaitAsync(options.CheckInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            run.Cancel();
            Task[] outstanding;
            lock (gate)
            {
                running = false;
                outstanding = [.. checks, receive, .. streamReceives];
            }

            try
            {
                await Task.WhenAll(outstanding).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await CloseTcpConnectionsAsync(chosen).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// RFC 6544 section 8: once ICE ends, every TCP connection it opened closes except the selected pair's, whose outcome
    /// is counted as selected; one the peer already closed counts as closed, and the others count as unused unless they
    /// already failed.
    /// </summary>
    private async Task CloseTcpConnectionsAsync(CandidatePair? selected)
    {
        (CandidatePair Pair, IceTcpConnection Connection)[] opened;
        lock (gate)
        {
            opened = [.. tcpConnections];
            tcpConnections.Clear();
        }

        IceTcpConnection? kept = selected is { Tcp: true } ? selected.Connection : null;
        foreach ((CandidatePair pair, IceTcpConnection connection) in opened)
        {
            if (ReferenceEquals(connection, kept))
            {
                continue;
            }

            if (connection.IsLost && !connection.ClosedLocally)
            {
                CountTcpClosed(pair, connection);
            }
            else
            {
                CountTcpOutcome(pair, IceTcpPairOutcome.Unused);
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }

        if (kept is not null && options.Tcp is { } tcp)
        {
            CountTcpOutcome(selected!, IceTcpPairOutcome.Selected);
            IceTcpLog.PairSelected(tcp.Logger, kept.LocalEndPoint, kept.RemoteEndPoint);
        }
    }

    /// <summary>
    /// Logs and counts, once, that the peer closed a TCP pair's connection while checking. The read loop, the failed check
    /// and the end of checking each may see the close first; only the first logs and counts it.
    /// </summary>
    private void CountTcpClosed(CandidatePair pair, IceTcpConnection connection)
    {
        lock (gate)
        {
            if (pair.OutcomeCounted)
            {
                return;
            }

            pair.OutcomeCounted = true;
        }

        IceTcpLog.ClosedWhileChecking(options.Tcp!.Logger, connection.RemoteEndPoint, connection.LossReason ?? "closed");
        options.Tcp.Count(IceTcpPairOutcome.Closed);
    }

    /// <summary>Counts a TCP pair's outcome once on <c>hpd.webrtc.ice_tcp.pairs</c>; later outcomes of the same check round are not counted.</summary>
    private void CountTcpOutcome(CandidatePair pair, string outcome)
    {
        lock (gate)
        {
            if (pair.OutcomeCounted)
            {
                return;
            }

            pair.OutcomeCounted = true;
        }

        options.Tcp?.Count(outcome);
    }

    /// <summary>
    /// RFC 8838 section 8: with the remote candidates ended, the checklist fails once every pair has
    /// failed. With no pair at all the run keeps waiting, since a peer-reflexive candidate can still
    /// arrive, for example from a peer whose mDNS candidates could not be resolved.
    /// </summary>
    private bool AllPairsFailed()
    {
        lock (gate)
        {
            if (pairs.Count == 0)
            {
                return false;
            }

            foreach (CandidatePair pair in pairs.Values)
            {
                if (pair.State != PairState.Failed)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private void StartNextCheck(CancellationToken cancellationToken)
    {
        CandidatePair? next = null;
        lock (gate)
        {
            while (triggered.TryDequeue(out CandidatePair? candidate))
            {
                if (candidate.State == PairState.Waiting && candidate.CanSend)
                {
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                foreach (CandidatePair pair in pairs.Values)
                {
                    if (pair.State == PairState.Waiting && pair.CanSend && Preferred(pair, next))
                    {
                        next = pair;
                    }
                }
            }

            if (next is null)
            {
                return;
            }

            next.State = PairState.InProgress;
            checks.Add(CheckPairAsync(next, nominate: false, cancellationToken));
        }

        onPathEvent(IcePathEventKind.CheckingStarted, "ICE candidate pair check started.", next.Remote.EndPoint);
    }

    private void StartNominationIfReady(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (state.Role != IceRole.Controlling)
            {
                return;
            }

            CandidatePair? best = null;
            foreach (CandidatePair pair in pairs.Values)
            {
                if (pair.Nominating)
                {
                    return;
                }

                if (pair.State == PairState.Succeeded && Preferred(pair, best))
                {
                    best = pair;
                }
            }

            if (best is null)
            {
                return;
            }

            // Regular nomination picks the best valid pair (RFC 8445 section 8.1.1): while a more preferred pair is still
            // in its checks, wait for it, for at most the grace after the first success.
            TimeSpan now = runClock.Elapsed;
            firstSuccessAt ??= now;
            if (now - firstSuccessAt.Value < NominationGrace)
            {
                foreach (CandidatePair pair in pairs.Values)
                {
                    if (pair.State is PairState.Waiting or PairState.InProgress &&
                        (pair.CanSend || (pair.Relay is not null && !pair.ChannelReady)) &&
                        Preferred(pair, best) &&
                        PreferenceDiffers(pair, best))
                    {
                        return;
                    }
                }
            }

            best.Nominating = true;
            checks.Add(CheckPairAsync(best, nominate: true, cancellationToken));
        }
    }

    private bool TrySelect(out CandidatePair? selected)
    {
        selected = null;
        lock (gate)
        {
            bool controlled = state.Role == IceRole.Controlled;
            foreach (CandidatePair pair in pairs.Values)
            {
                bool eligible = (controlled
                    ? pair.NominatedByRemote && (pair.State == PairState.Succeeded || !options.SendChecks)
                    : pair.NominationSucceeded) && !(pair.Tcp && pair.Connection is not { IsLost: false });
                if (eligible && Preferred(pair, selected))
                {
                    selected = pair;
                }
            }
        }

        if (selected is not null)
        {
            onPathEvent(IcePathEventKind.CandidatePairNominated, "ICE candidate pair nominated.", selected.Remote.EndPoint);
        }

        return selected is not null;
    }

    private async Task CheckPairAsync(CandidatePair pair, bool nominate, CancellationToken cancellationToken)
    {
        (CheckOutcome outcome, IceRole roleUsed) = await SendCheckAsync(pair, nominate, cancellationToken).ConfigureAwait(false);
        bool succeeded = false;
        lock (gate)
        {
            switch (outcome)
            {
                case CheckOutcome.Succeeded when nominate:
                    pair.NominationSucceeded = true;
                    break;
                case CheckOutcome.Succeeded:
                    pair.State = PairState.Succeeded;
                    succeeded = true;
                    break;
                case CheckOutcome.RoleConflict:
                    // RFC 8445 section 7.2.5.1: switch role and check the pair again.
                    state.SwitchRoleFrom(roleUsed);
                    pair.Nominating = false;
                    if (!nominate)
                    {
                        pair.State = PairState.Waiting;
                        triggered.Enqueue(pair);
                    }

                    break;
                default:
                    if (nominate)
                    {
                        pair.Nominating = false;
                    }
                    else
                    {
                        pair.State = PairState.Failed;
                    }

                    break;
            }
        }

        if (outcome is CheckOutcome.Failed or CheckOutcome.TimedOut && pair.Tcp && pair.Connection is { } connection)
        {
            if (!connection.IsLost)
            {
                // Connected, but the check went unanswered or was refused.
                CountTcpOutcome(pair, IceTcpPairOutcome.CheckFailed);
            }
            else if (!connection.ClosedLocally)
            {
                // The peer closed the connection before the check completed; its read loop may not have seen it yet.
                CountTcpClosed(pair, connection);
            }
        }

        if (succeeded)
        {
            onPathEvent(IcePathEventKind.CandidatePairSucceeded, "ICE candidate pair check succeeded.", pair.Remote.EndPoint);
        }

        _ = wake.Release();
    }

    private async Task<(CheckOutcome Outcome, IceRole RoleUsed)> SendCheckAsync(
        CandidatePair pair,
        bool nominate,
        CancellationToken cancellationToken)
    {
        IceRole role = state.Role;
        var clock = Stopwatch.StartNew();
        if (pair.Tcp)
        {
            // RFC 6544 section 7.1: the check opens the pair's connection, within the pair's time.
            try
            {
                if (await EnsureTcpConnectionAsync(pair, cancellationToken).ConfigureAwait(false) is null)
                {
                    return (CheckOutcome.Failed, role);
                }
            }
            catch (OperationCanceledException)
            {
                return (CheckOutcome.TimedOut, role);
            }
        }

        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        byte[] request = new byte[IceStunMessage.MaxMessageLength];
        if (!IceStunMessage.TryWriteBindingRequest(
                request,
                transactionId,
                new IceBindingRequest
                {
                    Username = state.OutboundUsername,
                    Priority = pair.Tcp ? IceTcpPriority.ActivePeerReflexive : PeerReflexivePriority,
                    Role = role,
                    TieBreaker = state.TieBreaker,
                    UseCandidate = nominate && role == IceRole.Controlling
                },
                state.RemoteKey,
                out int requestLength))
        {
            return (CheckOutcome.Failed, role);
        }

        var completion = new TaskCompletionSource<CheckOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            pending[transactionId] = new PendingCheck(pair.Key, completion);
        }

        try
        {
            // Over TCP the request is sent once: the transport is reliable (RFC 6544 section 7.1).
            TimeSpan retransmission = pair.Tcp ? options.PairTimeout : InitialRetransmissionTimeout;
            int transmissions = 0;
            long firstSentAt = 0;
            while (clock.Elapsed < options.PairTimeout)
            {
                if (transmissions++ == 0)
                {
                    firstSentAt = Stopwatch.GetTimestamp();
                }

                await SendToPairAsync(pair, request.AsMemory(0, requestLength), cancellationToken).ConfigureAwait(false);
                TimeSpan wait = Min(retransmission, options.PairTimeout - clock.Elapsed);
                if (wait > TimeSpan.Zero &&
                    await Task.WhenAny(completion.Task, Task.Delay(wait, cancellationToken)).ConfigureAwait(false) == completion.Task)
                {
                    CheckOutcome answered = await completion.Task.ConfigureAwait(false);
                    if (answered == CheckOutcome.Succeeded && transmissions == 1)
                    {
                        // Only a check that was sent once says how long the path takes (Karn's rule).
                        pair.RoundTrip = Stopwatch.GetElapsedTime(firstSentAt);
                    }

                    return (answered, role);
                }

                cancellationToken.ThrowIfCancellationRequested();
                retransmission = Min(retransmission * 2, MaxRetransmissionTimeout);
            }

            return (CheckOutcome.TimedOut, role);
        }
        catch (OperationCanceledException)
        {
            return (CheckOutcome.TimedOut, role);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            return (CheckOutcome.Failed, role);
        }
        finally
        {
            lock (gate)
            {
                pending.Remove(transactionId);
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        EndPoint any = new IPEndPoint(
            socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP port-unreachable surfaces as a reset on some platforms; keep receiving.
                continue;
            }

            if (result.RemoteEndPoint is not IPEndPoint source || result.ReceivedBytes == 0)
            {
                continue;
            }

            TurnRelayAllocation? relay = FindSocketRelay(source);
            if (relay is null && options.ServerDatagram is { } server && server(source, buffer.AsSpan(0, result.ReceivedBytes)))
            {
                // A STUN or TURN server's answer to gathering that still runs, or a relay this run does not use yet.
                continue;
            }

            IceSelectedPairPath? previous = options.Previous;
            bool fromPrevious = previous is { ReadsSocket: true } && previous.RemoteEndPoint.Equals(source);
            await ProcessAsync(buffer.AsMemory(0, result.ReceivedBytes), source, relay, viaTcp: null, fromPrevious, response, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads a TCP or TLS relay's connection while the agent runs: its server's control responses and ChannelData. When
    /// the connection is lost every pair through the relay fails.
    /// </summary>
    private async Task ReceiveRelayStreamAsync(TurnRelayAllocation relay, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        while (!cancellationToken.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await relay.Connection.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (received <= 0)
            {
                FailRelayPairs(relay);
                return;
            }

            IceSelectedPairPath? previous = options.Previous;
            bool fromPrevious = previous is not null && ReferenceEquals(previous.Stream, relay.Connection);
            await ProcessAsync(buffer.AsMemory(0, received), relay.ServerEndPoint, relay, viaTcp: null, fromPrevious, response, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens a TCP pair's connection once (a check that finds one open uses it; a lost one is replaced), within the pair
    /// timeout, and starts reading it. Returns null when it cannot be opened, which fails the check.
    /// </summary>
    private Task<IceTcpConnection?> EnsureTcpConnectionAsync(CandidatePair pair, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (pair.Connection is { IsLost: false } open)
            {
                return Task.FromResult<IceTcpConnection?>(open);
            }

            if (pair.Connecting is { IsCompleted: false } connecting)
            {
                return connecting;
            }

            Task<IceTcpConnection?> started = ConnectTcpAsync(pair, cancellationToken);
            pair.Connecting = started;
            return started;
        }
    }

    private async Task<IceTcpConnection?> ConnectTcpAsync(CandidatePair pair, CancellationToken cancellationToken)
    {
        IceTcpContext tcp = options.Tcp!;
        IPEndPoint remote = pair.Remote.EndPoint!;
        IceTcpConnection connection;
        using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connecting.CancelAfter(options.PairTimeout);
            try
            {
                connection = await IceTcpConnection.ConnectAsync(remote, tcp, connecting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TcpConnectFailed(pair, "no answer within " + options.PairTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s");
                return null;
            }
            catch (SocketException exception)
            {
                TcpConnectFailed(pair, exception.SocketErrorCode.ToString());
                return null;
            }
        }

        bool kept;
        lock (gate)
        {
            kept = running && !cancellationToken.IsCancellationRequested;
            if (kept)
            {
                pair.Connection = connection;
                tcpConnections.Add((pair, connection));
                checks.Add(ReceiveTcpAsync(pair, connection, bindCancellation));
            }
        }

        if (!kept)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        IceTcpLog.Connected(tcp.Logger, connection.LocalEndPoint, remote);
        return connection;
    }

    private void TcpConnectFailed(CandidatePair pair, string reason)
    {
        IceTcpLog.ConnectFailed(options.Tcp!.Logger, pair.Remote.EndPoint!, reason);
        CountTcpOutcome(pair, IceTcpPairOutcome.ConnectFailed);
    }

    /// <summary>Reads a TCP pair's connection while the agent runs; when it closes, the pair fails (RFC 6544 section 7.1).</summary>
    private async Task ReceiveTcpAsync(CandidatePair pair, IceTcpConnection connection, CancellationToken cancellationToken)
    {
        await Task.Yield();
        byte[] buffer = new byte[2048];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        while (!cancellationToken.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await connection.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (received <= 0)
            {
                FailTcpPair(pair, connection);
                return;
            }

            await ProcessAsync(buffer.AsMemory(0, received), connection.RemoteEndPoint, viaRelay: null, viaTcp: pair, fromPrevious: false, response, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A TCP pair's connection closed: the pair fails, as does a check waiting on it. A close by the peer is counted as
    /// <see cref="IceTcpPairOutcome.Closed"/> before the pair fails, so that checking cannot end first and count the pair as
    /// unused when it closes the connections it opened.
    /// </summary>
    private void FailTcpPair(CandidatePair pair, IceTcpConnection connection)
    {
        lock (gate)
        {
            if (!ReferenceEquals(pair.Connection, connection) || !running)
            {
                return;
            }
        }

        if (!connection.ClosedLocally)
        {
            CountTcpClosed(pair, connection);
        }

        lock (gate)
        {
            if (!ReferenceEquals(pair.Connection, connection) || !running)
            {
                return;
            }

            pair.State = PairState.Failed;
            pair.Nominating = false;
            foreach (PendingCheck check in pending.Values)
            {
                if (check.Pair.Equals(pair.Key))
                {
                    check.Completion.TrySetResult(CheckOutcome.Failed);
                }
            }
        }

        _ = wake.Release();
    }

    /// <summary>
    /// Reads the TCP connection of the path still in use (a restart while an ICE-TCP pair is selected) and hands it all:
    /// the new generation's checks run on new connections, and the old one carries the old pair's media and consent.
    /// </summary>
    internal static async Task ReceivePreviousTcpAsync(IceSelectedPairPath previous, IceTcpConnection connection, CancellationToken cancellationToken)
    {
        await Task.Yield();
        byte[] buffer = new byte[2048];
        while (true)
        {
            int received;
            try
            {
                received = await connection.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Thrown only once nothing is queued: what arrived before the run ended is still handed over, since the
                // path of the new pair never reads this connection.
                return;
            }

            if (received <= 0)
            {
                return;
            }

            previous.Feed(buffer.AsSpan(0, received).ToArray());
        }
    }

    /// <summary>Finds the UDP relay whose server sent a datagram to the agent's socket.</summary>
    private TurnRelayAllocation? FindSocketRelay(IPEndPoint source)
    {
        foreach (TurnRelayAllocation relay in Volatile.Read(ref socketRelays))
        {
            if (relay.ServerEndPoint.Equals(source))
            {
                return relay;
            }
        }

        return null;
    }

    private void FailRelayPairs(TurnRelayAllocation relay)
    {
        lock (gate)
        {
            foreach (CandidatePair pair in pairs.Values)
            {
                if (ReferenceEquals(pair.Relay, relay))
                {
                    pair.State = PairState.Failed;
                    pair.Nominating = false;
                }
            }
        }

        _ = wake.Release();
    }

    /// <summary>
    /// Handles one message: from a relay's server (<paramref name="viaRelay"/>) it is a TURN control response or ChannelData
    /// from a peer; otherwise it is a datagram from a peer to the socket. Checks and responses are handled; DTLS and SRTP
    /// that arrive before selection are kept; anything else for the path still in use is handed to it.
    /// </summary>
    private async ValueTask ProcessAsync(
        ReadOnlyMemory<byte> raw,
        IPEndPoint source,
        TurnRelayAllocation? viaRelay,
        CandidatePair? viaTcp,
        bool fromPrevious,
        byte[] response,
        CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> datagram = raw;
        IPEndPoint peer = source;
        TurnRelayAllocation? relayed = null;
        IceSelectedPairPath? previous = options.Previous;
        bool tcp = viaTcp is not null;
        if (tcp)
        {
            // A frame on one of this run's TCP connections: the connection is the pair.
        }
        else if (viaRelay is not null)
        {
            // RFC 7983 and RFC 8656 section 12: from the server, 0b01 in the top bits is ChannelData
            // from a peer; anything else is the server's own answer to a TURN request.
            if ((raw.Span[0] & 0xC0) != 0x40)
            {
                viaRelay.DeliverControl(raw.Span);
                return;
            }

            CandidatePair? channelPair = null;
            if (TurnChannelDataMessage.TryParse(raw.Span, out TurnChannelDataView view) == TurnChannelDataStatus.Success)
            {
                lock (gate)
                {
                    _ = channelPairs.TryGetValue((viaRelay, view.ChannelNumber), out channelPair);
                }
            }

            if (channelPair is null)
            {
                if (fromPrevious)
                {
                    previous!.Feed(raw.ToArray());
                }

                return;
            }

            // ChannelData carries a 4-byte header (channel number, length) before the payload.
            datagram = raw.Slice(4, view.Payload.Length);
            peer = channelPair.Remote.EndPoint!;
            relayed = viaRelay;
        }
        else if (options.RelayOnly)
        {
            // Relay-only: nothing that arrives directly is answered or learned from.
            if (fromPrevious)
            {
                previous!.Feed(raw.ToArray());
            }

            return;
        }

        if (IceStunMessage.TryParse(datagram.Span, out IceStunMessageView message))
        {
            bool handled = message.Class switch
            {
                StunMessageClass.Request =>
                    await HandleRequestAsync(datagram, message, peer, relayed, viaTcp, response, cancellationToken).ConfigureAwait(false),
                StunMessageClass.SuccessResponse or StunMessageClass.ErrorResponse =>
                    HandleResponse(datagram.Span, message, peer, relayed, tcp),
                _ => false
            };

            // Checks and responses under the previous credentials belong to the path still in use.
            if (!handled && fromPrevious)
            {
                previous!.Feed(raw.ToArray());
            }

            return;
        }

        if (fromPrevious)
        {
            previous!.Feed(raw.ToArray());
            return;
        }

        DatagramProtocolHint hint = DatagramProtocolClassifier.Classify(datagram.Span);
        if (hint is DatagramProtocolHint.Dtls or DatagramProtocolHint.SrtpOrSrtcp)
        {
            var key = new PairKey(peer, relayed, tcp);
            lock (gate)
            {
                if (pairs.ContainsKey(key) && earlyDatagrams.Count < MaxEarlyDatagrams)
                {
                    earlyDatagrams.Add((key, datagram.ToArray()));
                }
            }
        }
    }

    /// <returns>True when the request carried this agent's credentials.</returns>
    private async ValueTask<bool> HandleRequestAsync(
        ReadOnlyMemory<byte> datagram,
        IceStunMessageView message,
        IPEndPoint source,
        TurnRelayAllocation? relayed,
        CandidatePair? viaTcp,
        byte[] response,
        CancellationToken cancellationToken)
    {
        IceInboundRequest request = IceStunResponder.Handle(state, datagram.Span, message, source, response, out int responseLength);
        if (request.Outcome == IceInboundRequestOutcome.Ignored)
        {
            return false;
        }

        CandidatePair? pair = viaTcp;
        IceCandidate? learned = null;
        lock (gate)
        {
            if (pair is null && !pairs.TryGetValue(new PairKey(source, relayed), out pair))
            {
                if (relayed is not null)
                {
                    // A bound channel always has its pair; nothing to learn through the relay.
                    return true;
                }

                // RFC 8445 section 7.3.1.3: a valid check from an unknown address is a peer-reflexive candidate.
                peerReflexiveCount++;
                var candidate = new IceCandidate
                {
                    Foundation = "prflx" + peerReflexiveCount.ToString(CultureInfo.InvariantCulture),
                    ComponentId = 1,
                    Transport = "UDP",
                    Priority = request.Priority,
                    EndPoint = source,
                    CandidateType = IceCandidateType.PeerReflexive
                };
                pair = new CandidatePair(candidate, relay: null);
                pairs[pair.Key] = pair;
                learned = candidate;
            }
        }

        try
        {
            await SendToPairAsync(pair, response.AsMemory(0, responseLength), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            return true;
        }

        if (learned is { } peerReflexive)
        {
            onPeerReflexiveCandidate(peerReflexive);
        }

        if (request.Outcome == IceInboundRequestOutcome.Answered)
        {
            lock (gate)
            {
                if (request.UseCandidate && state.Role == IceRole.Controlled)
                {
                    pair.NominatedByRemote = true;
                }

                // RFC 8445 section 7.3.1.4: a valid check triggers our own check on the pair.
                if (options.SendChecks && pair.State is PairState.Waiting or PairState.Failed)
                {
                    pair.State = PairState.Waiting;
                    triggered.Enqueue(pair);
                }
            }
        }

        _ = wake.Release();
        return true;
    }

    /// <returns>True when the response answers one of this agent's checks.</returns>
    private bool HandleResponse(ReadOnlySpan<byte> datagram, in IceStunMessageView message, IPEndPoint source, TurnRelayAllocation? relayed, bool tcp)
    {
        PendingCheck check;
        lock (gate)
        {
            if (!pending.TryGetValue(message.TransactionId, out check))
            {
                return false;
            }
        }

        if (!message.HasFingerprint || !IceStunMessage.VerifyIntegrity(datagram, message, state.RemoteKey))
        {
            // Unauthenticated responses are ignored so a spoofed reply cannot complete the check.
            return true;
        }

        if (!check.Pair.Equals(new PairKey(source, relayed, tcp)))
        {
            // RFC 8445 section 7.2.5.2.1: a response from another address fails the check.
            check.Completion.TrySetResult(CheckOutcome.Failed);
            return true;
        }

        CheckOutcome outcome = message.Class == StunMessageClass.SuccessResponse
            ? CheckOutcome.Succeeded
            : message.ErrorCode == IceStunMessage.RoleConflictErrorCode
                ? CheckOutcome.RoleConflict
                : CheckOutcome.Failed;
        check.Completion.TrySetResult(outcome);
        return true;
    }

    private async ValueTask SendToPairAsync(CandidatePair pair, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (pair.Tcp)
        {
            if (pair.Connection is not { } connection || !connection.TrySend(payload.Span))
            {
                throw new IOException("The ICE-TCP connection of the pair is lost.");
            }

            return;
        }

        if (pair.Relay is not { } relay)
        {
            _ = await socket.SendToAsync(payload, SocketFlags.None, pair.Remote.EndPoint!, cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] framed = new byte[TurnChannelDataMessage.GetEncodedLength(payload.Length)];
        if (TurnChannelDataMessage.TryWrite(pair.Channel, payload.Span, framed, out int framedLength) == TurnChannelDataStatus.Success)
        {
            await relay.Connection.SendAsync(framed.AsMemory(0, framedLength), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Binds a channel to a relay pair's remote candidate; checks on the pair wait for it.</summary>
    private void StartBindLocked(CandidatePair pair)
    {
        if (pair.BindStarted)
        {
            return;
        }

        pair.BindStarted = true;
        checks.Add(BindAsync(pair, bindCancellation));
    }

    private async Task BindAsync(CandidatePair pair, CancellationToken cancellationToken)
    {
        TurnRelayAllocation allocation = pair.Relay!;
        IPEndPoint remote = pair.Remote.EndPoint!;
        bool bound;
        ushort channel = 0;
        try
        {
            // RFC 8656 section 12: a ChannelBind also installs the permission for the peer address.
            bound = allocation.TryGetChannelFor(remote, out channel) &&
                await allocation.BindChannelAsync(channel, remote, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (gate)
        {
            if (bound)
            {
                pair.Channel = channel;
                pair.ChannelReady = true;
                channelPairs[(allocation, channel)] = pair;
            }
            else
            {
                pair.State = PairState.Failed;
            }
        }

        _ = wake.Release();
    }

    /// <summary>
    /// Direct UDP pairs before ICE-TCP pairs, and those before relayed ones; among relayed ones the relay with the higher
    /// priority, so UDP relays before TCP and TCP before TLS; then higher remote priority (RFC 8445 section 5.1.2).
    /// </summary>
    private static bool Preferred(CandidatePair candidate, CandidatePair? current)
    {
        if (current is null)
        {
            return true;
        }

        if (candidate.Rank != current.Rank)
        {
            return candidate.Rank < current.Rank;
        }

        if (candidate.Relay is not null &&
            current.Relay is not null &&
            candidate.Relay.Candidate.Priority != current.Relay.Candidate.Priority)
        {
            return candidate.Relay.Candidate.Priority > current.Relay.Candidate.Priority;
        }

        return candidate.Remote.Priority > current.Remote.Priority;
    }

    /// <summary>Gets a value indicating whether two pairs differ in local preference: direct UDP, ICE-TCP or relayed, or the relay.</summary>
    private static bool PreferenceDiffers(CandidatePair left, CandidatePair right) =>
        left.Rank != right.Rank ||
        (left.Relay is not null && right.Relay is not null && left.Relay.Candidate.Priority != right.Relay.Candidate.Priority);

    private List<byte[]> TakeEarlyDatagrams(PairKey selected)
    {
        lock (gate)
        {
            List<byte[]> result = [];
            foreach ((PairKey source, byte[] datagram) in earlyDatagrams)
            {
                if (source.Equals(selected))
                {
                    result.Add(datagram);
                }
            }

            earlyDatagrams.Clear();
            return result;
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right)
    {
        return left < right ? left : right;
    }

    private readonly record struct PendingCheck(PairKey Pair, TaskCompletionSource<CheckOutcome> Completion);

    /// <summary>A pair is its remote candidate, the relay it goes through (null for direct), and whether it is ICE-TCP.</summary>
    private readonly record struct PairKey(IPEndPoint Remote, TurnRelayAllocation? Relay, bool Tcp = false);

    private sealed class CandidatePair(IceCandidate remote, TurnRelayAllocation? relay, bool tcp = false)
    {
        public IceCandidate Remote { get; } = remote;

        /// <summary>Gets the relay the pair goes through, or null for a direct pair.</summary>
        public TurnRelayAllocation? Relay { get; } = relay;

        /// <summary>Gets a value indicating whether the pair is ICE-TCP: our active candidate and a remote passive one.</summary>
        public bool Tcp { get; } = tcp;

        /// <summary>Gets the local preference class: 0 direct UDP, 1 ICE-TCP, 2 relayed.</summary>
        public int Rank => Relay is not null ? 2 : Tcp ? 1 : 0;

        public PairKey Key => new(Remote.EndPoint!, Relay, Tcp);

        /// <summary>Gets or sets the TCP connection of an ICE-TCP pair, once a check opened it.</summary>
        public IceTcpConnection? Connection { get; set; }

        /// <summary>Gets or sets the connect in progress of an ICE-TCP pair.</summary>
        public Task<IceTcpConnection?>? Connecting { get; set; }

        /// <summary>Gets or sets a value indicating whether the ICE-TCP outcome of this pair was counted.</summary>
        public bool OutcomeCounted { get; set; }

        /// <summary>Gets or sets the bound ChannelData channel of a relay pair.</summary>
        public ushort Channel { get; set; }

        public bool ChannelReady { get; set; }

        public bool BindStarted { get; set; }

        /// <summary>Gets a value indicating whether checks can be sent: direct pairs always, relay pairs once bound.</summary>
        public bool CanSend => Relay is null || ChannelReady;

        public PairState State { get; set; }

        /// <summary>Gets or sets the round trip of the latest check that was sent once and answered, or null.</summary>
        public TimeSpan? RoundTrip { get; set; }

        public bool NominatedByRemote { get; set; }

        public bool Nominating { get; set; }

        public bool NominationSucceeded { get; set; }
    }
}

internal sealed class IceConsentOptions
{
    /// <summary>Gets a value indicating whether the path sends consent checks. ICE-lite paths only answer.</summary>
    public required bool SendChecks { get; init; }

    public required TimeSpan KeepAliveInterval { get; init; }

    public required TimeSpan DegradedTimeout { get; init; }

    public required TimeSpan FailedTimeout { get; init; }

    /// <summary>
    /// Gets how often a check goes once an answer is missing, from half of <see cref="DegradedTimeout"/> after the last one, or null for
    /// <see cref="KeepAliveInterval"/>: a few lost checks then do not make the path late, and a path that was gone is found again soon.
    /// </summary>
    public TimeSpan? LateCheckInterval { get; init; }
}

/// <summary>
/// The selected ICE path: yields only non-STUN datagrams, answers authenticated checks from the
/// peer, first replays DTLS or SRTP datagrams that arrived before selection, and keeps consent
/// fresh (RFC 7675).
/// </summary>
/// <remarks>
/// <para>
/// A full agent sends a signed consent check every 0.8 to 1.2 times the keepalive interval;
/// consent is refreshed only by an authenticated response to one of those checks. An ICE-lite
/// path sends nothing and is refreshed by authenticated checks from the peer. Without fresh
/// consent for the degraded timeout the path reports <see cref="PathState.Degraded"/>; after the
/// failed timeout it reports <see cref="PathState.Failed"/>, stops sending (sends throw), and
/// completes pending and later receives.
/// </para>
/// <para>
/// Responses are seen as the path is read, so a consumer must keep receiving for consent to
/// stay fresh. Receive buffers must hold at least <see cref="IceStunMessage.MaxMessageLength"/>
/// bytes; a smaller buffer would truncate checks, which would then go unanswered.
/// </para>
/// </remarks>
internal sealed class IceControlledDatagramPath : IDatagramPath
{
    private const uint PeerReflexivePriority = (110u << 24) | (65535u << 8) | 255u;
    private const int OutstandingConsentChecks = 8;

    private readonly IDatagramPath inner;
    private readonly IceAgentState state;
    private readonly IceConsentOptions consent;
    private readonly Action<PathState, string>? onStateChanged;
    private readonly Queue<byte[]> earlyDatagrams;
    private readonly byte[] stunResponseScratch = new byte[IceStunMessage.MaxMessageLength];
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly WebRtcAsyncEventQueue<PathStateChange> stateChanges = new();
    private readonly CancellationTokenSource consentLost = new();
    private readonly CancellationTokenSource disposal = new();
    private readonly StunTransactionId[] outstanding = new StunTransactionId[OutstandingConsentChecks];
    private readonly long[] outstandingSentAt = new long[OutstandingConsentChecks];
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly LinkedCancellationCache linkedCancellation = new();
    private readonly Task consentLoop;
    private int outstandingNext;
    private long lastConsentTicks;
    private long smoothedRoundTripTicks;
    private Action<TimeSpan>? roundTripReported;
    private PathState pathState;
    private bool disposed;

    public IceControlledDatagramPath(
        IDatagramPath inner,
        IceAgentState state,
        IReadOnlyList<byte[]> earlyDatagrams,
        IceConsentOptions consent,
        Action<PathState, string>? onStateChanged = null,
        Task? transportLost = null,
        TimeSpan? initialRoundTrip = null)
    {
        this.inner = inner;
        this.state = state;
        this.consent = consent;
        this.onStateChanged = onStateChanged;
        this.earlyDatagrams = new Queue<byte[]>(earlyDatagrams);
        if (initialRoundTrip is { } first && first > TimeSpan.Zero)
        {
            smoothedRoundTripTicks = first.Ticks;
        }

        // Selection itself just proved consent.
        lastConsentTicks = clock.Elapsed.Ticks;
        pathState = PathState.Ready;
        stateChanges.Enqueue(new PathStateChange { State = PathState.Ready, At = DateTimeOffset.UtcNow, Reason = "ICE path selected." });
        consentLoop = RunConsentAsync(disposal.Token);
        if (transportLost is not null)
        {
            _ = WatchTransportAsync(transportLost);
        }
    }

    /// <summary>
    /// Gets the round trip of the selected pair, or null before one was measured. It starts from the connectivity check that selected the pair when
    /// that check was sent once, and follows the consent checks (RFC 7675) after it, smoothed as RFC 8083 section 4.3 smooths its round trip:
    /// 0.8 of the old value and 0.2 of the new sample. A consent check that was answered once gives one sample; a duplicate response gives none.
    /// </summary>
    public TimeSpan? RoundTrip
    {
        get
        {
            long ticks = Interlocked.Read(ref smoothedRoundTripTicks);
            return ticks > 0 ? TimeSpan.FromTicks(ticks) : null;
        }
    }

    /// <summary>
    /// Sets who hears each new round trip: the peer connection hands it to the RTP transport, which ranks it below the sender-report
    /// round trip (design section 3.8). It is called at once with the round trip the path has, then after each consent check.
    /// </summary>
    public void SetRoundTripListener(Action<TimeSpan>? listener)
    {
        Volatile.Write(ref roundTripReported, listener);
        if (listener is not null && RoundTrip is { } current)
        {
            listener(current);
        }
    }

    private void RecordRoundTrip(TimeSpan sample)
    {
        if (sample <= TimeSpan.Zero)
        {
            return;
        }

        long smoothed;
        lock (gate)
        {
            long previous = smoothedRoundTripTicks;
            smoothed = previous <= 0 ? sample.Ticks : (long)((0.8 * previous) + (0.2 * sample.Ticks));
            Interlocked.Exchange(ref smoothedRoundTripTicks, Math.Max(smoothed, 1));
        }

        Volatile.Read(ref roundTripReported)?.Invoke(TimeSpan.FromTicks(Math.Max(smoothed, 1)));
    }

    /// <summary>
    /// The pair's own connection (ICE-TCP) closed: nothing can reach the peer on this pair any more, so consent is lost at
    /// once, as if it had expired (RFC 6544 section 7.1 fails the pair; RFC 7675 section 5.1 stops sending).
    /// </summary>
    private async Task WatchTransportAsync(Task transportLost)
    {
        await transportLost.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
        }

        Transition(PathState.Failed, "The connection of the selected ICE-TCP pair is lost.");
        try
        {
            await consentLost.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State
    {
        get
        {
            lock (gate)
            {
                return pathState;
            }
        }
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return stateChanges.ReadAsync(cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        if (destination.Length < IceStunMessage.MaxMessageLength)
        {
            throw new ArgumentException(
                $"ICE path receive buffers must hold at least {IceStunMessage.MaxMessageLength} bytes so connectivity checks are not truncated.",
                nameof(destination));
        }

        if (consentLost.IsCancellationRequested)
        {
            return Completed();
        }

        if (earlyDatagrams.TryDequeue(out byte[]? early))
        {
            early.CopyTo(destination);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = early.Length,
                LocalEndPoint = inner.LocalEndPoint,
                RemoteEndPoint = inner.RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolClassifier.Classify(early)
            };
        }

        CancellationToken linkedToken = linkedCancellation.Link(cancellationToken, consentLost.Token);
        while (true)
        {
            DatagramReceiveResult result;
            try
            {
                result = await inner.ReceiveAsync(destination, linkedToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && consentLost.IsCancellationRequested)
            {
                return Completed();
            }

            if (!result.HasDatagram || result.Hint != DatagramProtocolHint.Stun || result.RemoteEndPoint is null)
            {
                return result;
            }

            ReadOnlyMemory<byte> packet = destination[..result.BytesWritten];
            if (!IceStunMessage.TryParse(packet.Span, out IceStunMessageView message))
            {
                continue;
            }

            if (message.Class == StunMessageClass.Request)
            {
                IceInboundRequest request = IceStunResponder.Handle(
                    state,
                    packet.Span,
                    message,
                    result.RemoteEndPoint,
                    stunResponseScratch,
                    out int responseLength);
                if (request.Outcome == IceInboundRequestOutcome.Ignored)
                {
                    continue;
                }

                await SendSerializedAsync(stunResponseScratch.AsMemory(0, responseLength), linkedToken).ConfigureAwait(false);
                if (!consent.SendChecks && request.Outcome == IceInboundRequestOutcome.Answered)
                {
                    RefreshConsent();
                }
            }
            else if (message.Class == StunMessageClass.SuccessResponse &&
                message.HasFingerprint &&
                IceStunMessage.VerifyIntegrity(packet.Span, message, state.RemoteKey) &&
                TryTakeOutstandingConsentCheck(message.TransactionId, out long sentAt))
            {
                // The response is the first for its check: a duplicate finds the slot empty and gives no second sample.
                RefreshConsent();
                RecordRoundTrip(Stopwatch.GetElapsedTime(sentAt));
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (consentLost.IsCancellationRequested)
        {
            // RFC 7675 section 5.1: stop sending once consent has expired.
            throw new InvalidOperationException("ICE consent expired; the path no longer sends.");
        }

        await SendSerializedAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        await disposal.CancelAsync().ConfigureAwait(false);
        try
        {
            await consentLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        Transition(PathState.Closed, "ICE path closed.");
        stateChanges.Complete();
        await inner.DisposeAsync().ConfigureAwait(false);
        consentLost.Dispose();
        disposal.Dispose();

        // The send gate stays undisposed (it never allocates a wait handle): a send that raced the disposal (an ICE restart
        // retiring the path) finishes or fails with the inner path's ObjectDisposedException, not with a failure to release
        // the gate after its datagram already went out.
    }

    private async Task RunConsentAsync(CancellationToken cancellationToken)
    {
        // From here on an answer is missing: a path in order has had one check at least answered since. Asked often then, a path that loses some of
        // everything is not taken for one that is gone.
        TimeSpan missing = consent.DegradedTimeout / 2;
        TimeSpan lastCheckAt = clock.Elapsed;
        TimeSpan nextCheckAt = lastCheckAt + Jittered(consent.KeepAliveInterval);
        byte[] request = new byte[IceStunMessage.MaxMessageLength];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Everything is done when it is due, not at a tick after it.
                TimeSpan lastConsent = TimeSpan.FromTicks(Interlocked.Read(ref lastConsentTicks));
                TimeSpan now = clock.Elapsed;
                TimeSpan due = lastConsent + (now - lastConsent < consent.DegradedTimeout ? consent.DegradedTimeout : consent.FailedTimeout);
                if (consent.SendChecks)
                {
                    due = nextCheckAt < due ? nextCheckAt : due;
                    if (consent.LateCheckInterval is not null && now - lastConsent < missing && lastConsent + missing < due)
                    {
                        due = lastConsent + missing;
                    }
                }

                TimeSpan wait = due - now;
                await Task.Delay(wait > TimeSpan.FromMilliseconds(1) ? wait : TimeSpan.FromMilliseconds(1), cancellationToken).ConfigureAwait(false);
                TimeSpan sinceConsent = clock.Elapsed - TimeSpan.FromTicks(Interlocked.Read(ref lastConsentTicks));
                if (sinceConsent >= consent.FailedTimeout)
                {
                    Transition(PathState.Failed, "ICE consent expired.");
                    await consentLost.CancelAsync().ConfigureAwait(false);
                    return;
                }

                if (sinceConsent >= consent.DegradedTimeout)
                {
                    Transition(PathState.Degraded, "ICE consent is late.");
                }

                if (!consent.SendChecks)
                {
                    continue;
                }

                TimeSpan? often = sinceConsent >= missing ? consent.LateCheckInterval : null;
                if (often is { } soon && lastCheckAt + soon < nextCheckAt)
                {
                    nextCheckAt = lastCheckAt + soon;
                }

                if (clock.Elapsed >= nextCheckAt)
                {
                    await SendConsentCheckAsync(request, cancellationToken).ConfigureAwait(false);
                    lastCheckAt = clock.Elapsed;
                    nextCheckAt = lastCheckAt + (often ?? Jittered(consent.KeepAliveInterval));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask SendConsentCheckAsync(byte[] request, CancellationToken cancellationToken)
    {
        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        if (!IceStunMessage.TryWriteBindingRequest(
                request,
                transactionId,
                new IceBindingRequest
                {
                    Username = state.OutboundUsername,
                    Priority = PeerReflexivePriority,
                    Role = state.Role,
                    TieBreaker = state.TieBreaker
                },
                state.RemoteKey,
                out int length))
        {
            return;
        }

        lock (gate)
        {
            outstanding[outstandingNext] = transactionId;
            outstandingSentAt[outstandingNext] = Stopwatch.GetTimestamp();
            outstandingNext = (outstandingNext + 1) % outstanding.Length;
        }

        try
        {
            // Consent checks are not retransmitted; the next scheduled check replaces a lost one.
            await SendSerializedAsync(request.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException)
        {
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendSerializedAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        // Wrapped paths such as TURN ChannelData reuse one send buffer, so sends must not overlap.
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await inner.SendAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>Finds a consent check by its transaction and takes it: a check is answered once, and was sent once (consent checks are not retransmitted).</summary>
    private bool TryTakeOutstandingConsentCheck(StunTransactionId transactionId, out long sentAt)
    {
        lock (gate)
        {
            for (int i = 0; i < outstanding.Length; i++)
            {
                if (outstanding[i] == transactionId && outstanding[i] != default)
                {
                    outstanding[i] = default;
                    sentAt = outstandingSentAt[i];
                    return true;
                }
            }

            sentAt = 0;
            return false;
        }
    }

    private void RefreshConsent()
    {
        Interlocked.Exchange(ref lastConsentTicks, clock.Elapsed.Ticks);
        Transition(PathState.Ready, "ICE consent refreshed.");
    }

    private void Transition(PathState next, string reason)
    {
        lock (gate)
        {
            // Failed is terminal except for Closed; Closed is terminal.
            if (pathState == next ||
                pathState == PathState.Closed ||
                (pathState == PathState.Failed && next != PathState.Closed))
            {
                return;
            }

            pathState = next;
        }

        stateChanges.Enqueue(new PathStateChange { State = next, At = DateTimeOffset.UtcNow, Reason = reason });
        onStateChanged?.Invoke(next, reason);
    }

    private DatagramReceiveResult Completed()
    {
        return new DatagramReceiveResult
        {
            HasDatagram = false,
            LocalEndPoint = inner.LocalEndPoint,
            RemoteEndPoint = inner.RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow
        };
    }

    private static TimeSpan Jittered(TimeSpan interval)
    {
        // RFC 7675 section 5.1: randomize the interval to 0.8 to 1.2 times its base value.
        return interval * (0.8 + (Random.Shared.NextDouble() * 0.4));
    }
}

/// <summary>
/// The raw path of one selected pair: to the peer on the shared ICE socket or on the pair's ICE-TCP connection, or to the
/// TURN server of the pair's relay (on the shared socket for UDP, on the relay's own connection for TCP and TLS). Normally it reads its source; while a
/// later ICE connect runs (a restart), that connect's agent reads the source and hands this path what belongs to it,
/// so the path's consumer keeps receiving media without pausing. Datagrams handed over but not yet read when the new
/// pair is selected are delivered by the new path before anything from the source.
/// </summary>
internal sealed class IceSelectedPairPath : IDatagramPath
{
    private readonly IDatagramPath inner;
    private readonly LinkedCancellationCache linkedCancellation = new();
    private readonly object gate = new();
    private readonly ServerDatagramHandler? serverDatagram;
    private IceSelectedPairPath? previous;
    private Channel<byte[]>? handedOver;
    private CancellationTokenSource modeChanged = new();
    private bool fed;

    /// <summary>Creates the path over <paramref name="inner"/>, which reads the source and is disposed with the path.</summary>
    /// <param name="inner">
    /// The raw path: a UDP path on the shared socket (accepting any source when <paramref name="serverDatagram"/> is set),
    /// or a path to a relay's server.
    /// </param>
    /// <param name="stream">The TCP or TLS relay connection <paramref name="inner"/> reads, or null when it reads the shared socket or an ICE-TCP connection.</param>
    /// <param name="tcpConnection">The ICE-TCP connection <paramref name="inner"/> reads (and owns), or null.</param>
    /// <param name="previous">The path this one replaces, whose handed-over datagrams come first.</param>
    /// <param name="serverDatagram">
    /// Takes datagrams from sources other than the remote endpoint (STUN and TURN servers answering gathering, other UDP
    /// relays' control traffic); whatever it does not take is dropped. Null when <paramref name="inner"/> drops them itself.
    /// </param>
    public IceSelectedPairPath(
        IDatagramPath inner,
        TurnServerTransport? stream,
        IceTcpConnection? tcpConnection,
        IceSelectedPairPath? previous,
        ServerDatagramHandler? serverDatagram)
    {
        this.inner = inner;
        Stream = stream;
        TcpConnection = tcpConnection;
        this.previous = previous;
        this.serverDatagram = serverDatagram;
    }

    /// <summary>Gets the TCP or TLS relay connection this path reads, or null.</summary>
    public TurnServerTransport? Stream { get; }

    /// <summary>Gets the ICE-TCP connection of the selected pair this path reads, or null.</summary>
    public IceTcpConnection? TcpConnection { get; }

    /// <summary>Gets a value indicating whether this path reads the shared ICE socket (a direct UDP pair or a UDP relay).</summary>
    public bool ReadsSocket => Stream is null && TcpConnection is null;

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadStateChangeAsync(cancellationToken);
    }

    /// <summary>Stops reading the source; an ICE agent now reads it and calls <see cref="Feed"/>.</summary>
    public void BeginHandOver()
    {
        CancellationTokenSource changed;
        lock (gate)
        {
            handedOver ??= Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleWriter = true });
            fed = true;
            changed = modeChanged;
            modeChanged = new CancellationTokenSource();
        }

        // Ends a read in progress so the agent is the only reader of the source.
        changed.Cancel();
        changed.Dispose();
    }

    /// <summary>Queues a datagram from this path's remote endpoint that the agent received.</summary>
    public void Feed(byte[] datagram)
    {
        _ = handedOver!.Writer.TryWrite(datagram);
    }

    /// <summary>The agent stopped without selecting a pair: read the source again after the queue.</summary>
    public void ResumeSocket()
    {
        CancellationTokenSource changed;
        lock (gate)
        {
            fed = false;
            changed = modeChanged;
            modeChanged = new CancellationTokenSource();
        }

        changed.Cancel();
        changed.Dispose();
    }

    /// <summary>A new pair was selected: this path never reads its source again.</summary>
    public void Retire()
    {
        _ = handedOver!.Writer.TryComplete();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref previous) is { } prior)
        {
            if (prior.TryTakeHandedOver(destination, out DatagramReceiveResult inherited))
            {
                return inherited;
            }

            if (prior.IsDrained)
            {
                Volatile.Write(ref previous, null);
            }
        }

        while (true)
        {
            if (TryTakeHandedOver(destination, out DatagramReceiveResult queued))
            {
                return queued;
            }

            Channel<byte[]>? queue;
            bool readQueue;
            CancellationToken changed;
            lock (gate)
            {
                queue = handedOver;
                readQueue = fed;
                changed = modeChanged.Token;
            }

            CancellationToken linkedToken = linkedCancellation.Link(cancellationToken, changed);
            try
            {
                if (readQueue)
                {
                    if (!await queue!.Reader.WaitToReadAsync(linkedToken).ConfigureAwait(false))
                    {
                        // Retired and drained.
                        return new DatagramReceiveResult
                        {
                            HasDatagram = false,
                            LocalEndPoint = LocalEndPoint,
                            RemoteEndPoint = RemoteEndPoint,
                            ReceivedAt = DateTimeOffset.UtcNow
                        };
                    }

                    continue;
                }

                DatagramReceiveResult received = await inner.ReceiveAsync(destination, linkedToken).ConfigureAwait(false);
                if (serverDatagram is null || !received.HasDatagram || IsFromRemote(received.RemoteEndPoint))
                {
                    return received;
                }

                // From another source: a server's answer to gathering or relay control, or nothing this path carries.
                _ = serverDatagram(received.RemoteEndPoint!, destination.Span[..received.BytesWritten]);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The hand-over mode changed; read from the other source.
            }
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        return inner.SendAsync(payload, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        // Queued datagrams stay readable by the path that inherits them.
        return inner.DisposeAsync();
    }

    private bool IsDrained => Volatile.Read(ref handedOver) is not { } queue || queue.Reader.Completion.IsCompleted;

    private bool IsFromRemote(IPEndPoint? source)
    {
        // The UDP path reports the remote endpoint instance itself for datagrams from it, so this is a reference check.
        IPEndPoint remote = inner.RemoteEndPoint;
        return source is null || ReferenceEquals(source, remote) || source.Equals(remote);
    }

    private bool TryTakeHandedOver(Memory<byte> destination, out DatagramReceiveResult result)
    {
        Channel<byte[]>? queue = Volatile.Read(ref handedOver);
        if (queue is null || !queue.Reader.TryRead(out byte[]? datagram))
        {
            result = default;
            return false;
        }

        datagram.CopyTo(destination);
        result = new DatagramReceiveResult
        {
            HasDatagram = true,
            BytesWritten = datagram.Length,
            LocalEndPoint = LocalEndPoint,
            RemoteEndPoint = RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow,
            Hint = DatagramProtocolClassifier.Classify(datagram)
        };
        return true;
    }
}
