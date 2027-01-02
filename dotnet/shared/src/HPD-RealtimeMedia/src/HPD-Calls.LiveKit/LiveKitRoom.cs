using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// One membership of this side in a LiveKit room. Every selected participant (<see cref="LiveKitOptions.Participants"/>)
/// becomes a <see cref="LiveKitCall"/>, admitted into the application's <see cref="CallHost"/> and run by its
/// handler; <see cref="Calls"/> lists them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Calls.</b> A selected participant becomes an inbound call (id <c>lk:{room}:{identity}</c>) when it appears, either
/// present at join or joining later. When the host already runs <see cref="CallHostOptions.MaxCalls"/> calls, the
/// participant is refused: nothing is published for them, the refusal is logged and counted, and they stay refused until
/// they leave and rejoin. Each call publishes its own Opus track; with <see cref="LiveKitTrackVisibility.Private"/> only the
/// call's participant (and recorders) may subscribe to it. The call is connected once its track is published and
/// permitted; the participant's first microphone track is its inbound audio.
/// </para>
/// <para>
/// <b>Ending.</b> A participant that leaves ends their call: <see cref="CallEnd.RemoteHungUp"/>, or a failure for the
/// SIP reasons (no answer, busy, trunk failure, media failure). Hanging up a call unpublishes its track and unsubscribes the
/// participant, who stays in the room and does not become a call again until they leave and rejoin. When the membership
/// ends, every call ends: <see cref="CallEnd.RemoteHungUp"/> when the room was deleted or closed, else
/// <see cref="CallFailure.ConnectionLost"/>. <see cref="LeaveAsync"/> ends every call with
/// <see cref="CallEnd.HungUp"/>, a host stop with <see cref="CallEnd.HostStopped"/>.
/// </para>
/// <para>
/// <b>Broadcast.</b> <see cref="OpenBroadcastAsync"/> publishes one voice and picture for every selected participant and
/// recorder, beside the calls. It is not one of <see cref="Calls"/>, no handler runs for it, and it ends with the membership.
/// </para>
/// <para>
/// <b>Data.</b> With <see cref="LiveKitOptions.Data"/> (the default) the room carries LiveKit data: a call's participant's
/// messages go to its <see cref="LiveKitCall.ReadDataAsync"/> and their phone keys (LiveKit SIP's <c>sip_dtmf</c>) to
/// its <see cref="CallDtmf.ReadAsync"/>; messages from anyone else, and those without a sender (the server API), are
/// <see cref="LiveKitDataReceivedEvent"/>s of <see cref="ReadEventsAsync"/>, as are chat messages and transcriptions.
/// <see cref="SendDataAsync"/> sends to the room or to named participants.
/// </para>
/// <para>
/// <b>Model.</b> One ordered event loop per room processes the room client's events and the calls' requests; no application
/// code runs on it except the selection predicate. Events reach the application through <see cref="ReadEventsAsync"/>
/// (bounded, per reader) and the calls' own events.
/// </para>
/// </remarks>
public sealed class LiveKitRoom : IAsyncDisposable
{
    private const int InboxCapacity = 1024;
    private const int ReaderCapacity = 256;

    private readonly LiveKitRooms owner;
    private readonly CallGroup group;
    private readonly LiveKitOptions options;
    private readonly ILiveKitMembership membership;
    private readonly LiveKitParticipantSelection selection;
    private readonly LiveKitTrackVisibility visibility;
    private readonly bool leaveWhenEmpty;
    private readonly bool data;
    private readonly LiveKitAdmittedParticipants admitted;
    private readonly ILogger logger;
    private readonly LiveKitRoomScope roomScope;
    private readonly Channel<RoomInput> inbox = Channel.CreateBounded<RoomInput>(new BoundedChannelOptions(InboxCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true
    });
    private readonly TaskCompletionSource<LiveKitRoomDisconnect> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Channel<LiveKitRoomEvent>> readers = [];
    private readonly object gate = new();
    private Task loop = Task.CompletedTask;
    private Task pump = Task.CompletedTask;
    private Task? leaving;

    // Published snapshots, read from any thread.
    private volatile LiveKitRoomState state = LiveKitRoomState.Joining;
    private volatile string sid;
    private volatile LiveKitParticipant localParticipant;
    private volatile IReadOnlyCollection<LiveKitParticipant> participantSnapshot = [];
    private volatile IReadOnlyCollection<LiveKitCall> callSnapshot = [];
    private volatile LiveKitRoomBroadcast? broadcastSnapshot;
    private long reconnectingSince = -1;

    // ---- loop state: touched only by the event loop ----
    private readonly Dictionary<string, LiveKitParticipant> participants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LiveKitCall> calls = new(StringComparer.Ordinal);
    private readonly HashSet<string> refused = new(StringComparer.Ordinal);
    private readonly HashSet<string> finished = new(StringComparer.Ordinal);
    private readonly HashSet<string> notSelectedLogged = new(StringComparer.Ordinal);
    private readonly HashSet<string> recorders = new(StringComparer.Ordinal);
    private bool everHadCall;
    private bool leavingOnLoop;
    private bool membershipEnded;
    private bool everyonePermitted;
    private bool mediaUp = true;
    private LiveKitRoomBroadcast? broadcast;
    private int broadcasts;

    // The participants the room selects, who may subscribe to a broadcast whether or not they are calls.
    private readonly HashSet<string> selectedParticipants = new(StringComparer.Ordinal);

    internal LiveKitRoom(
        LiveKitRooms owner,
        CallGroup group,
        LiveKitOptions options,
        ILiveKitMembership membership,
        LiveKitParticipantSelection selection,
        LiveKitTrackVisibility visibility,
        bool leaveWhenEmpty,
        bool data,
        LiveKitAdmittedParticipants admitted,
        ILogger logger)
    {
        this.data = data;
        this.owner = owner;
        this.group = group;
        this.options = options;
        this.membership = membership;
        this.selection = selection;
        this.visibility = visibility;
        this.leaveWhenEmpty = leaveWhenEmpty;
        this.admitted = admitted;
        this.logger = logger;
        Name = membership.Room.Name;
        sid = membership.Room.Sid;
        localParticipant = LiveKitParticipant.From(membership.LocalParticipant);
        roomScope = new LiveKitRoomScope(Name, () => sid);
        Codecs = HPD.Calls.Rtp.RtpAudioCodec.Combine(LiveKitMedia.AvailableOpus(options.Calls));
    }

    /// <summary>Gets the room name.</summary>
    public string Name { get; }

    /// <summary>Gets the room's server id (<c>RM_…</c>).</summary>
    public string Sid => sid;

    /// <summary>Gets the route of the room's calls (<see cref="LiveKitOptions.RouteName"/>).</summary>
    public string RouteName => options.RouteName;

    /// <summary>Gets this side's participant in the room.</summary>
    public LiveKitParticipant LocalParticipant => localParticipant;

    /// <summary>Gets the other participants in the room, whether or not they are calls.</summary>
    public IReadOnlyCollection<LiveKitParticipant> Participants => participantSnapshot;

    /// <summary>Gets the calls of the room that have not ended.</summary>
    public IReadOnlyCollection<LiveKitCall> Calls => callSnapshot;

    /// <summary>Gets the room's state.</summary>
    public LiveKitRoomState State => state;

    /// <summary>
    /// Gets a value indicating whether the room carries LiveKit data (<see cref="LiveKitOptions.Data"/>,
    /// <see cref="LiveKitJoinOptions.Data"/>): data messages, chat, transcriptions, and DTMF with phone participants.
    /// </summary>
    public bool DataEnabled => data;

    /// <summary>Gets how the membership ended, or null while it lasts.</summary>
    public LiveKitRoomDisconnect? Disconnect => completion.Task.IsCompletedSuccessfully ? completion.Task.Result : null;

    /// <summary>Gets a task that completes with how the membership ended.</summary>
    internal Task<LiveKitRoomDisconnect> Completion => completion.Task;

    /// <summary>Gets the room client membership.</summary>
    internal ILiveKitMembership Membership => membership;

    /// <summary>Gets the room's logger.</summary>
    internal ILogger Logger => logger;

    /// <summary>Gets the call options of the room's calls.</summary>
    internal LiveKitCallOptions CallOptions => options.Calls;

    /// <summary>Gets the logger factory of the calls' media sessions, or null.</summary>
    internal ILoggerFactory? LoggerFactory => options.LoggerFactory;

    /// <summary>Gets the codec set the calls encode and decode with.</summary>
    internal HPD.Audio.Codecs.IAudioCodecFactory Codecs { get; }

    /// <summary>Gets the server API client of the route, or null without an API key and secret.</summary>
    internal LiveKitServerClient? Server => owner.Server;

    /// <summary>Gets a value indicating whether calls remove their SIP participant when they end on this side.</summary>
    internal bool RemovesSipLegs => options.RemoveSipOnHangUp && owner.Server is not null;

    /// <summary>Gets how long a transfer target may ring: the route's dialing ringing timeout, or null for LiveKit's default.</summary>
    internal TimeSpan? TransferRingingTimeout => options.Sip?.RingingTimeout;

    /// <summary>Gets how long a completed transfer waits for the phone leg to leave before the call ends anyway.</summary>
    internal TimeSpan TransferHangUpWait => owner.TransferHangUpWait;

    /// <summary>Gets the clock of the route.</summary>
    internal TimeProvider TimeProvider => options.TimeProvider;

    /// <summary>Gets when the room started recovering its session, or null when it is not recovering.</summary>
    internal DateTimeOffset? ReconnectingSince
    {
        get
        {
            long ticks = Interlocked.Read(ref reconnectingSince);
            return ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Reads what happens in the room: participants joining, changing and leaving, active speakers
    /// (<see cref="LiveKitActiveSpeakersChangedEvent"/>), connection quality (<see cref="LiveKitConnectionQualityChangedEvent"/>),
    /// data messages that are not a call's (<see cref="LiveKitDataReceivedEvent"/>: from participants that are not calls,
    /// and without a sender when they came through the server API), DTMF packets that are not a phone call's
    /// (<see cref="LiveKitSipDtmfReceivedEvent"/>), chat messages (<see cref="LiveKitChatMessageReceivedEvent"/>),
    /// transcriptions (<see cref="LiveKitTranscriptionReceivedEvent"/>), and state changes; the sequence ends after
    /// <see cref="LiveKitRoomState.Left"/>. Any number of readers may read at once;
    /// each starts with the events after it started, and when a reader falls 256 events behind its oldest events are dropped.
    /// </summary>
    /// <param name="cancellationToken">Stops reading.</param>
    public async IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<LiveKitRoomEvent> reader = Channel.CreateBounded<LiveKitRoomEvent>(new BoundedChannelOptions(ReaderCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (readers)
        {
            if (state == LiveKitRoomState.Left)
            {
                yield break;
            }

            readers.Add(reader);
        }

        try
        {
            while (await reader.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.Reader.TryRead(out LiveKitRoomEvent? next))
                {
                    yield return next;
                }
            }
        }
        finally
        {
            lock (readers)
            {
                readers.Remove(reader);
            }
        }
    }

    /// <summary>
    /// Sets this side's participant attributes (merged into the current ones; an empty value removes one), and returns once
    /// the server accepted them.
    /// </summary>
    /// <param name="attributes">The attributes to set.</param>
    /// <param name="cancellationToken">Stops waiting for the server.</param>
    /// <exception cref="LiveKitRequestException">The server refused the update (the token lacks <c>canUpdateOwnMetadata</c>, or a size limit).</exception>
    /// <exception cref="ObjectDisposedException">The room was left.</exception>
    public async ValueTask SetAttributesAsync(IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        ObjectDisposedException.ThrowIf(state == LiveKitRoomState.Left, this);
        try
        {
            await membership.UpdateAttributesAsync(attributes, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (state == LiveKitRoomState.Left || membership.Disconnect is not null)
        {
            throw new ObjectDisposedException(nameof(LiveKitRoom), "The room was left.");
        }

        using (logger.BeginScope(roomScope))
        {
            LiveKitAudioLog.AttributesUpdated(logger, Name, attributes.Count);
        }
    }

    /// <summary>
    /// Sends a data message into the room (LiveKit <c>UserPacket</c>): to everyone, or to the participants named in
    /// <paramref name="to"/>. Receivers see this side as the sender. Reliable messages (the default) are ordered and
    /// retransmitted, and the call returns once the message is in the send buffer (waiting while the data channels open, and
    /// while the room recovers a lost session after many messages were queued); lossy ones are sent once and may be dropped.
    /// <see cref="LiveKitCall.SendDataAsync"/> sends to one call's participant.
    /// </summary>
    /// <param name="payload">The message bytes, copied before the call returns.</param>
    /// <param name="topic">A topic receivers can filter on, or null.</param>
    /// <param name="to">The identities to deliver to, or null (or empty) for everyone in the room.</param>
    /// <param name="reliable">Whether to send reliably (true) or lossily.</param>
    /// <param name="cancellationToken">Stops waiting; a reliable message not yet in the send buffer is not sent.</param>
    /// <exception cref="ArgumentException">The message is larger than the server accepts, or an identity is empty.</exception>
    /// <exception cref="InvalidOperationException">The room carries no data (<see cref="DataEnabled"/>), or its data channels could not be opened.</exception>
    /// <exception cref="ObjectDisposedException">The room was left.</exception>
    public async ValueTask SendDataAsync(
        ReadOnlyMemory<byte> payload,
        string? topic = null,
        IReadOnlyList<string>? to = null,
        bool reliable = true,
        CancellationToken cancellationToken = default)
    {
        if (!data)
        {
            throw new InvalidOperationException($"The room {Name} carries no data (LiveKitOptions.Data or LiveKitJoinOptions.Data is off).");
        }

        ObjectDisposedException.ThrowIf(state == LiveKitRoomState.Left, this);
        await membership.SendDataAsync(payload, topic, to, reliable, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a broadcast to the room: a <see cref="Call"/> that only sends, whose voice and pictures every selected participant and
    /// recorder may subscribe to, each encoded once. It returns once the broadcast's sound is published and can be sent.
    /// </summary>
    /// <remarks>One is open at a time. Hang it up, or dispose it, to unpublish its tracks; another can then be opened.</remarks>
    /// <param name="cancellationToken">Stops opening; what was opened is closed.</param>
    /// <exception cref="InvalidOperationException">A broadcast of the room is open.</exception>
    /// <exception cref="ObjectDisposedException">The room was left.</exception>
    /// <exception cref="CallException">The broadcast's sound could not be published.</exception>
    public async Task<LiveKitRoomBroadcast> OpenBroadcastAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LiveKitRoomBroadcast? opened = null;
        Exception? failure = null;
        var command = new CommandInput(async () =>
        {
            if (leavingOnLoop || membershipEnded)
            {
                return;
            }

            if (broadcast is not null)
            {
                failure = new InvalidOperationException($"A broadcast of the room {Name} is open: hang it up before opening another.");
                return;
            }

            var identity = new CallIdentity(
                options.RouteName,
                new CallParty { UserId = localParticipant.Identity, Uri = "livekit:" + Name },
                new CallParty { Uri = "livekit:" + Name });
            opened = broadcast = broadcastSnapshot = new LiveKitRoomBroadcast(this, ++broadcasts, identity, options.Calls, logger);
            using (logger.BeginScope(opened.LogScope))
            {
                LiveKitAudioLog.BroadcastOpened(logger, opened.Id, Name);
            }

            // The tracks are permitted before they exist.
            await UpdatePermissionsAsync().ConfigureAwait(false);
            opened.Start();
            if (!mediaUp)
            {
                opened.OnMediaStateChanged(false);
            }

            if (state == LiveKitRoomState.Reconnecting)
            {
                opened.OnRoomRecovering();
            }
        });

        try
        {
            await inbox.Writer.WriteAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(LiveKitRoom), "The room was left.");
        }

        await command.Done.Task.ConfigureAwait(false);
        if (failure is not null)
        {
            throw failure;
        }

        if (opened is null)
        {
            throw new ObjectDisposedException(nameof(LiveKitRoom), "The room was left.");
        }

        try
        {
            await opened.WaitForConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return opened;
    }

    /// <summary>Leaves the room: every call ends with <see cref="CallEnd.HungUp"/>, then the membership ends. Idempotent.</summary>
    /// <param name="cancellationToken">Stops waiting; the room is left anyway.</param>
    public ValueTask LeaveAsync(CancellationToken cancellationToken = default) => new(LeaveWithAsync(CallEnd.HungUp).WaitAsync(cancellationToken));

    /// <summary>Leaves the room (<see cref="LeaveAsync(CancellationToken)"/>).</summary>
    public ValueTask DisposeAsync() => new(LeaveWithAsync(CallEnd.HungUp));

    /// <inheritdoc />
    public override string ToString() => $"LiveKitRoom {{ Name = {Name}, Sid = {Sid}, State = {State}, Calls = {Calls.Count} }}";

    // ---- internal API ----

    /// <summary>Starts the room's loop: the first request makes the calls' tracks private, then the membership's events are processed.</summary>
    internal void Start()
    {
        using (logger.BeginScope(roomScope))
        {
            LiveKitAudioLog.RoomJoined(logger, Name, Sid, localParticipant.Identity, options.RouteName, membership.Room.NumParticipants > 0 ? (int)membership.Room.NumParticipants - 1 : 0);
        }

        SetState(LiveKitRoomState.Joined, null);
        loop = RunLoopAsync();
        pump = PumpAsync();
    }

    /// <summary>Leaves the room, ending every call with <paramref name="end"/>. Idempotent: later calls return the first leave.</summary>
    internal Task LeaveWithAsync(CallEnd end)
    {
        lock (gate)
        {
            return leaving ??= LeaveCoreAsync(end);
        }
    }

    /// <summary>
    /// Releases an ending call (from its closing): it leaves the room's calls, its track is unpublished, its participant is
    /// unsubscribed and not called again until they rejoin, and the permissions drop its grant. Never throws.
    /// </summary>
    internal async Task ReleaseAsync(LiveKitCall call)
    {
        var input = new ReleaseInput(call);
        try
        {
            await inbox.Writer.WriteAsync(input).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return;
        }

        await input.Done.Task.ConfigureAwait(false);
    }

    /// <summary>Releases a closing broadcast: its tracks are unpublished and the permissions drop them. Never throws.</summary>
    internal async Task ReleaseAsync(LiveKitRoomBroadcast ending)
    {
        var command = new CommandInput(() => OnReleaseAsync(ending));
        try
        {
            await inbox.Writer.WriteAsync(command).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return;
        }

        await command.Done.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the call <see cref="LiveKitDialer"/> places into this room: outbound, for the SIP participant LiveKit SIP is
    /// about to create with <paramref name="identity"/>. It is not part of the room until <see cref="BindDialedCallAsync"/>.
    /// </summary>
    internal LiveKitCall CreateDialedCall(string callId, string identity, CallParty to, CallParty from) =>
        new(
            callId,
            CallDirection.Outbound,
            this,
            new LiveKitParticipant(identity, "", null, LiveKitParticipantKind.Sip, new Dictionary<string, string>(StringComparer.Ordinal), null),
            new CallIdentity(options.RouteName, from, to),
            options.Calls,
            logger);

    /// <summary>
    /// Makes a dialed call part of the room before its SIP participant exists: the participant is bound to it when it appears
    /// (not admitted again), its microphone is subscribed, the call's track is private to it, and the call starts publishing.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The room was left.</exception>
    /// <exception cref="InvalidOperationException">A participant or call with the identity is already in the room.</exception>
    internal async Task BindDialedCallAsync(LiveKitCall call)
    {
        Exception? failure = null;
        bool bound = false;
        var command = new CommandInput(async () =>
        {
            string identity = call.Participant.Identity;
            if (leavingOnLoop || membershipEnded)
            {
                failure = new ObjectDisposedException(nameof(LiveKitRoom), "The room was left before the call could be placed into it.");
                return;
            }

            if (calls.ContainsKey(identity) || participants.ContainsKey(identity))
            {
                failure = new InvalidOperationException($"The room {Name} already has a participant '{identity}'.");
                return;
            }

            calls[identity] = call;
            everHadCall = true;
            bound = true;
            admitted.Add(identity);
            refused.Remove(identity);
            finished.Remove(identity);
            PublishCalls();
            using (logger.BeginScope(call.LogScope))
            {
                LiveKitAudioLog.CallBound(logger, call.Id, identity, "", LiveKitParticipantKind.Sip);
            }

            await UpdatePermissionsAsync().ConfigureAwait(false);
            await RefreshSubscriptionsAsync().ConfigureAwait(false);
            call.Start();
            if (!mediaUp)
            {
                call.OnMediaStateChanged(false);
            }
        });

        try
        {
            await inbox.Writer.WriteAsync(command).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(LiveKitRoom), "The room was left before the call could be placed into it.");
        }

        await command.Done.Task.ConfigureAwait(false);
        if (failure is not null)
        {
            throw failure;
        }

        if (!bound)
        {
            throw new ObjectDisposedException(nameof(LiveKitRoom), "The room was left before the call could be placed into it.");
        }
    }

    /// <summary>Gets the remote tracks of a participant that arrive now.</summary>
    internal IEnumerable<LiveKitRemoteTrack> RemoteTracksOf(string identity) =>
        membership.RemoteTracks.Where(track => string.Equals(track.ParticipantIdentity, identity, StringComparison.Ordinal));

    // ---- the loop ----

    private async Task PumpAsync()
    {
        await Task.Yield();
        try
        {
            await foreach (LiveKitRoomEvent next in membership.ReadEventsAsync(CancellationToken.None).ConfigureAwait(false))
            {
                await inbox.Writer.WriteAsync(new MembershipInput(next)).ConfigureAwait(false);
            }

            // The membership ended; its last event may have been dropped when its queue was full.
            await inbox.Writer.WriteAsync(new MembershipEndedInput()).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task RunLoopAsync()
    {
        await Task.Yield();
        using IDisposable? scope = logger.BeginScope(roomScope);
        await UpdatePermissionsAsync().ConfigureAwait(false);
        ChannelReader<RoomInput> reader = inbox.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out RoomInput? input))
            {
                try
                {
                    await ProcessAsync(input).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // The loop outlives any one input; a failure is logged and the next input is processed.
                    LiveKitAudioLog.RoomRequestFailed(logger, Name, input.GetType().Name, exception);
                }
                finally
                {
                    (input as ReleaseInput)?.Done.TrySetResult();
                    (input as CommandInput)?.Done.TrySetResult();
                }

                if (membershipEnded && calls.Count == 0 && broadcast is null)
                {
                    inbox.Writer.TryComplete();
                }
            }
        }

        // Releases that arrived after the loop finished have nothing left to do.
        while (reader.TryRead(out RoomInput? late))
        {
            (late as ReleaseInput)?.Done.TrySetResult();
            (late as CommandInput)?.Done.TrySetResult();
        }

        // The membership ended and every call is released: the room is done, however it ended.
        await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await membership.DisposeAsync().ConfigureAwait(false);
        owner.OnRoomLeft(this);
    }

    private ValueTask ProcessAsync(RoomInput input) => input switch
    {
        MembershipInput { Event: var next } => OnMembershipEventAsync(next),
        MembershipEndedInput => OnMembershipEndedAsync(membership.Disconnect ?? new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ReconnectFailed, LiveKitDisconnectReason.Unknown, null, "The membership ended.")),
        ReleaseInput release => OnReleaseAsync(release.Call),
        CommandInput command => command.Action(),
        _ => ValueTask.CompletedTask
    };

    private async ValueTask OnMembershipEventAsync(LiveKitRoomEvent next)
    {
        switch (next)
        {
            case LiveKitParticipantJoinedEvent joined:
                await OnParticipantAsync(joined.Participant, joined: true, alreadyPresent: joined.AlreadyPresent).ConfigureAwait(false);
                break;
            case LiveKitParticipantUpdatedEvent updated:
                await OnParticipantAsync(updated.Participant, joined: false, alreadyPresent: false).ConfigureAwait(false);
                break;
            case LiveKitParticipantRejoinedEvent rejoined:
                await OnParticipantAsync(rejoined.Participant, joined: false, alreadyPresent: false).ConfigureAwait(false);
                break;
            case LiveKitParticipantLeftEvent left:
                await OnParticipantLeftAsync(left.Participant, left.Reason).ConfigureAwait(false);
                break;
            case LiveKitRemoteTrackSubscribedEvent subscribed:
                if (calls.TryGetValue(subscribed.Track.ParticipantIdentity, out LiveKitCall? receiving))
                {
                    receiving.OnTrackSubscribed(subscribed.Track);
                }

                break;
            case LiveKitRemoteTrackUnsubscribedEvent unsubscribed:
                if (calls.TryGetValue(unsubscribed.Track.ParticipantIdentity, out LiveKitCall? losing))
                {
                    losing.OnTrackUnsubscribed(unsubscribed.Track, unsubscribed.Reason);
                }

                break;
            case LiveKitTrackRefusedEvent refusedTrack:
                if (calls.TryGetValue(refusedTrack.ParticipantIdentity, out LiveKitCall? encrypted))
                {
                    encrypted.OnTrackRefused(refusedTrack.Track, refusedTrack.Refusal);
                }

                break;
            case LiveKitSubscriptionFailedEvent failed:
                if (failed.ParticipantIdentity is { } failedIdentity && calls.TryGetValue(failedIdentity, out LiveKitCall? failing))
                {
                    failing.OnSubscriptionFailed(failed.TrackSid, failed.Error);
                }

                break;
            case LiveKitActiveSpeakersChangedEvent speakers:
                foreach (LiveKitSpeaker speaker in speakers.Speakers)
                {
                    if (speaker.Identity is { } identity && calls.TryGetValue(identity, out LiveKitCall? speaking))
                    {
                        speaking.SetSpeaking(speaker.Active);
                    }
                }

                Emit(speakers);
                break;
            case LiveKitConnectionQualityChangedEvent quality:
                foreach (LiveKitParticipantQuality update in quality.Updates)
                {
                    if (update.Identity is { } identity && calls.TryGetValue(identity, out LiveKitCall? rated))
                    {
                        rated.SetQuality(update.Quality);
                    }
                }

                Emit(quality);
                break;
            case LiveKitLocalTrackUnpublishedEvent unpublished:
                foreach (LiveKitCall call in calls.Values)
                {
                    if (call.Cids.Contains(unpublished.Track.Cid, StringComparer.Ordinal))
                    {
                        using (logger.BeginScope(call.LogScope))
                        {
                            LiveKitAudioLog.CallTrackUnpublishedByServer(logger, call.Id, unpublished.Track.Sid);
                        }

                        call.OnTrackUnpublishedByServer(unpublished.Track);
                        break;
                    }
                }

                if (broadcast is { } unpublishedFrom && unpublishedFrom.Cids.Contains(unpublished.Track.Cid, StringComparer.Ordinal))
                {
                    unpublishedFrom.OnTrackUnpublishedByServer(unpublished.Track);
                }

                break;
            case LiveKitRemoteTrackMutedEvent muted:
                if (calls.TryGetValue(muted.Track.ParticipantIdentity, out LiveKitCall? hushed))
                {
                    hushed.OnTrackMuted(muted.Track);
                }

                break;
            case LiveKitTrackStreamStateChangedEvent stream:
                if (stream.ParticipantIdentity is { } streamer && calls.TryGetValue(streamer, out LiveKitCall? held))
                {
                    held.OnStreamState(stream.TrackSid, stream.Paused);
                }

                break;
            case LiveKitLocalParticipantUpdatedEvent local:
                localParticipant = LiveKitParticipant.From(local.Participant);
                break;
            case LiveKitRoomUpdatedEvent room:
                if (!string.IsNullOrEmpty(room.Room.Sid))
                {
                    sid = room.Room.Sid;
                }

                break;
            case LiveKitLocalTrackRepublishedEvent republished:
                foreach (LiveKitCall call in calls.Values)
                {
                    if (call.Cids.Contains(republished.Track.Cid, StringComparer.Ordinal))
                    {
                        call.OnTrackRepublished(republished.Track);
                        break;
                    }
                }

                if (broadcast is { } republishedOn && republishedOn.Cids.Contains(republished.Track.Cid, StringComparer.Ordinal))
                {
                    republishedOn.OnTrackRepublished(republished.Track);
                }

                break;
            case LiveKitLocalTrackBackupStartedEvent backup:
                foreach (LiveKitCall call in calls.Values)
                {
                    if (call.Cids.Contains(backup.Track.Cid, StringComparer.Ordinal))
                    {
                        call.OnBackupStarted(backup.Track);
                        break;
                    }
                }

                if (broadcast is { } seen && seen.Cids.Contains(backup.Track.Cid, StringComparer.Ordinal))
                {
                    seen.OnBackupStarted(backup.Track);
                }

                break;
            case LiveKitLocalTrackWatchedChangedEvent watched:
                foreach (LiveKitCall call in calls.Values)
                {
                    if (call.Cids.Contains(watched.Track.Cid, StringComparer.Ordinal))
                    {
                        call.OnTrackWatchedChanged(watched.Track);
                        break;
                    }
                }

                if (broadcast is { } shown && shown.Cids.Contains(watched.Track.Cid, StringComparer.Ordinal))
                {
                    shown.OnTrackWatchedChanged(watched.Track);
                }

                break;
            case LiveKitMediaStateChangedEvent media:
                bool up = media.State == HPD.Media.WebRTC.WebRtcPeerConnectionState.Connected;
                if (up != mediaUp)
                {
                    mediaUp = up;
                    foreach (LiveKitCall call in calls.Values)
                    {
                        call.OnMediaStateChanged(up);
                    }

                    broadcast?.OnMediaStateChanged(up);
                }

                break;
            case LiveKitDataReceivedEvent received:
                if (received.Message.SenderIdentity is { } sender && calls.TryGetValue(sender, out LiveKitCall? messaged))
                {
                    messaged.OnData(received.Message);
                }
                else
                {
                    Emit(received);
                }

                break;
            case LiveKitSipDtmfReceivedEvent dtmf:
                OnSipDtmf(dtmf);
                break;
            case LiveKitChatMessageReceivedEvent or LiveKitTranscriptionReceivedEvent:
                Emit(next);
                break;
            case LiveKitMembershipRecoveringEvent:
                OnRecovering();
                break;
            case LiveKitMembershipRecoveredEvent:
                OnRecovered();
                break;
            case LiveKitConnectionStateChangedEvent { State: LiveKitRoomConnectionState.Disconnected, Disconnect: { } disconnect }:
                await OnMembershipEndedAsync(disconnect).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>A phone participant's key goes to their call; any other <c>sip_dtmf</c> packet is a room event.</summary>
    private void OnSipDtmf(LiveKitSipDtmfReceivedEvent dtmf)
    {
        if (dtmf.SenderIdentity is { } sender && calls.TryGetValue(sender, out LiveKitCall? call))
        {
            if (call.IsPhoneCall)
            {
                call.OnSipDtmf(dtmf.Code, dtmf.Digit);
                return;
            }

            LiveKitAudioLog.CallDtmfIgnored(logger, sender, $"{call.Participant.Kind} participants have no phone keys; reported as a room event.");
        }

        Emit(dtmf);
    }

    private async ValueTask OnParticipantAsync(LiveKitParticipantInfo info, bool joined, bool alreadyPresent)
    {
        if (string.IsNullOrEmpty(info.Identity))
        {
            return;
        }

        LiveKitParticipant participant = LiveKitParticipant.From(info);
        bool known = participants.TryGetValue(participant.Identity, out LiveKitParticipant? previous);
        participants[participant.Identity] = participant;
        PublishParticipants();
        if (joined || !known)
        {
            Emit(new LiveKitRoomParticipantJoinedEvent(participant, alreadyPresent));
        }
        else if (!previous!.SameAs(participant))
        {
            Emit(new LiveKitRoomParticipantChangedEvent(participant));
        }

        bool audienceChanged = participant.Kind == LiveKitParticipantKind.Egress && recorders.Add(participant.Identity);
        audienceChanged |= (Selected(participant) ? selectedParticipants.Add(participant.Identity) : selectedParticipants.Remove(participant.Identity)) &&
            broadcast is not null;
        if (audienceChanged)
        {
            await UpdatePermissionsAsync().ConfigureAwait(false);
        }

        if (calls.TryGetValue(participant.Identity, out LiveKitCall? call))
        {
            if (previous is null || !previous.SameAs(participant))
            {
                call.OnParticipantChanged(participant);
            }

            return;
        }

        await ConsiderAsync(participant).ConfigureAwait(false);
    }

    /// <summary>Admits a participant's call when the participant is selected and not refused, finished or already a call.</summary>
    private async ValueTask ConsiderAsync(LiveKitParticipant participant)
    {
        string identity = participant.Identity;
        if (leavingOnLoop || membershipEnded || calls.ContainsKey(identity) || refused.Contains(identity) || finished.Contains(identity))
        {
            return;
        }

        if (!selectedParticipants.Contains(identity))
        {
            if (notSelectedLogged.Add(identity))
            {
                LiveKitAudioLog.ParticipantNotSelected(logger, identity, participant.Kind);
            }

            return;
        }

        string callId = LiveKitMedia.CallId(Name, identity);
        var scope = new LiveKitCallScope(callId, options.RouteName, CallDirection.Inbound);
        LiveKitCall call;
        using (logger.BeginScope(scope))
        {
            LiveKitAudioLog.ParticipantSelected(logger, identity, participant.Kind, callId);
            try
            {
                call = await group.AdmitAsync(callId, options.RouteName, _ => Task.FromResult(CreateCall(callId, participant)), CancellationToken.None).ConfigureAwait(false);
            }
            catch (CallException exception) when (exception.Reason is CallFailure.Busy or CallFailure.InvalidState)
            {
                refused.Add(identity);
                LiveKitAudioLog.ParticipantRefused(logger, identity, exception.Message);
                return;
            }
            catch (ObjectDisposedException)
            {
                // The host or the rooms stopped; the room is about to be left.
                return;
            }

            calls[identity] = call;
            everHadCall = true;
            admitted.Add(identity);
            PublishCalls();
            LiveKitAudioLog.CallBound(logger, callId, identity, participant.Sid, participant.Kind);
        }

        // The call's track is private before it exists, and the participant's microphone is subscribed.
        await UpdatePermissionsAsync().ConfigureAwait(false);
        await RefreshSubscriptionsAsync().ConfigureAwait(false);
        call.Start();
        if (!mediaUp)
        {
            call.OnMediaStateChanged(false);
        }
    }

    private bool Selected(LiveKitParticipant participant)
    {
        try
        {
            return selection.Selects(participant);
        }
        catch (Exception exception)
        {
            LiveKitAudioLog.RoomRequestFailed(logger, Name, "the participant selection predicate", exception);
            return false;
        }
    }

    private LiveKitCall CreateCall(string callId, LiveKitParticipant participant)
    {
        var identity = new CallIdentity(
            options.RouteName,
            LiveKitMedia.From(participant),
            LiveKitMedia.To(participant, localParticipant.Identity, Name));
        return new LiveKitCall(callId, CallDirection.Inbound, this, participant, identity, options.Calls, logger);
    }

    private async ValueTask OnParticipantLeftAsync(LiveKitParticipantInfo info, LiveKitDisconnectReason reason)
    {
        string identity = info.Identity;
        LiveKitParticipant participant = participants.Remove(identity, out LiveKitParticipant? last) ? last : LiveKitParticipant.From(info);
        PublishParticipants();
        Emit(new LiveKitRoomParticipantLeftEvent(participant, reason));

        // Refused and finished participants may become calls again once they rejoin.
        refused.Remove(identity);
        finished.Remove(identity);
        notSelectedLogged.Remove(identity);
        bool wasAudience = selectedParticipants.Remove(identity) && broadcast is not null;
        if (recorders.Remove(identity) || wasAudience)
        {
            await UpdatePermissionsAsync().ConfigureAwait(false);
        }

        if (calls.TryGetValue(identity, out LiveKitCall? call))
        {
            LiveKitCallEnding ending = LiveKitCallEndings.ForParticipantLeft(reason);
            using (logger.BeginScope(call.LogScope))
            {
                LiveKitAudioLog.CallParticipantLeft(logger, call.Id, identity, reason, ending.End);
            }

            call.OnParticipantLeft(ending, $"The participant left the room ({reason}).");
        }
    }

    private ValueTask OnMembershipEndedAsync(LiveKitRoomDisconnect disconnect)
    {
        if (membershipEnded)
        {
            return ValueTask.CompletedTask;
        }

        membershipEnded = true;
        Interlocked.Exchange(ref reconnectingSince, -1);
        if (calls.Count > 0 && !leavingOnLoop)
        {
            LiveKitCallEnding ending = LiveKitCallEndings.ForMembershipEnded(disconnect);
            LiveKitAudioLog.CallsEndedWithRoom(logger, Name, disconnect.Kind, disconnect.Reason, calls.Count, ending.End);
            string message = $"The room membership ended ({disconnect.Kind}, {disconnect.Reason}): {disconnect.Message}";
            bool roomGone = LiveKitCallEndings.RoomIsGone(disconnect);
            foreach (LiveKitCall call in calls.Values)
            {
                if (roomGone)
                {
                    call.OnRoomGone();
                }

                call.EndWith(ending, message);
            }
        }

        if (broadcast is not null && !leavingOnLoop)
        {
            broadcast.EndWith(
                LiveKitCallEndings.ForMembershipEnded(disconnect),
                $"The room membership ended ({disconnect.Kind}, {disconnect.Reason}): {disconnect.Message}");
        }

        LiveKitAudioLog.RoomLeft(logger, Name, disconnect.Kind, disconnect.Reason);
        SetState(LiveKitRoomState.Left, disconnect);
        completion.TrySetResult(disconnect);
        lock (readers)
        {
            foreach (Channel<LiveKitRoomEvent> reader in readers)
            {
                reader.Writer.TryComplete();
            }
        }

        return ValueTask.CompletedTask;
    }

    private async ValueTask OnReleaseAsync(LiveKitCall call)
    {
        string identity = call.Participant.Identity;
        if (!calls.TryGetValue(identity, out LiveKitCall? current) || !ReferenceEquals(current, call))
        {
            return;
        }

        calls.Remove(identity);
        admitted.Remove(identity);
        PublishCalls();
        if (membershipEnded || leavingOnLoop)
        {
            return;
        }

        bool present = participants.ContainsKey(identity);
        if (present)
        {
            // The conversation is over: the participant is not called again until they leave and rejoin.
            finished.Add(identity);
        }

        using (logger.BeginScope(call.LogScope))
        {
            LiveKitAudioLog.CallReleased(logger, call.Id, call.End ?? CallEnd.HungUp, identity);
            await UnpublishAsync(call.Id, call.Cids).ConfigureAwait(false);
        }

        await UpdatePermissionsAsync().ConfigureAwait(false);
        if (present)
        {
            await RefreshSubscriptionsAsync().ConfigureAwait(false);
        }

        if (leaveWhenEmpty && everHadCall && calls.Count == 0)
        {
            LiveKitAudioLog.RoomLeavingEmpty(logger, Name);
            leavingOnLoop = true;
            _ = LeaveWithAsync(CallEnd.HungUp);
        }
    }

    private async ValueTask OnReleaseAsync(LiveKitRoomBroadcast ending)
    {
        if (!ReferenceEquals(broadcast, ending))
        {
            return;
        }

        broadcast = broadcastSnapshot = null;
        if (membershipEnded || leavingOnLoop)
        {
            return;
        }

        using (logger.BeginScope(ending.LogScope))
        {
            LiveKitAudioLog.CallReleased(logger, ending.Id, ending.End ?? CallEnd.HungUp, localParticipant.Identity);
            await UnpublishAsync(ending.Id, ending.Cids).ConfigureAwait(false);
        }

        await UpdatePermissionsAsync().ConfigureAwait(false);
    }

    // Every track that was published or asked for, the one still waiting for the server included.
    private async ValueTask UnpublishAsync(string callId, IReadOnlyList<string> cids)
    {
        try
        {
            foreach (LiveKitLocalTrack track in membership.PublishedTracks.Where(candidate => cids.Contains(candidate.Cid, StringComparer.Ordinal)).ToArray())
            {
                if (!track.IsUnpublished)
                {
                    await membership.UnpublishTrackAsync(track, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            LiveKitAudioLog.CallReleaseFailed(logger, callId, exception);
        }
    }

    private void OnRecovering()
    {
        if (state != LiveKitRoomState.Joined)
        {
            return;
        }

        Interlocked.Exchange(ref reconnectingSince, options.TimeProvider.GetUtcNow().UtcTicks);
        LiveKitAudioLog.RoomReconnecting(logger, Name, calls.Count);
        SetState(LiveKitRoomState.Reconnecting, null);
        foreach (LiveKitCall call in calls.Values)
        {
            call.OnRoomRecovering();
        }

        broadcast?.OnRoomRecovering();
    }

    private void OnRecovered()
    {
        if (state != LiveKitRoomState.Reconnecting)
        {
            return;
        }

        Interlocked.Exchange(ref reconnectingSince, -1);
        LiveKitAudioLog.RoomReconnected(logger, Name, calls.Count);
        SetState(LiveKitRoomState.Joined, null);
        foreach (LiveKitCall call in calls.Values)
        {
            call.OnRoomRecovered();
        }

        broadcast?.OnRoomRecovered();
    }

    /// <summary>
    /// Sends who may subscribe to this side's tracks: with <see cref="LiveKitTrackVisibility.Private"/> each call's participant
    /// its own call's track and every recorder all tracks; with <see cref="LiveKitTrackVisibility.Room"/> everyone.
    /// </summary>
    private async ValueTask UpdatePermissionsAsync()
    {
        if (membershipEnded)
        {
            return;
        }

        LiveKitSubscriptionPermissions permissions;
        if (visibility == LiveKitTrackVisibility.Room)
        {
            if (everyonePermitted)
            {
                return;
            }

            permissions = LiveKitSubscriptionPermissions.Everyone;
        }
        else
        {
            var grants = new List<LiveKitTrackPermission>(calls.Count + recorders.Count);
            IReadOnlyList<string> everyones = broadcast?.Cids ?? [];
            foreach (LiveKitCall call in calls.Values)
            {
                if (!recorders.Contains(call.Participant.Identity))
                {
                    grants.Add(new LiveKitTrackPermission(call.Participant.Identity, AllTracks: false, [.. call.Cids, .. everyones]));
                }
            }

            // A selected participant without a call (refused, or hung up on) watches the broadcast too.
            if (broadcast is not null)
            {
                foreach (string identity in selectedParticipants)
                {
                    if (!calls.ContainsKey(identity) && !recorders.Contains(identity))
                    {
                        grants.Add(new LiveKitTrackPermission(identity, AllTracks: false, everyones));
                    }
                }
            }

            foreach (string recorder in recorders)
            {
                grants.Add(new LiveKitTrackPermission(recorder, AllTracks: true, []));
            }

            permissions = new LiveKitSubscriptionPermissions(AllParticipants: false, grants);
        }

        try
        {
            await membership.SetSubscriptionPermissionsAsync(permissions, CancellationToken.None).ConfigureAwait(false);
            everyonePermitted = visibility == LiveKitTrackVisibility.Room;
            LiveKitAudioLog.PermissionsUpdated(logger, Name, calls.Count, recorders.Count, visibility);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            LiveKitAudioLog.RoomRequestFailed(logger, Name, "setting the track permissions", exception);
        }
    }

    private async ValueTask RefreshSubscriptionsAsync()
    {
        if (membershipEnded)
        {
            return;
        }

        try
        {
            await membership.RefreshSubscriptionsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException exception)
        {
            LiveKitAudioLog.RoomRequestFailed(logger, Name, "updating the subscriptions", exception);
        }
    }

    private async Task LeaveCoreAsync(CallEnd end)
    {
        await Task.Yield();
        LiveKitCall[] ending;
        var stopAdmitting = new CommandInput(() =>
        {
            leavingOnLoop = true;
            return ValueTask.CompletedTask;
        });
        try
        {
            await inbox.Writer.WriteAsync(stopAdmitting).ConfigureAwait(false);
            await stopAdmitting.Done.Task.ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }

        // No call is admitted and no broadcast opened from here on, so this is every one the room has.
        ending = [.. callSnapshot];
        Task broadcastEnding = broadcastSnapshot?.HangUpAsync(end).AsTask() ?? Task.CompletedTask;
        await Task.WhenAll(ending.Select(call => call.HangUpAsync(end).AsTask()).Append(broadcastEnding)).ConfigureAwait(false);
        try
        {
            await membership.LeaveAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
        }

        // The membership's end reaches the loop as its last event (or the pump's end); the loop then releases the membership.
        await completion.Task.ConfigureAwait(false);
        await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void SetState(LiveKitRoomState next, LiveKitRoomDisconnect? disconnect)
    {
        state = next;
        Emit(new LiveKitRoomStateChangedEvent(next, disconnect));
    }

    private void Emit(LiveKitRoomEvent next)
    {
        lock (readers)
        {
            foreach (Channel<LiveKitRoomEvent> reader in readers)
            {
                reader.Writer.TryWrite(next);
            }
        }
    }

    private void PublishParticipants() => participantSnapshot = [.. participants.Values];

    private void PublishCalls() => callSnapshot = [.. calls.Values];

    private abstract record RoomInput;

    private sealed record MembershipInput(LiveKitRoomEvent Event) : RoomInput;

    private sealed record MembershipEndedInput : RoomInput;

    private sealed record ReleaseInput(LiveKitCall Call) : RoomInput
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record CommandInput(Func<ValueTask> Action) : RoomInput
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// The identities whose calls are running in a room, read by the room client's subscription selector (on its own loop) and
/// written by the room's loop: only admitted participants' microphones are subscribed.
/// </summary>
internal sealed class LiveKitAdmittedParticipants
{
    private readonly ConcurrentDictionary<string, byte> identities = new(StringComparer.Ordinal);

    public bool Contains(string identity) => identities.ContainsKey(identity);

    public void Add(string identity) => identities.TryAdd(identity, 0);

    public void Remove(string identity) => identities.TryRemove(identity, out _);
}
