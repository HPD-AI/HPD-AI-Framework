#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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
}

internal sealed class IceAgentResult
{
    public required IceCandidate Selected { get; init; }

    /// <summary>Gets DTLS or SRTP datagrams that arrived from the selected endpoint before selection.</summary>
    public required IReadOnlyList<byte[]> EarlyDatagrams { get; init; }
}

/// <summary>
/// Runs ICE for one local host candidate until a pair is selected: answers authenticated checks,
/// sends paced checks with retransmission, learns peer-reflexive candidates, resolves role
/// conflicts, and nominates (controlling) or waits for nomination (controlled).
/// </summary>
internal sealed class IceConnectivityAgent
{
    /// <summary>The PRIORITY of a peer-reflexive candidate learned from our checks (RFC 8445 5.1.2.1).</summary>
    private const uint PeerReflexivePriority = (110u << 24) | (65535u << 8) | 255u;
    private const int MaxEarlyDatagrams = 32;
    private const string TurnChannelAttributeName = "turn-channel";
    private static readonly TimeSpan InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxRetransmissionTimeout = TimeSpan.FromMilliseconds(1600);

    private readonly Socket socket;
    private readonly IceAgentState state;
    private readonly IceConnectivityAgentOptions options;
    private readonly Action<IcePathEventKind, string, IPEndPoint?> onPathEvent;
    private readonly Action<IceCandidate> onPeerReflexiveCandidate;
    private readonly object gate = new();
    private readonly Dictionary<IPEndPoint, CandidatePair> pairs = new();
    private readonly Queue<CandidatePair> triggered = new();
    private readonly Dictionary<StunTransactionId, PendingCheck> pending = new();
    private readonly List<(IPEndPoint Source, byte[] Datagram)> earlyDatagrams = [];
    private readonly List<Task> checks = [];
    private readonly SemaphoreSlim wake = new(0);
    private int peerReflexiveCount;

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

        lock (gate)
        {
            if (!pairs.ContainsKey(candidate.EndPoint))
            {
                pairs[candidate.EndPoint] = new CandidatePair(candidate, GetTurnChannel(candidate));
            }
        }

        _ = wake.Release();
    }

    /// <summary>Runs until a pair is selected (result) or the connect timeout passes (null).</summary>
    public async Task<IceAgentResult?> RunAsync(CancellationToken cancellationToken)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clock = Stopwatch.StartNew();
        Task receive = ReceiveLoopAsync(run.Token);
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
                        EarlyDatagrams = TakeEarlyDatagrams(selected.Remote.EndPoint!)
                    };
                }

                if (clock.Elapsed >= options.ConnectTimeout || receive.IsCompleted)
                {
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

    private void StartNextCheck(CancellationToken cancellationToken)
    {
        CandidatePair? next = null;
        lock (gate)
        {
            while (triggered.TryDequeue(out CandidatePair? candidate))
            {
                if (candidate.State == PairState.Waiting)
                {
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                foreach (CandidatePair pair in pairs.Values)
                {
                    if (pair.State == PairState.Waiting &&
                        (next is null || pair.Remote.Priority > next.Remote.Priority))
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

                if (pair.State == PairState.Succeeded &&
                    (best is null || pair.Remote.Priority > best.Remote.Priority))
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
                if (eligible && (selected is null || pair.Remote.Priority > selected.Remote.Priority))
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
            pending[transactionId] = new PendingCheck(pair.Remote.EndPoint!, completion);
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

            ReadOnlyMemory<byte> datagram = buffer.AsMemory(0, result.ReceivedBytes);
            ushort? channel = GetPairTurnChannel(source);
            if (channel is { } channelNumber)
            {
                if (TurnChannelDataMessage.TryParse(datagram.Span, out TurnChannelDataView view) != TurnChannelDataStatus.Success ||
                    view.ChannelNumber != channelNumber)
                {
                    continue;
                }

                // ChannelData carries a 4-byte header (channel number, length) before the payload.
                datagram = datagram.Slice(4, view.Payload.Length);
            }

            if (IceStunMessage.TryParse(datagram.Span, out IceStunMessageView message))
            {
                if (message.Class == IceStunMessageClass.Request)
                {
                    await HandleRequestAsync(datagram, message, source, response, cancellationToken).ConfigureAwait(false);
                }
                else if (message.Class is IceStunMessageClass.SuccessResponse or IceStunMessageClass.ErrorResponse)
                {
                    HandleResponse(datagram.Span, message, source);
                }

                continue;
            }

            DatagramProtocolHint hint = DatagramProtocolClassifier.Classify(datagram.Span);
            if (hint is DatagramProtocolHint.Dtls or DatagramProtocolHint.SrtpOrSrtcp)
            {
                lock (gate)
                {
                    if (pairs.ContainsKey(source) && earlyDatagrams.Count < MaxEarlyDatagrams)
                    {
                        earlyDatagrams.Add((source, datagram.ToArray()));
                    }
                }
            }
        }
    }

    private async ValueTask HandleRequestAsync(
        ReadOnlyMemory<byte> datagram,
        IceStunMessageView message,
        IPEndPoint source,
        byte[] response,
        CancellationToken cancellationToken)
    {
        IceInboundRequest request = IceStunResponder.Handle(state, datagram.Span, message, source, response, out int responseLength);
        if (request.Outcome == IceInboundRequestOutcome.Ignored)
        {
            return;
        }

        CandidatePair? pair;
        IceCandidate? learned = null;
        lock (gate)
        {
            if (!pairs.TryGetValue(source, out pair))
            {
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
                pair = new CandidatePair(candidate, turnChannel: null);
                pairs[source] = pair;
                learned = candidate;
            }
        }

        try
        {
            await SendToPairAsync(pair, response.AsMemory(0, responseLength), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            return;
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
    }

    private void HandleResponse(ReadOnlySpan<byte> datagram, in IceStunMessageView message, IPEndPoint source)
    {
        PendingCheck check;
        lock (gate)
        {
            if (!pending.TryGetValue(message.TransactionId, out check))
            {
                return;
            }
        }

        if (!message.HasFingerprint || !IceStunMessage.VerifyIntegrity(datagram, message, state.RemoteKey))
        {
            // Unauthenticated responses are ignored so a spoofed reply cannot complete the check.
            return;
        }

        if (!check.EndPoint.Equals(source))
        {
            // RFC 8445 section 7.2.5.2.1: a response from another address fails the check.
            check.Completion.TrySetResult(CheckOutcome.Failed);
            return;
        }

        CheckOutcome outcome = message.Class == IceStunMessageClass.SuccessResponse
            ? CheckOutcome.Succeeded
            : message.ErrorCode == IceStunMessage.RoleConflictErrorCode
                ? CheckOutcome.RoleConflict
                : CheckOutcome.Failed;
        check.Completion.TrySetResult(outcome);
    }

    private ValueTask<int> SendToPairAsync(CandidatePair pair, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (pair.TurnChannel is not { } channel)
        {
            return socket.SendToAsync(payload, SocketFlags.None, pair.Remote.EndPoint!, cancellationToken);
        }

        byte[] framed = new byte[TurnChannelDataMessage.GetEncodedLength(payload.Length)];
        TurnChannelDataStatus status = TurnChannelDataMessage.TryWrite(channel, payload.Span, framed, out int framedLength);
        return status == TurnChannelDataStatus.Success
            ? socket.SendToAsync(framed.AsMemory(0, framedLength), SocketFlags.None, pair.Remote.EndPoint!, cancellationToken)
            : ValueTask.FromResult(0);
    }

    private ushort? GetPairTurnChannel(IPEndPoint source)
    {
        lock (gate)
        {
            return pairs.TryGetValue(source, out CandidatePair? pair) ? pair.TurnChannel : null;
        }
    }

    private List<byte[]> TakeEarlyDatagrams(IPEndPoint selected)
    {
        lock (gate)
        {
            List<byte[]> result = [];
            foreach ((IPEndPoint source, byte[] datagram) in earlyDatagrams)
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

    private static ushort? GetTurnChannel(in IceCandidate candidate)
    {
        if (candidate.CandidateType != IceCandidateType.Relay)
        {
            return null;
        }

        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            if (attribute.Name.Equals(TurnChannelAttributeName, StringComparison.OrdinalIgnoreCase) &&
                ushort.TryParse(attribute.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort channel) &&
                TurnChannelDataMessage.IsValidChannelNumber(channel))
            {
                return channel;
            }
        }

        return null;
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right)
    {
        return left < right ? left : right;
    }

    private readonly record struct PendingCheck(IPEndPoint EndPoint, TaskCompletionSource<CheckOutcome> Completion);

    private sealed class CandidatePair(IceCandidate remote, ushort? turnChannel)
    {
        public IceCandidate Remote { get; } = remote;

        public ushort? TurnChannel { get; } = turnChannel;

        public PairState State { get; set; }

        public bool NominatedByRemote { get; set; }

        public bool Nominating { get; set; }

        public bool NominationSucceeded { get; set; }
    }
}

/// <summary>
/// The selected ICE path: yields only non-STUN datagrams, answers authenticated checks from the
/// peer, and first replays DTLS or SRTP datagrams that arrived before selection.
/// </summary>
/// <remarks>
/// Receive buffers must hold at least <see cref="IceStunMessage.MaxMessageLength"/> bytes. A
/// smaller buffer would truncate ICE checks, which would then be dropped without an answer.
/// </remarks>
internal sealed class IceControlledDatagramPath : IDatagramPath
{
    private readonly IDatagramPath inner;
    private readonly IceAgentState state;
    private readonly Queue<byte[]> earlyDatagrams;
    private readonly byte[] stunResponseScratch = new byte[IceStunMessage.MaxMessageLength];

    public IceControlledDatagramPath(IDatagramPath inner, IceAgentState state, IReadOnlyList<byte[]> earlyDatagrams)
    {
        this.inner = inner;
        this.state = state;
        this.earlyDatagrams = new Queue<byte[]>(earlyDatagrams);
    }

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return inner.ReadStateChangeAsync(cancellationToken);
    }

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

        if (earlyDatagrams.TryDequeue(out byte[]? early))
        {
            if (early.Length > destination.Length)
            {
                throw new ArgumentException("The datagram receive destination is too small for a buffered datagram.", nameof(destination));
            }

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

        while (true)
        {
            DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken).ConfigureAwait(false);
            if (!result.HasDatagram || result.Hint != DatagramProtocolHint.Stun || result.RemoteEndPoint is null)
            {
                return result;
            }

            ReadOnlyMemory<byte> packet = destination[..result.BytesWritten];
            if (IceStunMessage.TryParse(packet.Span, out IceStunMessageView message) &&
                message.Class == IceStunMessageClass.Request)
            {
                IceInboundRequest request = IceStunResponder.Handle(
                    state,
                    packet.Span,
                    message,
                    result.RemoteEndPoint,
                    stunResponseScratch,
                    out int responseLength);
                if (request.Outcome != IceInboundRequestOutcome.Ignored)
                {
                    await inner.SendAsync(stunResponseScratch.AsMemory(0, responseLength), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        return inner.SendAsync(payload, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return inner.DisposeAsync();
    }
}
