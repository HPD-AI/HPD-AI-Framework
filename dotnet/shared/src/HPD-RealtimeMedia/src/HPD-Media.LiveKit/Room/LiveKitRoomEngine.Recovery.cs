using System.Diagnostics;
using System.Threading.Channels;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>
/// Session recovery (design T-S9 section 6.4, findings 3.1; the JS SDK's <c>RTCEngine</c> resume and restart):
/// <list type="bullet">
/// <item><b>Triggers.</b> The signal connection closed or its keepalive timed out; the peer connection stayed disconnected
/// longer than <see cref="LiveKitRoomOptions.ResumeAfter"/>; the server asked to resume (<c>LeaveRequest RESUME</c>): a
/// resume. A data channel the server closed: a full rejoin, but only after <see cref="LiveKitRoomOptions.ResumeAfter"/>
/// (a server that ends the session, as when the room is deleted, closes its transport and sends its leave request on the
/// signal connection, and the two arrive in either order). The peer connection failed (it cannot be restarted), the server asked to reconnect (<c>RECONNECT</c>, for
/// example <c>STATE_MISMATCH</c>), moved the participant (<c>RoomMovedResponse</c>), or the RFC 8083 circuit breaker stopped the peer
/// connection's RTP (final for its transport, and no route restarts on the same 5-tuple, so never a resume; the rejoin waits at
/// least the trip's triggering interval): a full rejoin. <c>DISCONNECT</c>
/// ends the membership.</item>
/// <item><b>Resume.</b> A new signal connection with <c>JoinRequest{reconnect, participant_sid, reconnect_reason}</c> and the
/// latest token; the reconnect response comes first (the signal client drops anything before it); its ICE servers replace
/// the peer connection's for the next gathering; <c>SyncState</c> reports the last offer and answer, the subscriptions and
/// the published tracks; an ICE restart offer follows. The attempt succeeds once the restart offer is answered and media
/// is connected (on the old pair, or the new one).</item>
/// <item><b>Rejoin.</b> A new signal connection and a new peer connection join as a new participant id; participants are
/// matched by identity; every track is published again with the same cid on a new transceiver; permissions and
/// subscriptions are rebuilt. The attempt succeeds once every track is published and negotiated and media is connected.</item>
/// <item><b>Back-off.</b> Attempts back off (<see cref="LiveKitReconnectBackoff"/>); a failed resume is tried again when the
/// server could not be reached, and becomes a rejoin when the server refused it, asked for one, or media did not come back
/// within <see cref="SettleTimeout"/>; a failed rejoin stays a rejoin. <see cref="LiveKitRoomOptions.ReconnectTimeout"/>
/// after the session was lost the membership ends with <see cref="LiveKitRoomDisconnectKind.ReconnectFailed"/>.</item>
/// </list>
/// Requests that need the server wait while the session is recovered and run, in order, once it is; permissions and
/// unsubscribes made meanwhile are sent then.
/// </summary>
internal sealed partial class LiveKitRoomEngine
{
    /// <summary>How long a connected attempt may take to settle (answer, tracks, media), as the JS SDK's peer connection timeout.</summary>
    internal static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(15);

    // ---- loop state ----
    private readonly List<CommandInput> deferred = [];
    private readonly Dictionary<string, HashSet<string>> unsentUnsubscribes = new(StringComparer.Ordinal);
    private Recovery? recovery;
    private ITimer? mediaDownTimer;
    private ITimer? dataDownTimer;
    private bool mediaUp;
    private WebRtcPeerConnection? breakerStoppedPeer;

    // ---- test hooks (interop and unit tests): fault injection on a live membership ----

    /// <summary>Drops the signal connection as a network failure would (no close handshake).</summary>
    internal void SimulateSignalLoss() => signal.Close(LiveKitSignalCloseReason.TransportError, "The signal connection was dropped (simulated).");

    /// <summary>Delivers a peer connection event as if <paramref name="source"/> had raised it (it is ignored when <paramref name="source"/> is no longer the current peer connection).</summary>
    internal void SimulatePeerEvent(WebRtcPeerConnection source, WebRtcPeerConnectionEvent peerEvent) => Post(new PeerInput(source, peerEvent));

    /// <summary>Processes a leave request as if the server had sent it.</summary>
    internal Task SimulateServerLeaveAsync(LiveKitLeaveAction action, LiveKitDisconnectReason reason) =>
        PostAsync(new SimulatedLeaveInput(new LeaveRequest
        {
            Action = (LeaveRequest.Types.Action)action,
            Reason = (DisconnectReason)reason,
            CanReconnect = action != LiveKitLeaveAction.Disconnect
        }), CancellationToken.None);

    // ---- triggers ----

    private ValueTask OnSignalEndedAsync(LiveKitSignalClosure closure)
    {
        if (closure.Reason == LiveKitSignalCloseReason.ClientClosed)
        {
            // This side closed it: it left, or it replaced the connection.
            return ValueTask.CompletedTask;
        }

        if (closure.IsProtocolError)
        {
            return EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ProtocolError, LiveKitDisconnectReason.SignalClose, null, $"{closure.Reason}: {closure.Detail}"));
        }

        return BeginRecoveryAsync(LiveKitReconnectKind.Resume, ReconnectReason.RrSignalDisconnected, $"the signal connection closed ({closure.Reason}: {closure.Detail})");
    }

    private async ValueTask OnServerLeaveAsync(LeaveRequest leave)
    {
        var action = (LiveKitLeaveAction)leave.Action;
        var reason = (LiveKitDisconnectReason)leave.Reason;
        LiveKitLog.ServerLeave(logger, action, reason, leave.CanReconnect);
        Emit(new LiveKitServerLeaveEvent(action, reason, leave.CanReconnect));
        switch (action)
        {
            case LiveKitLeaveAction.Resume:
                await BeginRecoveryAsync(LiveKitReconnectKind.Resume, ReconnectReason.RrUnknown, $"the server asked to resume ({reason})").ConfigureAwait(false);
                break;
            case LiveKitLeaveAction.Reconnect:
                await BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrUnknown, $"the server asked to reconnect ({reason})").ConfigureAwait(false);
                break;
            default:
                await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ServerLeave, reason, action, $"The server asked to leave ({action}, {reason}).")).ConfigureAwait(false);
                break;
        }
    }

    private ValueTask OnRoomMovedAsync(RoomMovedResponse moved)
    {
        if (!string.IsNullOrEmpty(moved.Token))
        {
            refreshedToken = moved.Token;
        }

        return BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrUnknown, "the server moved the participant to another room");
    }

    /// <summary>Tracks media on the current peer connection: up, down (resumed after a while), failed (rejoined).</summary>
    private async ValueTask OnMediaEventAsync(WebRtcPeerConnectionEvent next)
    {
        switch (next.Kind)
        {
            case WebRtcPeerConnectionEventKind.Connected:
                await SetMediaUpAsync("connected").ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.Reconnected:
                await SetMediaUpAsync("ICE consent recovered").ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.IceRestartCompleted:
                // A restart that repaired a disconnected connection reported it reconnected first; one on a connected
                // connection moved media to the new pair without a gap.
                await CheckSettledAsync().ConfigureAwait(false);
                break;
            // The peer closed DTLS (close_notify or a fatal alert): media is lost like on a dead path, so it recovers the same way.
            case WebRtcPeerConnectionEventKind.Disconnected or WebRtcPeerConnectionEventKind.RemoteClosed:
                mediaUp = false;
                LiveKitLog.MediaState(logger, WebRtcPeerConnectionState.Disconnected);
                Emit(new LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState.Disconnected));
                if (state == LiveKitRoomConnectionState.Connected)
                {
                    LiveKitLog.MediaDown(logger, options.ResumeAfter.TotalMilliseconds);
                    mediaDownTimer?.Dispose();
                    WebRtcPeerConnection current = peer;
                    mediaDownTimer = options.TimeProvider.CreateTimer(static boxed =>
                    {
                        var (engine, source) = ((LiveKitRoomEngine, WebRtcPeerConnection))boxed!;
                        engine.Post(new MediaDownInput(source));
                    }, (this, current), options.ResumeAfter, Timeout.InfiniteTimeSpan);
                }

                break;
            case WebRtcPeerConnectionEventKind.Failed:
                mediaUp = false;
                LiveKitLog.MediaFailed(logger, next.Failure, next.Message ?? "");
                Emit(new LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState.Failed));

                // A failed peer connection cannot be restarted: a new one replaces it.
                await BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrPublisherFailed, $"the peer connection failed ({next.Failure})").ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.CircuitBreakerStopped:
                // The RFC 8083 breaker ended the peer connection's RTP, which is final for its transport (design section 4.5), and "no route restarts
                // automatically on the same 5-tuple": a resume would reuse that transport, so the session is rejoined on a new peer connection, no sooner
                // than the trip's triggering interval. A stop reported twice for one peer connection is one loss.
                if (ReferenceEquals(breakerStoppedPeer, peer))
                {
                    break;
                }

                breakerStoppedPeer = peer;
                mediaUp = false;
                mediaDownTimer?.Dispose();
                mediaDownTimer = null;
                TimeSpan interval = next.CircuitBreakerTrip?.TriggeringInterval ?? TimeSpan.Zero;
                LiveKitLog.MediaState(logger, WebRtcPeerConnectionState.Failed);
                Emit(new LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState.Failed));
                await BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrPublisherFailed,
                    $"the circuit breaker stopped the media ({next.CircuitBreakerTrip?.Reason}); rejoining after at least {interval.TotalSeconds:0.#} s", interval).ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.IceRestartFailed:
                if (recovery?.Current is { Settling: true, Kind: LiveKitReconnectKind.Resume } attempt)
                {
                    await FailAttemptAsync(recovery, attempt, "the ICE restart found no candidate pair: " + next.Message, rejoinNext: true).ConfigureAwait(false);
                }

                break;
        }
    }

    private async ValueTask SetMediaUpAsync(string how)
    {
        bool wasUp = mediaUp;
        mediaUp = true;
        mediaDownTimer?.Dispose();
        mediaDownTimer = null;
        mediaReady.TrySetResult();
        if (!wasUp)
        {
            LiveKitLog.MediaRecovered(logger, how);
            Emit(new LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState.Connected));
        }

        await CheckSettledAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Starts recovering the session, or, while it is being recovered, notes that the next attempt must rejoin and fails the
    /// attempt in progress (its signal or media was lost again).
    /// </summary>
    private async ValueTask BeginRecoveryAsync(LiveKitReconnectKind kind, ReconnectReason reason, string why, TimeSpan minimumWait = default)
    {
        if (state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        if (kind == LiveKitReconnectKind.Resume && clientConfiguration?.ResumeConnection == ClientConfigSetting.Disabled)
        {
            kind = LiveKitReconnectKind.Rejoin;
        }

        if (recovery is { } running)
        {
            if (minimumWait > TimeSpan.Zero)
            {
                running.NotBefore(options.TimeProvider, minimumWait);
            }

            if (running.Current is { } attempt)
            {
                await FailAttemptAsync(running, attempt, why, kind == LiveKitReconnectKind.Rejoin).ConfigureAwait(false);
            }
            else if (kind == LiveKitReconnectKind.Rejoin && !running.RejoinNext)
            {
                running.RejoinNext = true;
                LiveKitLog.RejoinRequired(logger, why);
            }

            if (minimumWait > TimeSpan.Zero && running.Current is null && running.Backoff is not null)
            {
                // The attempt waits on its back-off timer: re-arm it with the longer wait.
                Schedule(running);
            }

            return;
        }

        state = LiveKitRoomConnectionState.Reconnecting;
        publishedState = state;
        metrics.MoveRoom("connected", "reconnecting");
        LiveKitLog.SessionLost(logger, why, kind);
        DeferData();
        mediaDownTimer?.Dispose();
        mediaDownTimer = null;
        dataDownTimer?.Dispose();
        dataDownTimer = null;
        var started = new Recovery(options.TimeProvider.GetTimestamp(), reason)
        {
            RejoinNext = kind == LiveKitReconnectKind.Rejoin,
            Reason = why
        };
        if (minimumWait > TimeSpan.Zero)
        {
            started.NotBefore(options.TimeProvider, minimumWait);
        }

        recovery = started;
        started.Deadline = options.TimeProvider.CreateTimer(static boxed =>
        {
            var (engine, which) = ((LiveKitRoomEngine, Recovery))boxed!;
            engine.Post(new DeadlineInput(which));
        }, (this, started), options.ReconnectTimeout, Timeout.InfiniteTimeSpan);
        Emit(new LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState.Reconnecting, null));
        await RetireSignalAsync().ConfigureAwait(false);
        Schedule(started);
    }

    // ---- attempts ----

    private ValueTask OnRecoveryInputAsync(RecoveryInput input) => input switch
    {
        AttemptDueInput due => StartAttemptAsync(due.Recovery),
        AttemptConnectedInput connected => OnAttemptConnectedAsync(connected),
        SettleTimeoutInput timedOut when recovery == timedOut.Recovery && timedOut.Recovery.Current == timedOut.Attempt =>
            FailAttemptAsync(timedOut.Recovery, timedOut.Attempt, $"it did not settle within {SettleTimeout.TotalSeconds:0} s (answer, tracks and media)", rejoinNext: true),
        DeadlineInput deadline when recovery == deadline.Recovery => GiveUpAsync(deadline.Recovery),
        MediaDownInput down when ReferenceEquals(down.Peer, peer) && !mediaUp && state == LiveKitRoomConnectionState.Connected =>
            // Data channels that closed need fresh ones, which only a rejoin brings: a resume of that transport would not settle.
            BeginRecoveryAsync(dataChannels is { Closed: true } ? LiveKitReconnectKind.Rejoin : LiveKitReconnectKind.Resume,
                ReconnectReason.RrPublisherFailed, $"media was disconnected for {options.ResumeAfter.TotalSeconds:0.#} s"),
        DataDownInput down when ReferenceEquals(down.Generation, dataChannels) && state == LiveKitRoomConnectionState.Connected =>
            BeginRecoveryAsync(LiveKitReconnectKind.Rejoin, ReconnectReason.RrPublisherFailed, down.Why),
        SimulatedLeaveInput leave when state != LiveKitRoomConnectionState.Disconnected => OnServerLeaveAsync(leave.Leave),
        _ => ValueTask.CompletedTask
    };

    private void Schedule(Recovery target)
    {
        LiveKitReconnectKind kind = target.RejoinNext ? LiveKitReconnectKind.Rejoin : LiveKitReconnectKind.Resume;
        TimeSpan delay = LiveKitReconnectBackoff.Delay(target.Attempts, Random.Shared.NextDouble());
        TimeSpan remaining = target.RemainingWait(options.TimeProvider);
        if (remaining > delay)
        {
            delay = remaining;
        }

        LiveKitLog.ReconnectScheduled(logger, kind, target.Attempts + 1, delay.TotalMilliseconds);
        target.Backoff?.Dispose();
        target.Backoff = null;
        if (delay <= TimeSpan.Zero)
        {
            Post(new AttemptDueInput(target));
            return;
        }

        target.Backoff = options.TimeProvider.CreateTimer(static boxed =>
        {
            var (engine, which) = ((LiveKitRoomEngine, Recovery))boxed!;
            engine.Post(new AttemptDueInput(which));
        }, (this, target), delay, Timeout.InfiniteTimeSpan);
    }

    private ValueTask StartAttemptAsync(Recovery target)
    {
        if (recovery != target || target.Current is not null || state != LiveKitRoomConnectionState.Reconnecting)
        {
            return ValueTask.CompletedTask;
        }

        TimeSpan remaining = target.RemainingWait(options.TimeProvider);
        if (remaining > TimeSpan.Zero)
        {
            // A wait the recovery owes (the circuit breaker's triggering interval) has not passed: the due signal came early.
            Schedule(target);
            return ValueTask.CompletedTask;
        }

        target.Backoff?.Dispose();
        target.Backoff = null;
        var attempt = new Attempt(++target.Attempts, target.RejoinNext ? LiveKitReconnectKind.Rejoin : LiveKitReconnectKind.Resume);
        target.Current = attempt;
        attempt.Activity = StartAttemptActivity(attempt);
        Emit(new LiveKitReconnectingEvent(attempt.Kind, attempt.Number, target.Reason));

        JoinRequest request;
        if (attempt.Kind == LiveKitReconnectKind.Resume)
        {
            request = new JoinRequest
            {
                ClientInfo = LiveKitJoinRequestEncoding.CreateClientInfo(),
                ConnectionSettings = ConnectionSettingsFor(options),
                Reconnect = true,
                ReconnectReason = target.ProtocolReason,
                ParticipantSid = local.Sid
            };
        }
        else
        {
            // A new participant: it joins with this side's current metadata and attributes (they may have changed since).
            request = CreateJoinRequest(options);
            request.Metadata = local.Metadata;
            foreach ((string key, string value) in local.Attributes)
            {
                request.ParticipantAttributes[key] = value;
            }
        }

        _ = ConnectAttemptAsync(target, attempt, refreshedToken ?? options.Token, request);
        return ValueTask.CompletedTask;
    }

    /// <summary>Connects an attempt's signal connection off the loop and hands the outcome back to it.</summary>
    private async Task ConnectAttemptAsync(Recovery target, Attempt attempt, string token, JoinRequest request)
    {
        await Task.Yield();
        LiveKitSignalClient? connected = null;
        Exception? failure = null;
        try
        {
            connected = await LiveKitSignalClient.ConnectAsync(SignalOptions(options, token), request, attempt.Cancel.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
        }

        var outcome = new AttemptConnectedInput(target, attempt, connected, failure);
        try
        {
            await inbox.Writer.WriteAsync(outcome).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            outcome.Abandon();
        }
    }

    private async ValueTask OnAttemptConnectedAsync(AttemptConnectedInput outcome)
    {
        Recovery target = outcome.Recovery;
        Attempt attempt = outcome.Attempt;
        if (recovery != target || target.Current != attempt || state != LiveKitRoomConnectionState.Reconnecting)
        {
            outcome.Abandon();
            return;
        }

        if (outcome.Signal is not { } connected)
        {
            Exception error = outcome.Error ?? new InvalidOperationException("The signal connection did not open.");
            switch (error)
            {
                case LiveKitJoinException { LeaveAction: LiveKitLeaveAction.Disconnect } refused:
                    StopAttemptActivity(attempt, refused.Message);
                    await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ServerLeave, refused.LeaveReason, LiveKitLeaveAction.Disconnect, refused.Message)).ConfigureAwait(false);
                    return;
                case LiveKitJoinException { Failure: LiveKitJoinFailure.Unauthorized } unauthorized:
                    // The token no longer joins (expired, revoked): no attempt can succeed.
                    metrics.RecordReconnect(attempt.Kind, "failure");
                    StopAttemptActivity(attempt, unauthorized.Message);
                    await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ReconnectFailed, LiveKitDisconnectReason.Unknown, null,
                        "The server refused the token while recovering the session: " + unauthorized.Message)).ConfigureAwait(false);
                    return;
                case LiveKitJoinException { LeaveAction: LiveKitLeaveAction.Reconnect } reconnect:
                    await FailAttemptAsync(target, attempt, reconnect.Message, rejoinNext: true).ConfigureAwait(false);
                    return;
                case LiveKitJoinException { Failure: LiveKitJoinFailure.RoomNotFound or LiveKitJoinFailure.Refused or LiveKitJoinFailure.ServerLimit } refusedResume
                    when attempt.Kind == LiveKitReconnectKind.Resume:
                    // The server answered but would not resume this participant.
                    await FailAttemptAsync(target, attempt, refusedResume.Message, rejoinNext: true).ConfigureAwait(false);
                    return;
                default:
                    await FailAttemptAsync(target, attempt, error.Message, rejoinNext: false).ConfigureAwait(false);
                    return;
            }
        }

        attempt.Settling = true;
        attempt.SettleTimer = options.TimeProvider.CreateTimer(static boxed =>
        {
            var (engine, which, current) = ((LiveKitRoomEngine, Recovery, Attempt))boxed!;
            engine.Post(new SettleTimeoutInput(which, current));
        }, (this, target, attempt), SettleTimeout, Timeout.InfiniteTimeSpan);
        if (attempt.Kind == LiveKitReconnectKind.Resume)
        {
            await ResumeAsync(target, attempt, connected).ConfigureAwait(false);
        }
        else
        {
            await RejoinAsync(attempt, connected).ConfigureAwait(false);
        }

        await CheckSettledAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Resumes on a connected signal connection: the reconnect response's ICE servers and client configuration, the sync
    /// state, the requests made during the gap, and the ICE restart offer.
    /// </summary>
    private async ValueTask ResumeAsync(Recovery target, Attempt attempt, LiveKitSignalClient connected)
    {
        ReconnectResponse response = connected.FirstResponse.Reconnect!;
        await InstallSignalAsync(connected).ConfigureAwait(false);
        connected.StartKeepalive(pingInterval, pingTimeout);
        if (response.ClientConfiguration is { } configuration)
        {
            bool relayed = clientConfiguration?.ForceRelay == ClientConfigSetting.Enabled;
            clientConfiguration = configuration;
            if (relayed != (configuration.ForceRelay == ClientConfigSetting.Enabled))
            {
                // The peer connection's gathering policy is fixed when it is created: a new one applies the change.
                await FailAttemptAsync(target, attempt, $"the server changed force relay to {configuration.ForceRelay}", rejoinNext: true).ConfigureAwait(false);
                return;
            }
        }

        IceServerOptions[] servers = IceServersOf(options, response.IceServers, logger);
        peer.SetIceServers(servers);
        LiveKitLog.ResumeAnswered(logger, response.LastMessageSeq, servers.Length);
        await signal.SendAsync(new SignalRequest { SyncState = CreateSyncState() }).ConfigureAwait(false);

        // The reliable data above it is replayed once the session settles (the ICE restart answered, media up).
        attempt.LastMessageSeq = response.LastMessageSeq;
        await SendGapRequestsAsync().ConfigureAwait(false);

        if (peer.NegotiationState != WebRtcNegotiationState.Stable)
        {
            // The answer to the outstanding offer went with the old connection.
            LiveKitLog.OfferRolledBack(logger, lastOffer?.Id ?? 0);
            await peer.RollbackLocalOfferAsync().ConfigureAwait(false);
        }

        WebRtcLocalOffer offer = await peer.CreateOfferAsync(iceRestart: true).ConfigureAwait(false);
        lastOffer = new SessionDescription { Type = "offer", Sdp = offer.Description.Sdp, Id = (uint)offer.OfferId };
        attempt.RestartOfferId = lastOffer.Id;
        await signal.SendAsync(new SignalRequest { Offer = lastOffer }).ConfigureAwait(false);
        LiveKitLog.OfferSent(logger, offer.OfferId, peer.Transceivers.Count);
    }

    /// <summary>
    /// What a resume reports to the server (<c>SyncState</c>, single peer connection): this side's last offer and the
    /// server's last answer, the subscribed tracks (auto-subscribe is off), and the published tracks with their server info.
    /// </summary>
    private SyncState CreateSyncState()
    {
        var subscription = new UpdateSubscription { Subscribe = true };
        var byParticipant = new Dictionary<string, ParticipantTracks>(StringComparer.Ordinal);
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (!track.Subscribed)
            {
                continue;
            }

            subscription.TrackSids.Add(track.Info.Sid);
            if (!byParticipant.TryGetValue(track.ParticipantSid, out ParticipantTracks? tracks))
            {
                byParticipant[track.ParticipantSid] = tracks = new ParticipantTracks { ParticipantSid = track.ParticipantSid };
                subscription.ParticipantTracks.Add(tracks);
            }

            tracks.TrackSids.Add(track.Info.Sid);
        }

        var sync = new SyncState { Offer = lastOffer, Answer = lastAnswer, Subscription = subscription };
        foreach (LocalTrackState local in localTracks.Values)
        {
            if (local.Published is { } published)
            {
                sync.PublishTracks.Add(new TrackPublishedResponse { Cid = local.Track.Cid, Track = published });
            }
        }

        AddDataChannelStates(sync);
        return sync;
    }

    /// <summary>Sends what changed while the signal connection was down: unsubscribes, and the current permissions.</summary>
    private async ValueTask SendGapRequestsAsync()
    {
        if (unsentUnsubscribes.Count > 0)
        {
            var update = new UpdateSubscription { Subscribe = false };
            foreach ((string participantSid, HashSet<string> trackSids) in unsentUnsubscribes)
            {
                update.TrackSids.AddRange(trackSids);
                var tracks = new ParticipantTracks { ParticipantSid = participantSid };
                tracks.TrackSids.AddRange(trackSids);
                update.ParticipantTracks.Add(tracks);
            }

            unsentUnsubscribes.Clear();
            LiveKitLog.SubscriptionUpdated(logger, "unsubscribing from", update.TrackSids.Count);
            await signal.SendAsync(new SignalRequest { Subscription = update }).ConfigureAwait(false);
        }

        await SendPermissionsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Rejoins on a connected signal connection: a new peer connection from the join response, the room and this side's
    /// participant replaced, the other participants matched by identity, every track published again with its cid, the
    /// permissions and subscriptions rebuilt, and the first offer.
    /// </summary>
    private async ValueTask RejoinAsync(Attempt attempt, LiveKitSignalClient connected)
    {
        JoinResponse join = connected.FirstResponse.Join!;
        await InstallSignalAsync(connected).ConfigureAwait(false);

        // The old peer connection goes; media is down until the new one connects.
        WebRtcPeerConnection old = peer;
        WebRtcPeerConnection replacement = CreatePeerConnection(options, join.IceServers, join.ClientConfiguration, logger);
        peer = replacement;
        mediaUp = false;
        if (mediaReady.Task.IsCompleted)
        {
            mediaReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        RenewDataChannels(replacement);
        await old.DisposeAsync().ConfigureAwait(false);
        Emit(new LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState.Closed));
        StartPeerPump(replacement);
        lastOffer = null;
        lastAnswer = null;
        midToTrack = new Dictionary<string, string>(StringComparer.Ordinal);
        unsentUnsubscribes.Clear();
        JoinResponse = join;
        clientConfiguration = join.ClientConfiguration;
        pingInterval = join.PingInterval;
        pingTimeout = join.PingTimeout;

        // The room and this side: a new participant id; the server may have created the room anew.
        room = LiveKitModelMapping.ToRoomInfo(join.Room);
        publishedRoom = room;
        Emit(new LiveKitRoomUpdatedEvent(room));
        LiveKitParticipantInfo previous = local;
        local = LiveKitModelMapping.ToParticipantInfo(join.Participant ?? new ParticipantInfo());
        publishedLocal = local;
        identityBySid.Remove(previous.Sid);
        retiredSids.Add(previous.Sid);
        identityBySid[local.Sid] = local.Identity;
        Emit(new LiveKitLocalParticipantUpdatedEvent(local));
        attempt.PreviousSid = previous.Sid;

        // Every subscription starts again on the new peer connection.
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            track.Subscribed = false;
            if (track.Mapped is { } mapped)
            {
                LiveKitLog.RemoteTrackUnmapped(logger, track.Info.Sid, track.Identity, mapped.Mid, LiveKitTrackEndReason.Rejoined);
                Hold(new LiveKitRemoteTrackUnsubscribedEvent(mapped, LiveKitTrackEndReason.Rejoined));
                track.Mapped = null;
            }
        }

        MergeSnapshot(join.OtherParticipants);
        PublishRoom();
        LiveKitLog.Rejoined(logger, local.Sid, previous.Sid, localTracks.Count);

        // Every track again, with its cid: AddTrackRequest first, then the m-line in the next offer.
        foreach (LocalTrackState track in localTracks.Values)
        {
            // A rejoin attempt that failed already took the track id: keep the one it had before the first rejoin.
            track.RepublishingFrom ??= track.Track.Sid;
            track.Track.Info = null;
            track.Published = null;

            // The new sender has nothing turned off, and what the server turned off before is not assumed: it says again.
            track.Qualities = null;
            track.BackupQualities = 0;
            track.Backup = null;
            track.Track.Backup = null;
            track.Track.Transceiver = replacement.AddTransceiver(track.Init);
            SetWatched(track.Track, watched: true);
            if (track.Codecs is { } codecs)
            {
                track.Track.Transceiver.SetCodecPreferences(codecs);
            }

            track.Request.Muted = track.Track.Muted;
            await signal.SendAsync(new SignalRequest { AddTrack = track.Request }).ConfigureAwait(false);
        }

        PublishTracks();
        await SendPermissionsAsync().ConfigureAwait(false);
        await ReconcileSubscriptionsAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(previous.Name) && !string.Equals(previous.Name, local.Name, StringComparison.Ordinal))
        {
            // The name was changed after the token was minted; the new participant takes it again.
            await signal.SendAsync(new SignalRequest { UpdateMetadata = new UpdateParticipantMetadata { RequestId = ++nextMetadataRequestId, Name = previous.Name } }).ConfigureAwait(false);
        }

        // The first offer of the new peer connection, as when joining.
        if (options.Data)
        {
            replacement.RequestNegotiation();
        }
        else if (localTracks.Count == 0)
        {
            replacement.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.RecvOnly });
        }
    }

    /// <summary>
    /// Brings the participants in line with a full rejoin's snapshot, by identity: known ones are updated (or rejoined, with a
    /// new participant id), new ones join, and ones that are gone left while this side was away.
    /// </summary>
    private void MergeSnapshot(List<ParticipantInfo> others)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (ParticipantInfo raw in others)
        {
            if (raw.State == ParticipantInfo.Types.State.Disconnected || string.Equals(raw.Identity, local.Identity, StringComparison.Ordinal))
            {
                continue;
            }

            LiveKitParticipantInfo info = LiveKitModelMapping.ToParticipantInfo(raw);
            present.Add(info.Identity);
            if (!participants.TryGetValue(info.Identity, out RemoteParticipant? known))
            {
                AddParticipant(info, alreadyPresent: true);
                continue;
            }

            LiveKitParticipantInfo current = known.Info;
            known.Info = info;
            if (!string.Equals(current.Sid, info.Sid, StringComparison.Ordinal))
            {
                retiredSids.Add(current.Sid);
                identityBySid.Remove(current.Sid);
                EndParticipantTracks(info.Identity, LiveKitTrackEndReason.ParticipantRejoined);
                identityBySid[info.Sid] = info.Identity;
                SyncRemoteTracks(info);
                LiveKitLog.ParticipantRejoined(logger, info.Identity, info.Sid, current.Sid);
                Hold(new LiveKitParticipantRejoinedEvent(info, current.Sid));
            }
            else
            {
                SyncRemoteTracks(info);
                if (info.Version != current.Version)
                {
                    Hold(new LiveKitParticipantUpdatedEvent(info, current));
                }
            }
        }

        List<string>? gone = null;
        foreach ((string identity, RemoteParticipant participant) in participants)
        {
            if (!present.Contains(identity))
            {
                (gone ??= []).Add(identity);
            }
        }

        if (gone is null)
        {
            return;
        }

        foreach (string identity in gone)
        {
            participants.Remove(identity, out RemoteParticipant? left);
            LiveKitParticipantInfo last = left!.Info;
            identityBySid.Remove(last.Sid);
            retiredSids.Add(last.Sid);
            EndParticipantTracks(identity, LiveKitTrackEndReason.ParticipantLeft);
            LiveKitLog.ParticipantLeft(logger, last.Identity, last.Sid, LiveKitDisconnectReason.Unknown);
            Hold(new LiveKitParticipantLeftEvent(last, LiveKitDisconnectReason.Unknown));
        }
    }

    /// <summary>Makes a newly connected signal connection current; the replaced one is closed.</summary>
    private async ValueTask InstallSignalAsync(LiveKitSignalClient connected)
    {
        await RetireSignalAsync().ConfigureAwait(false);
        signal = connected;
        StartSignalPump(connected);
    }

    /// <summary>Closes the current signal connection at once (the session it carried is lost or replaced).</summary>
    private async ValueTask RetireSignalAsync()
    {
        LiveKitSignalClient current = signal;
        current.Close(LiveKitSignalCloseReason.ClientClosed, "The connection was replaced to recover the session.");
        await current.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Completes the attempt in progress once it settled: a resume's restart offer answered, a rejoin's tracks published, media up.</summary>
    private async ValueTask CheckSettledAsync()
    {
        if (recovery is not { Current: { Settling: true } attempt } target || !mediaUp)
        {
            return;
        }

        if (attempt.Kind == LiveKitReconnectKind.Resume)
        {
            if (!attempt.RestartAnswered)
            {
                return;
            }
        }
        else
        {
            foreach (LocalTrackState track in localTracks.Values)
            {
                if (track.RepublishingFrom is not null)
                {
                    return;
                }
            }
        }

        await CompleteRecoveryAsync(target, attempt).ConfigureAwait(false);
    }

    private async ValueTask CompleteRecoveryAsync(Recovery target, Attempt attempt)
    {
        TimeSpan duration = options.TimeProvider.GetElapsedTime(target.StartedAt);
        target.Current = null;
        recovery = null;
        attempt.SettleTimer?.Dispose();
        target.Deadline?.Dispose();
        target.Backoff?.Dispose();
        foreach ((LiveKitLocalTrack track, string previousSid) in attempt.Republished)
        {
            Emit(new LiveKitLocalTrackRepublishedEvent(track, previousSid));
        }

        if (attempt.Kind == LiveKitReconnectKind.Resume)
        {
            await ResendSettingsAsync().ConfigureAwait(false);
        }

        // Reliable data queued or unconfirmed goes out now, in order, ahead of later sends.
        ReplayData(attempt.Kind == LiveKitReconnectKind.Resume ? attempt.LastMessageSeq : 0);

        state = LiveKitRoomConnectionState.Connected;
        publishedState = state;
        metrics.MoveRoom("reconnecting", "connected");
        metrics.RecordReconnect(attempt.Kind, "success");
        StopAttemptActivity(attempt, null);
        LiveKitLog.Reconnected(logger, attempt.Kind, target.Attempts, duration.TotalMilliseconds);
        Emit(new LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState.Connected, null));
        Emit(new LiveKitReconnectedEvent(attempt.Kind, target.Attempts, duration));

        // Requests that waited for the server run now, in order.
        CommandInput[] waiting = [.. deferred];
        deferred.Clear();
        foreach (CommandInput command in waiting)
        {
            await command.RunAsync().ConfigureAwait(false);
        }

        await CheckDataAfterResumeAsync().ConfigureAwait(false);
    }

    /// <summary>Ends an attempt that failed and schedules the next; a failed rejoin, or one marked so, is followed by a rejoin.</summary>
    private async ValueTask FailAttemptAsync(Recovery target, Attempt attempt, string detail, bool rejoinNext)
    {
        if (recovery != target || target.Current != attempt)
        {
            return;
        }

        target.Current = null;
        await attempt.Cancel.CancelAsync().ConfigureAwait(false);
        attempt.SettleTimer?.Dispose();
        metrics.RecordReconnect(attempt.Kind, "failure");
        StopAttemptActivity(attempt, detail);
        LiveKitLog.ReconnectAttemptFailed(logger, attempt.Kind, attempt.Number, detail);
        target.Reason = detail;
        if ((rejoinNext || attempt.Kind == LiveKitReconnectKind.Rejoin) && !target.RejoinNext)
        {
            target.RejoinNext = true;
            LiveKitLog.RejoinRequired(logger, detail);
        }

        if (attempt.Settling)
        {
            await RetireSignalAsync().ConfigureAwait(false);
        }

        Schedule(target);
    }

    private async ValueTask GiveUpAsync(Recovery target)
    {
        LiveKitLog.ReconnectGaveUp(logger, options.ReconnectTimeout.TotalSeconds, target.Attempts);
        metrics.RecordReconnect(target.Current?.Kind ?? (target.RejoinNext ? LiveKitReconnectKind.Rejoin : LiveKitReconnectKind.Resume), "timeout");
        await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ReconnectFailed, LiveKitDisconnectReason.Unknown, null,
            $"The session could not be recovered within {options.ReconnectTimeout.TotalSeconds:0.#} s ({target.Attempts} attempt(s); last: {target.Reason}).")).ConfigureAwait(false);
    }

    /// <summary>Stops the recovery when the membership ends: its timers, and the attempt in progress.</summary>
    private async ValueTask StopRecoveryAsync()
    {
        mediaDownTimer?.Dispose();
        mediaDownTimer = null;
        dataDownTimer?.Dispose();
        dataDownTimer = null;
        if (recovery is not { } target)
        {
            return;
        }

        recovery = null;
        target.Deadline?.Dispose();
        target.Backoff?.Dispose();
        if (target.Current is { } attempt)
        {
            target.Current = null;
            attempt.SettleTimer?.Dispose();
            await attempt.Cancel.CancelAsync().ConfigureAwait(false);
            StopAttemptActivity(attempt, "The membership ended.");
        }
    }

    // ---- deferred requests ----

    private ValueTask Defer(CommandInput command)
    {
        deferred.Add(command);
        return ValueTask.CompletedTask;
    }

    private void AbandonDeferred()
    {
        foreach (CommandInput command in deferred)
        {
            command.Abandon();
        }

        deferred.Clear();
    }

    // ---- tracing ----

    private Activity? StartAttemptActivity(Attempt attempt)
    {
        // The span lasts across the loop's awaits; it does not become the ambient activity of the loop.
        Activity? ambient = Activity.Current;
        Activity? activity = LiveKitMetrics.ActivitySource.StartActivity(
            attempt.Kind == LiveKitReconnectKind.Resume ? LiveKitMetrics.ResumeActivityName : LiveKitMetrics.RejoinActivityName,
            ActivityKind.Client);
        Activity.Current = ambient;
        if (activity is not null)
        {
            activity.SetTag("server.address", options.Url.Host);
            activity.SetTag("livekit.room", room.Name);
            activity.SetTag("livekit.room.sid", room.Sid);
            activity.SetTag("livekit.participant.sid", local.Sid);
            activity.SetTag("livekit.reconnect.attempt", attempt.Number);
        }

        return activity;
    }

    private void StopAttemptActivity(Attempt attempt, string? error)
    {
        if (attempt.Activity is not { } activity)
        {
            return;
        }

        attempt.Activity = null;
        if (error is null)
        {
            activity.SetTag("livekit.participant.sid", local.Sid);
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity.SetStatus(ActivityStatusCode.Error, error);
        }

        Activity? ambient = Activity.Current;
        activity.Stop();
        Activity.Current = ambient;
    }

    // ---- state ----

    /// <summary>One recovery of a lost session: from the loss until it is recovered or the membership ends.</summary>
    private sealed class Recovery(long startedAt, ReconnectReason protocolReason)
    {
        public long StartedAt { get; } = startedAt;

        public ReconnectReason ProtocolReason { get; } = protocolReason;

        public int Attempts { get; set; }

        public bool RejoinNext { get; set; }

        public string Reason { get; set; } = "";

        public Attempt? Current { get; set; }

        public ITimer? Deadline { get; set; }

        public ITimer? Backoff { get; set; }

        private long notBeforeAt;

        /// <summary>Requires that no attempt starts before <paramref name="wait"/> has passed from now (the latest requirement stands).</summary>
        public void NotBefore(TimeProvider time, TimeSpan wait)
        {
            long at = time.GetTimestamp() + (long)(wait.TotalSeconds * time.TimestampFrequency);
            if (at > notBeforeAt)
            {
                notBeforeAt = at;
            }
        }

        /// <summary>Gets how long remains until an attempt may start, or zero.</summary>
        public TimeSpan RemainingWait(TimeProvider time)
        {
            if (notBeforeAt == 0)
            {
                return TimeSpan.Zero;
            }

            TimeSpan remaining = -time.GetElapsedTime(notBeforeAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>One resume or rejoin attempt.</summary>
    private sealed class Attempt(int number, LiveKitReconnectKind kind)
    {
        public int Number { get; } = number;

        public LiveKitReconnectKind Kind { get; } = kind;

        public CancellationTokenSource Cancel { get; } = new();

        public Activity? Activity { get; set; }

        /// <summary>Gets or sets a value indicating whether the attempt's signal connection is current and it waits to settle.</summary>
        public bool Settling { get; set; }

        public ITimer? SettleTimer { get; set; }

        public uint RestartOfferId { get; set; }

        public bool RestartAnswered { get; set; }

        /// <summary>Gets or sets the last reliable sequence the server received from this side (a resume's reconnect response).</summary>
        public uint LastMessageSeq { get; set; }

        public string? PreviousSid { get; set; }

        /// <summary>Gets the tracks published again by a rejoin, with their previous track ids.</summary>
        public List<(LiveKitLocalTrack Track, string PreviousSid)> Republished { get; } = [];
    }

    private abstract class RecoveryInput : Input;

    private sealed class AttemptDueInput(Recovery recovery) : RecoveryInput
    {
        public Recovery Recovery { get; } = recovery;
    }

    private sealed class AttemptConnectedInput(Recovery recovery, Attempt attempt, LiveKitSignalClient? signal, Exception? error) : RecoveryInput
    {
        public Recovery Recovery { get; } = recovery;

        public Attempt Attempt { get; } = attempt;

        public LiveKitSignalClient? Signal { get; } = signal;

        public Exception? Error { get; } = error;

        /// <summary>A connection nobody takes over is closed.</summary>
        public override void Abandon()
        {
            if (Signal is { } unused)
            {
                _ = unused.DisposeAsync().AsTask();
            }
        }
    }

    private sealed class SettleTimeoutInput(Recovery recovery, Attempt attempt) : RecoveryInput
    {
        public Recovery Recovery { get; } = recovery;

        public Attempt Attempt { get; } = attempt;
    }

    private sealed class DeadlineInput(Recovery recovery) : RecoveryInput
    {
        public Recovery Recovery { get; } = recovery;
    }

    private sealed class MediaDownInput(WebRtcPeerConnection peer) : RecoveryInput
    {
        public WebRtcPeerConnection Peer { get; } = peer;
    }

    private sealed class DataDownInput(DataGeneration generation, string why) : RecoveryInput
    {
        public DataGeneration Generation { get; } = generation;

        public string Why { get; } = why;
    }

    private sealed class SimulatedLeaveInput(LeaveRequest leave) : RecoveryInput
    {
        public LeaveRequest Leave { get; } = leave;
    }
}
