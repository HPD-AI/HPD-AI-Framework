#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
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
        if (message.Class != IceStunMessageClass.Request ||
            message.Method != IceStunMessage.BindingMethod ||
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
    public IceSocketPath? Previous { get; init; }

    /// <summary>Gets the TURN allocation on the agent's socket, when relay candidates are in use.</summary>
    public IceRelayTransport? Relay { get; init; }
}

/// <summary>
/// A TURN allocation on the agent's own socket. Relay pairs reach each remote candidate through a
/// ChannelData channel bound on it; with <see cref="RelayOnly"/> nothing direct is checked, answered,
/// or learned, so peers only ever see the relayed address.
/// </summary>
internal sealed class IceRelayTransport
{
    public required UdpTurnRelayAllocation Allocation { get; init; }

    public required bool RelayOnly { get; init; }
}

internal sealed class IceAgentResult
{
    public required IceCandidate Selected { get; init; }

    /// <summary>Gets a value indicating whether the selected pair goes through the TURN relay.</summary>
    public bool Relayed { get; init; }

    /// <summary>Gets the ChannelData channel of a relayed selection.</summary>
    public ushort Channel { get; init; }

    /// <summary>Gets DTLS or SRTP datagrams that arrived from the selected endpoint before selection.</summary>
    public required IReadOnlyList<byte[]> EarlyDatagrams { get; init; }
}

/// <summary>
/// Runs ICE for one local socket until a pair is selected: answers authenticated checks, sends
/// paced checks with retransmission, learns peer-reflexive candidates, resolves role conflicts, and
/// nominates (controlling) or waits for nomination (controlled). With a TURN allocation on the same
/// socket it also checks relay pairs: each remote candidate gets a ChannelData channel (binding it
/// installs the permission), checks and responses travel as ChannelData, and TURN control responses
/// read from the socket are handed to the allocation.
/// </summary>
internal sealed class IceConnectivityAgent
{
    /// <summary>The PRIORITY of a peer-reflexive candidate learned from our checks (RFC 8445 5.1.2.1).</summary>
    private const uint PeerReflexivePriority = (110u << 24) | (65535u << 8) | 255u;
    private const int MaxEarlyDatagrams = 32;
    private static readonly TimeSpan InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxRetransmissionTimeout = TimeSpan.FromMilliseconds(1600);

    private readonly Socket socket;
    private readonly IceAgentState state;
    private readonly IceConnectivityAgentOptions options;
    private readonly Action<IcePathEventKind, string, IPEndPoint?> onPathEvent;
    private readonly Action<IceCandidate> onPeerReflexiveCandidate;
    private readonly object gate = new();
    private readonly Dictionary<PairKey, CandidatePair> pairs = new();
    private readonly Dictionary<ushort, CandidatePair> channelPairs = new();
    private readonly Queue<CandidatePair> triggered = new();
    private readonly Dictionary<StunTransactionId, PendingCheck> pending = new();
    private readonly List<(PairKey Source, byte[] Datagram)> earlyDatagrams = [];
    private readonly List<Task> checks = [];
    private readonly SemaphoreSlim wake = new(0);
    private int peerReflexiveCount;
    private CancellationToken bindCancellation;
    private bool running;
    private volatile bool remoteCandidatesEnded;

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

        IceRelayTransport? relay = options.Relay;
        lock (gate)
        {
            if (relay is not { RelayOnly: true })
            {
                var direct = new PairKey(candidate.EndPoint, Relayed: false);
                pairs.TryAdd(direct, new CandidatePair(candidate, relayed: false));
            }

            if (relay is not null)
            {
                var relayed = new PairKey(candidate.EndPoint, Relayed: true);
                if (!pairs.TryGetValue(relayed, out CandidatePair? pair))
                {
                    pair = new CandidatePair(candidate, relayed: true);
                    pairs[relayed] = pair;
                }

                if (running)
                {
                    StartBindLocked(pair);
                }
            }
        }

        _ = wake.Release();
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
        Task receive = ReceiveLoopAsync(run.Token);
        lock (gate)
        {
            // Channel binds need the receive loop: their responses arrive on this socket.
            bindCancellation = run.Token;
            running = true;
            foreach (CandidatePair pair in pairs.Values)
            {
                if (pair.Relayed)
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
                    return new IceAgentResult
                    {
                        Selected = selected!.Remote,
                        Relayed = selected.Relayed,
                        Channel = selected.Channel,
                        EarlyDatagrams = TakeEarlyDatagrams(selected.Key)
                    };
                }

                if (clock.Elapsed >= options.ConnectTimeout || receive.IsCompleted)
                {
                    return null;
                }

                if (remoteCandidatesEnded && AllPairsFailed())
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
                outstanding = [.. checks, receive];
            }

            try
            {
                await Task.WhenAll(outstanding).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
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
                bool eligible = controlled
                    ? pair.NominatedByRemote && (pair.State == PairState.Succeeded || !options.SendChecks)
                    : pair.NominationSucceeded;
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
        StunTransactionId transactionId = StunTransactionId.CreateRandom();
        byte[] request = new byte[IceStunMessage.MaxMessageLength];
        if (!IceStunMessage.TryWriteBindingRequest(
                request,
                transactionId,
                new IceBindingRequest
                {
                    Username = state.OutboundUsername,
                    Priority = PeerReflexivePriority,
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
            var clock = Stopwatch.StartNew();
            TimeSpan retransmission = InitialRetransmissionTimeout;
            while (clock.Elapsed < options.PairTimeout)
            {
                await SendToPairAsync(pair, request.AsMemory(0, requestLength), cancellationToken).ConfigureAwait(false);
                TimeSpan wait = Min(retransmission, options.PairTimeout - clock.Elapsed);
                if (wait > TimeSpan.Zero &&
                    await Task.WhenAny(completion.Task, Task.Delay(wait, cancellationToken)).ConfigureAwait(false) == completion.Task)
                {
                    return (await completion.Task.ConfigureAwait(false), role);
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
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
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

            if (result.RemoteEndPoint is not IPEndPoint source)
            {
                continue;
            }

            ReadOnlyMemory<byte> raw = buffer.AsMemory(0, result.ReceivedBytes);
            ReadOnlyMemory<byte> datagram = raw;
            IPEndPoint peer = source;
            bool relayed = false;
            IceSocketPath? previous = options.Previous;
            bool fromPrevious = previous is not null && previous.RemoteEndPoint.Equals(source);
            IceRelayTransport? relay = options.Relay;
            if (relay is not null && relay.Allocation.ServerEndPoint.Equals(source))
            {
                // RFC 7983 and RFC 8656 section 12: from the server, 0b01 in the top bits is ChannelData
                // from a peer; anything else is the server's own answer to a TURN request.
                if ((raw.Span[0] & 0xC0) != 0x40)
                {
                    relay.Allocation.DeliverControl(raw.Span);
                    continue;
                }

                CandidatePair? channelPair = null;
                if (TurnChannelDataMessage.TryParse(raw.Span, out TurnChannelDataView view) == TurnChannelDataStatus.Success)
                {
                    lock (gate)
                    {
                        _ = channelPairs.TryGetValue(view.ChannelNumber, out channelPair);
                    }
                }

                if (channelPair is null)
                {
                    if (fromPrevious)
                    {
                        previous!.Feed(raw.ToArray());
                    }

                    continue;
                }

                // ChannelData carries a 4-byte header (channel number, length) before the payload.
                datagram = raw.Slice(4, view.Payload.Length);
                peer = channelPair.Remote.EndPoint!;
                relayed = true;
            }
            else if (relay is { RelayOnly: true })
            {
                // Relay-only: nothing that arrives directly is answered or learned from.
                if (fromPrevious)
                {
                    previous!.Feed(raw.ToArray());
                }

                continue;
            }

            if (IceStunMessage.TryParse(datagram.Span, out IceStunMessageView message))
            {
                bool handled = message.Class switch
                {
                    IceStunMessageClass.Request =>
                        await HandleRequestAsync(datagram, message, peer, relayed, response, cancellationToken).ConfigureAwait(false),
                    IceStunMessageClass.SuccessResponse or IceStunMessageClass.ErrorResponse =>
                        HandleResponse(datagram.Span, message, peer, relayed),
                    _ => false
                };

                // Checks and responses under the previous credentials belong to the path still in use.
                if (!handled && fromPrevious)
                {
                    previous!.Feed(raw.ToArray());
                }

                continue;
            }

            if (fromPrevious)
            {
                previous!.Feed(raw.ToArray());
                continue;
            }

            DatagramProtocolHint hint = DatagramProtocolClassifier.Classify(datagram.Span);
            if (hint is DatagramProtocolHint.Dtls or DatagramProtocolHint.SrtpOrSrtcp)
            {
                var key = new PairKey(peer, relayed);
                lock (gate)
                {
                    if (pairs.ContainsKey(key) && earlyDatagrams.Count < MaxEarlyDatagrams)
                    {
                        earlyDatagrams.Add((key, datagram.ToArray()));
                    }
                }
            }
        }
    }

    /// <returns>True when the request carried this agent's credentials.</returns>
    private async ValueTask<bool> HandleRequestAsync(
        ReadOnlyMemory<byte> datagram,
        IceStunMessageView message,
        IPEndPoint source,
        bool relayed,
        byte[] response,
        CancellationToken cancellationToken)
    {
        IceInboundRequest request = IceStunResponder.Handle(state, datagram.Span, message, source, response, out int responseLength);
        if (request.Outcome == IceInboundRequestOutcome.Ignored)
        {
            return false;
        }

        CandidatePair? pair;
        IceCandidate? learned = null;
        lock (gate)
        {
            if (!pairs.TryGetValue(new PairKey(source, relayed), out pair))
            {
                if (relayed)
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
                pair = new CandidatePair(candidate, relayed: false);
                pairs[pair.Key] = pair;
                learned = candidate;
            }
        }

        try
        {
            await SendToPairAsync(pair, response.AsMemory(0, responseLength), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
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
    private bool HandleResponse(ReadOnlySpan<byte> datagram, in IceStunMessageView message, IPEndPoint source, bool relayed)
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

        if (!check.Pair.Equals(new PairKey(source, relayed)))
        {
            // RFC 8445 section 7.2.5.2.1: a response from another address fails the check.
            check.Completion.TrySetResult(CheckOutcome.Failed);
            return true;
        }

        CheckOutcome outcome = message.Class == IceStunMessageClass.SuccessResponse
            ? CheckOutcome.Succeeded
            : message.ErrorCode == IceStunMessage.RoleConflictErrorCode
                ? CheckOutcome.RoleConflict
                : CheckOutcome.Failed;
        check.Completion.TrySetResult(outcome);
        return true;
    }

    private ValueTask<int> SendToPairAsync(CandidatePair pair, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (!pair.Relayed)
        {
            return socket.SendToAsync(payload, SocketFlags.None, pair.Remote.EndPoint!, cancellationToken);
        }

        byte[] framed = new byte[TurnChannelDataMessage.GetEncodedLength(payload.Length)];
        TurnChannelDataStatus status = TurnChannelDataMessage.TryWrite(pair.Channel, payload.Span, framed, out int framedLength);
        return status == TurnChannelDataStatus.Success
            ? socket.SendToAsync(framed.AsMemory(0, framedLength), SocketFlags.None, options.Relay!.Allocation.ServerEndPoint, cancellationToken)
            : ValueTask.FromResult(0);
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
        UdpTurnRelayAllocation allocation = options.Relay!.Allocation;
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
                channelPairs[channel] = pair;
            }
            else
            {
                pair.State = PairState.Failed;
            }
        }

        _ = wake.Release();
    }

    /// <summary>Direct pairs before relayed ones, then higher remote priority (RFC 8445 section 5.1.2).</summary>
    private static bool Preferred(CandidatePair candidate, CandidatePair? current)
    {
        if (current is null)
        {
            return true;
        }

        if (candidate.Relayed != current.Relayed)
        {
            return !candidate.Relayed;
        }

        return candidate.Remote.Priority > current.Remote.Priority;
    }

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

    /// <summary>A pair is its remote candidate and whether it goes through the relay.</summary>
    private readonly record struct PairKey(IPEndPoint Remote, bool Relayed);

    private sealed class CandidatePair(IceCandidate remote, bool relayed)
    {
        public IceCandidate Remote { get; } = remote;

        public bool Relayed { get; } = relayed;

        public PairKey Key => new(Remote.EndPoint!, Relayed);

        /// <summary>Gets or sets the bound ChannelData channel of a relay pair.</summary>
        public ushort Channel { get; set; }

        public bool ChannelReady { get; set; }

        public bool BindStarted { get; set; }

        /// <summary>Gets a value indicating whether checks can be sent: direct pairs always, relay pairs once bound.</summary>
        public bool CanSend => !Relayed || ChannelReady;

        public PairState State { get; set; }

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
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly LinkedCancellationCache linkedCancellation = new();
    private readonly Task consentLoop;
    private int outstandingNext;
    private long lastConsentTicks;
    private PathState pathState;
    private bool disposed;

    public IceControlledDatagramPath(
        IDatagramPath inner,
        IceAgentState state,
        IReadOnlyList<byte[]> earlyDatagrams,
        IceConsentOptions consent,
        Action<PathState, string>? onStateChanged = null)
    {
        this.inner = inner;
        this.state = state;
        this.consent = consent;
        this.onStateChanged = onStateChanged;
        this.earlyDatagrams = new Queue<byte[]>(earlyDatagrams);

        // Selection itself just proved consent.
        lastConsentTicks = clock.Elapsed.Ticks;
        pathState = PathState.Ready;
        stateChanges.Enqueue(new PathStateChange { State = PathState.Ready, At = DateTimeOffset.UtcNow, Reason = "ICE path selected." });
        consentLoop = RunConsentAsync(disposal.Token);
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

            if (message.Class == IceStunMessageClass.Request)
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
            else if (message.Class == IceStunMessageClass.SuccessResponse &&
                IsOutstandingConsentCheck(message.TransactionId) &&
                message.HasFingerprint &&
                IceStunMessage.VerifyIntegrity(packet.Span, message, state.RemoteKey))
            {
                RefreshConsent();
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
        sendGate.Dispose();
    }

    private async Task RunConsentAsync(CancellationToken cancellationToken)
    {
        TimeSpan tick = consent.DegradedTimeout / 4;
        if (tick > consent.KeepAliveInterval)
        {
            tick = consent.KeepAliveInterval;
        }

        tick = tick < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : tick;
        TimeSpan nextCheckAt = clock.Elapsed + Jittered(consent.KeepAliveInterval);
        byte[] request = new byte[IceStunMessage.MaxMessageLength];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(tick, cancellationToken).ConfigureAwait(false);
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

                if (consent.SendChecks && clock.Elapsed >= nextCheckAt)
                {
                    await SendConsentCheckAsync(request, cancellationToken).ConfigureAwait(false);
                    nextCheckAt = clock.Elapsed + Jittered(consent.KeepAliveInterval);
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

    private bool IsOutstandingConsentCheck(StunTransactionId transactionId)
    {
        lock (gate)
        {
            foreach (StunTransactionId candidate in outstanding)
            {
                if (candidate == transactionId && candidate != default)
                {
                    return true;
                }
            }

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
/// The socket-level path for one selected pair on the shared ICE socket. Normally it reads the
/// socket; while a later ICE connect runs on the same socket (a restart), that connect's agent
/// owns the socket and hands this path the datagrams from its remote endpoint, so the path's
/// consumer keeps receiving media without pausing. Datagrams handed over but not yet read when
/// the new pair is selected are delivered by the new path before anything from the socket.
/// </summary>
internal sealed class IceSocketPath : IDatagramPath
{
    private readonly UdpDatagramPath inner;
    private readonly LinkedCancellationCache linkedCancellation = new();
    private readonly object gate = new();
    private IceSocketPath? previous;
    private Channel<byte[]>? handedOver;
    private CancellationTokenSource modeChanged = new();
    private bool fed;

    public IceSocketPath(Socket socket, IPEndPoint remoteEndPoint, IceSocketPath? previous)
    {
        inner = new UdpDatagramPath(socket, remoteEndPoint, new UdpDatagramPathOptions(), ownsSocket: false);
        this.previous = previous;
    }

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadStateChangeAsync(cancellationToken);
    }

    /// <summary>Stops reading the socket; an ICE agent now owns it and calls <see cref="Feed"/>.</summary>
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

        // Ends a socket read in progress so the agent is the only socket reader.
        changed.Cancel();
        changed.Dispose();
    }

    /// <summary>Queues a datagram from this path's remote endpoint that the agent received.</summary>
    public void Feed(byte[] datagram)
    {
        _ = handedOver!.Writer.TryWrite(datagram);
    }

    /// <summary>The agent stopped without selecting a pair: read the socket again after the queue.</summary>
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

    /// <summary>A new pair was selected: this path never reads the socket again.</summary>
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

                return await inner.ReceiveAsync(destination, linkedToken).ConfigureAwait(false);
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
