using System.Diagnostics;
using System.Threading.Channels;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.LiveKit;

/// <summary>
/// The protocol state machine of one room membership (design T-S9 section 6.3). One ordered event loop processes, in
/// arrival order, the signal responses, the peer connection's events, timers, and the commands of the public API; every
/// field below the loop marker is touched only by it. No application code runs on the loop except the caller's
/// subscription selectors (predicates). Events leave through a bounded channel; snapshots are published for readers on
/// other threads.
/// </summary>
/// <remarks>
/// Everything a session recovery needs is kept here: the last offer and answer, the participant id, the published tracks
/// by cid, the subscriptions, the permissions, and the refreshed token. Signal loss, a peer connection that stays
/// disconnected or fails, and the server's resume or reconnect requests all start a recovery
/// (<c>LiveKitRoomEngine.Recovery.cs</c>, design section 6.4): resume attempts and full rejoins, backing off, until the
/// session is back or <see cref="LiveKitRoomOptions.ReconnectTimeout"/> ends the membership. Messages and events of a signal
/// or peer connection that was replaced are dropped by their source.
/// </remarks>
internal sealed partial class LiveKitRoomEngine : IAsyncDisposable
{
    private const int InboxCapacity = 1024;

    private readonly LiveKitRoomOptions options;
    private readonly ILogger logger;
    private readonly LiveKitMetrics metrics;
    private readonly Channel<Input> inbox = Channel.CreateBounded<Input>(new BoundedChannelOptions(InboxCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true
    });
    private readonly Channel<LiveKitRoomEvent> events;
    private readonly TaskCompletionSource<LiveKitRoomDisconnect> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> pumps = [];
    private volatile LiveKitSignalClient signal;
    private volatile WebRtcPeerConnection peer;
    private volatile TaskCompletionSource mediaReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task loop = Task.CompletedTask;
    private IDisposable? scope;
    private long droppedEvents;

    // Published snapshots, read from any thread.
    private volatile LiveKitRoomConnectionState publishedState = LiveKitRoomConnectionState.Connecting;
    private volatile LiveKitRoomDisconnect? publishedDisconnect;
    private volatile LiveKitRoomInfo publishedRoom;
    private volatile LiveKitParticipantInfo publishedLocal;
    private volatile IReadOnlyList<LiveKitParticipantInfo> publishedParticipants = [];
    private volatile IReadOnlyList<LiveKitLocalTrack> publishedTracks = [];
    private volatile IReadOnlyList<LiveKitRemoteTrack> publishedRemoteTracks = [];

    // ---- loop state: touched only by the event loop (and by StartAsync before the loop runs) ----
    private LiveKitRoomConnectionState state = LiveKitRoomConnectionState.Connecting;
    private LiveKitParticipantInfo local;
    private LiveKitRoomInfo room;
    private readonly Dictionary<string, RemoteParticipant> participants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> identityBySid = new(StringComparer.Ordinal);
    private readonly RetiredSids retiredSids = new();
    private readonly Dictionary<string, RemoteTrackState> remoteTracks = new(StringComparer.Ordinal);
    private Dictionary<string, string> midToTrack = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalTrackState> localTracks = new(StringComparer.Ordinal);
    private LiveKitSubscriptionPermissions? permissions;
    private LiveKitSubscriptions subscriptions;
    private SessionDescription? lastOffer;
    private SessionDescription? lastAnswer;
    private string? refreshedToken;
    private ClientConfiguration? clientConfiguration;
    private int pingInterval;
    private int pingTimeout;
    private bool loopEnded;

    private LiveKitRoomEngine(LiveKitRoomOptions options, LiveKitSignalClient signal, WebRtcPeerConnection peer, JoinResponse join, ILogger logger)
    {
        this.options = options;
        this.signal = signal;
        this.peer = peer;
        this.logger = logger;
        metrics = LiveKitMetrics.Get(options.MeterFactory);
        subscriptions = options.Subscriptions;
        // Data events have room of their own (DataReceiveCapacity), held by credits the pumps take before reading.
        events = Channel.CreateBounded<LiveKitRoomEvent>(new BoundedChannelOptions(options.EventCapacity + (options.Data ? options.DataReceiveCapacity : 0))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
        JoinResponse = join;
        room = LiveKitModelMapping.ToRoomInfo(join.Room);
        local = LiveKitModelMapping.ToParticipantInfo(join.Participant ?? new ParticipantInfo());
        publishedRoom = room;
        publishedLocal = local;
        clientConfiguration = join.ClientConfiguration;
        pingInterval = join.PingInterval;
        pingTimeout = join.PingTimeout;
    }

    /// <summary>Gets the join response the membership started from (the latest one after a full rejoin).</summary>
    public JoinResponse JoinResponse { get; private set; }

    /// <summary>Gets the connection state.</summary>
    public LiveKitRoomConnectionState State => publishedState;

    /// <summary>Gets the current peer connection's state (a full rejoin replaces the connection).</summary>
    public WebRtcPeerConnectionState MediaState => peer.State;

    /// <summary>Gets how the membership ended, or null while it lasts.</summary>
    public LiveKitRoomDisconnect? Disconnect => publishedDisconnect;

    /// <summary>Gets the room.</summary>
    public LiveKitRoomInfo Room => publishedRoom;

    /// <summary>Gets this side's participant.</summary>
    public LiveKitParticipantInfo LocalParticipant => publishedLocal;

    /// <summary>Gets the other participants.</summary>
    public IReadOnlyList<LiveKitParticipantInfo> Participants => publishedParticipants;

    /// <summary>Gets this side's tracks: published ones and ones waiting for the server.</summary>
    public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => publishedTracks;

    /// <summary>Gets the remote tracks arriving now.</summary>
    public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => publishedRemoteTracks;

    /// <summary>Gets the events dropped because the event queue was full.</summary>
    public long DroppedEvents => Interlocked.Read(ref droppedEvents);

    /// <summary>Gets the current peer connection (a full rejoin replaces it).</summary>
    public WebRtcPeerConnection Peer => peer;

    /// <summary>
    /// Gets the bandwidth estimate of the current peer connection's transport, or null while that peer connection is not connected: new, connecting,
    /// failed or closed (a full rejoin closes the old one and starts the new one connecting, so there is no estimate between them).
    /// </summary>
    public RtpBandwidthEstimate? Bandwidth
    {
        get
        {
            WebRtcPeerConnection current = peer;
            return current.State is WebRtcPeerConnectionState.Connected or WebRtcPeerConnectionState.Disconnected ? current.Transport.Bandwidth : null;
        }
    }

    /// <summary>Gets whether the current peer connection's transport finds the path to this side limited; false while it is not connected.</summary>
    public bool IsReceiveBandwidthLimited
    {
        get
        {
            WebRtcPeerConnection current = peer;
            return current.State is WebRtcPeerConnectionState.Connected or WebRtcPeerConnectionState.Disconnected &&
                current.Transport.Statistics.IsReceiveBandwidthLimited;
        }
    }

    /// <summary>Gets the current signal connection (every recovery replaces it).</summary>
    public LiveKitSignalClient Signal => signal;

    /// <summary>Gets a task that completes with how the membership ended.</summary>
    public Task<LiveKitRoomDisconnect> Completion => completion.Task;

    /// <summary>Gets the event reader.</summary>
    public ChannelReader<LiveKitRoomEvent> Events => events.Reader;

    /// <summary>
    /// Joins: connects the signal connection, creates the peer connection from the join response, reports the
    /// participants already present, subscribes as selected, starts the first negotiation, and starts the event loop.
    /// </summary>
    /// <exception cref="LiveKitJoinException">The join failed.</exception>
    public static async Task<LiveKitRoomEngine> StartAsync(LiveKitRoomOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ILogger logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(LiveKitLog.RoomCategory);
        LiveKitMetrics metrics = LiveKitMetrics.Get(options.MeterFactory);
        using Activity? activity = LiveKitMetrics.ActivitySource.StartActivity(LiveKitMetrics.JoinActivityName, ActivityKind.Client);
        activity?.SetTag("server.address", options.Url.Host);
        metrics.MoveRoom(null, "connecting");
        LiveKitSignalClient? signal = null;
        WebRtcPeerConnection? peer = null;
        try
        {
            signal = await LiveKitSignalClient.ConnectAsync(SignalOptions(options, options.Token), CreateJoinRequest(options), cancellationToken).ConfigureAwait(false);
            JoinResponse join = signal.FirstResponse.Join!;
            peer = CreatePeerConnection(options, join.IceServers, join.ClientConfiguration, logger);
            var engine = new LiveKitRoomEngine(options, signal, peer, join, logger);
            await engine.JoinAsync().ConfigureAwait(false);
            activity?.SetTag("livekit.room", engine.room.Name);
            activity?.SetTag("livekit.room.sid", engine.room.Sid);
            activity?.SetTag("livekit.participant.sid", engine.local.Sid);
            metrics.MoveRoom("connecting", "connected");
            return engine;
        }
        catch (Exception exception)
        {
            metrics.MoveRoom("connecting", null);
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            if (peer is not null)
            {
                await peer.DisposeAsync().ConfigureAwait(false);
            }

            if (signal is not null)
            {
                await signal.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>Reads the events in order until the membership ended and every event was read.</summary>
    public async IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChannelReader<LiveKitRoomEvent> reader = events.Reader;
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out LiveKitRoomEvent? next))
            {
                OnEventRead(next);
                yield return next;
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the event loop and returns its result. With <paramref name="whenConnected"/>, a command
    /// that arrives while the session is being recovered waits until it is recovered (it needs the server).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended before the command ran.</exception>
    public async Task<T> InvokeAsync<T>(Func<ValueTask<T>> action, CancellationToken cancellationToken, bool whenConnected = false)
    {
        var command = new Command<T>(action, abandonedResult: default, abandonSucceeds: false) { WhenConnected = whenConnected };
        await PostAsync(command, cancellationToken).ConfigureAwait(false);
        return await command.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until media is connected: the current peer connection connected (ICE selected a pair and DTLS-SRTP keyed it),
    /// or reconnected after its ICE restart. While a full rejoin replaces the peer connection the wait goes on with the new one.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended first.</exception>
    public Task WaitForMediaConnectedAsync(CancellationToken cancellationToken) => mediaReady.Task.WaitAsync(cancellationToken);

    /// <summary>Leaves the room: a leave request, then the signal and peer connections close. Idempotent.</summary>
    public async Task LeaveAsync(CancellationToken cancellationToken)
    {
        if (!loopEnded && publishedState != LiveKitRoomConnectionState.Disconnected)
        {
            var command = new Command<bool>(async () =>
            {
                await LeaveCoreAsync().ConfigureAwait(false);
                return true;
            }, abandonedResult: true, abandonSucceeds: true);
            try
            {
                await PostAsync(command, cancellationToken).ConfigureAwait(false);
                await command.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await loop.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await LeaveAsync(CancellationToken.None).ConfigureAwait(false);
        await signal.DisposeAsync().ConfigureAwait(false);
        Task[] running;
        lock (pumps)
        {
            running = [.. pumps];
        }

        foreach (Task pump in running)
        {
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // With video codecs the server is asked to hold pictures back on a link too small for them, which keeps the voices whole.
    private static ConnectionSettings ConnectionSettingsFor(LiveKitRoomOptions options)
    {
        var settings = new ConnectionSettings { AutoSubscribe = false };
        if (options.PeerConnection.Codecs.Video is { Count: > 0 })
        {
            settings.SubscriberAllowPause = true;
        }

        return settings;
    }

    private static JoinRequest CreateJoinRequest(LiveKitRoomOptions options)
    {
        var request = new JoinRequest
        {
            ClientInfo = LiveKitJoinRequestEncoding.CreateClientInfo(),
            ConnectionSettings = ConnectionSettingsFor(options),
            Metadata = options.Metadata ?? ""
        };
        if (options.Attributes is { } attributes)
        {
            foreach ((string key, string value) in attributes)
            {
                request.ParticipantAttributes[key] = value;
            }
        }

        return request;
    }

    private static LiveKitSignalOptions SignalOptions(LiveKitRoomOptions options, string token) => new()
    {
        Url = options.Url,
        Token = token,
        JoinTimeout = options.JoinTimeout,
        MaxMessageBytes = options.MaxSignalMessageBytes,
        ConfigureWebSocket = options.ConfigureWebSocket,
        TimeProvider = options.TimeProvider,
        LoggerFactory = options.LoggerFactory,
        MeterFactory = options.MeterFactory
    };

    private async Task PostAsync(Input input, CancellationToken cancellationToken)
    {
        try
        {
            await inbox.Writer.WriteAsync(input, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            input.Abandon();
            throw new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended.");
        }
    }

    private void Post(Input input)
    {
        if (!inbox.Writer.TryWrite(input))
        {
            _ = PostLaterAsync(input);
        }
    }

    private async Task PostLaterAsync(Input input)
    {
        try
        {
            await inbox.Writer.WriteAsync(input).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            input.Abandon();
        }
    }

    // ---- the loop ----

    private void StartLoop()
    {
        StartSignalPump(signal);
        StartPeerPump(peer);
        loop = RunLoopAsync();
    }

    private void StartSignalPump(LiveKitSignalClient source)
    {
        lock (pumps)
        {
            pumps.RemoveAll(static task => task.IsCompleted);
            pumps.Add(PumpSignalAsync(source));
        }
    }

    private void StartPeerPump(WebRtcPeerConnection source)
    {
        lock (pumps)
        {
            pumps.RemoveAll(static task => task.IsCompleted);
            pumps.Add(PumpPeerAsync(source));
        }
    }

    private async Task PumpSignalAsync(LiveKitSignalClient source)
    {
        await Task.Yield();
        ChannelReader<SignalResponse> reader = source.Responses;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out SignalResponse? message))
                {
                    await inbox.Writer.WriteAsync(new SignalInput(source, message)).ConfigureAwait(false);
                }
            }

            LiveKitSignalClosure closure = source.Closure ?? new LiveKitSignalClosure(LiveKitSignalCloseReason.TransportError, "The signal connection closed.");
            await inbox.Writer.WriteAsync(new SignalEndedInput(source, closure)).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task PumpPeerAsync(WebRtcPeerConnection source)
    {
        await Task.Yield();
        try
        {
            while (await source.ReadEventAsync().ConfigureAwait(false) is { } next)
            {
                await inbox.Writer.WriteAsync(new PeerInput(source, next)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is ChannelClosedException or ObjectDisposedException)
        {
        }
    }

    private async Task RunLoopAsync()
    {
        await Task.Yield();
        ChannelReader<Input> reader = inbox.Reader;
        try
        {
            while (state != LiveKitRoomConnectionState.Disconnected && await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (state != LiveKitRoomConnectionState.Disconnected && reader.TryRead(out Input? input))
                {
                    try
                    {
                        await ProcessAsync(input).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // A failed protocol step must not stop the loop; the membership ends with the reason.
                        LiveKitLog.NegotiationFailed(logger, exception.Message);
                        await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ProtocolError, LiveKitDisconnectReason.Unknown, null, exception.Message)).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            loopEnded = true;
            inbox.Writer.TryComplete();
            while (reader.TryRead(out Input? left))
            {
                left.Abandon();
            }

            AbandonDeferred();
            scope?.Dispose();
        }
    }

    private ValueTask ProcessAsync(Input input) => input switch
    {
        SignalInput message when ReferenceEquals(message.Source, signal) => OnSignalAsync(message.Message),
        PeerInput peerEvent when ReferenceEquals(peerEvent.Source, peer) => OnPeerEventAsync(peerEvent.Event),
        SignalEndedInput ended when ReferenceEquals(ended.Source, signal) => OnSignalEndedAsync(ended.Closure),
        PublishTimeoutInput timedOut => OnPublishTimeoutAsync(timedOut.Track),
        SettingsDueInput due => OnSettingsDueAsync(due.Track),
        CommandInput { WhenConnected: true } command when state == LiveKitRoomConnectionState.Reconnecting => Defer(command),
        CommandInput command => command.RunAsync(),
        RecoveryInput recoveryInput => OnRecoveryInputAsync(recoveryInput),
        DataInputBase data => OnDataInputAsync(data),
        _ => ValueTask.CompletedTask
    };

    private async ValueTask LeaveCoreAsync()
    {
        if (state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        LiveKitLog.Leaving(logger);
        await signal.SendAsync(new SignalRequest
        {
            Leave = new LeaveRequest
            {
                CanReconnect = false,
                Reason = DisconnectReason.ClientInitiated,
                Action = LeaveRequest.Types.Action.Disconnect
            }
        }).ConfigureAwait(false);
        await signal.CloseAsync().ConfigureAwait(false);
        await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.Left, LiveKitDisconnectReason.ClientInitiated, null, "This side left the room.")).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the membership: stops any recovery, fails pending publishes, metadata updates and deferred commands, ends
    /// subscriptions, closes both connections, and completes the events.
    /// </summary>
    private async ValueTask EndAsync(LiveKitRoomDisconnect disconnect)
    {
        if (state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        LiveKitRoomConnectionState previous = state;
        state = LiveKitRoomConnectionState.Disconnected;
        publishedDisconnect = disconnect;
        publishedState = state;
        LiveKitLog.Disconnected(logger, disconnect.Kind, disconnect.Reason, disconnect.Message);
        metrics.MoveRoom(StateTag(previous), null);
        await StopRecoveryAsync().ConfigureAwait(false);
        EndData();

        foreach (LocalTrackState track in localTracks.Values)
        {
            track.Pending?.TrySetException(new ObjectDisposedException(nameof(LiveKitRoomConnection), $"The room membership ended before the track was published ({disconnect.Kind}: {disconnect.Message})."));
            track.Pending = null;
            track.Timer?.Dispose();
            track.Timer = null;
        }

        FailMetadataRequests();
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (track.Mapped is { } mapped)
            {
                Hold(new LiveKitRemoteTrackUnsubscribedEvent(mapped, LiveKitTrackEndReason.Disconnected));
                track.Mapped = null;
            }
        }

        PublishTracks();
        PublishRoom();
        AbandonDeferred();
        mediaReady.TrySetException(new ObjectDisposedException(nameof(LiveKitRoomConnection), $"The room membership ended ({disconnect.Kind}: {disconnect.Message})."));
        _ = mediaReady.Task.Exception;
        await signal.CloseAsync().ConfigureAwait(false);
        await peer.DisposeAsync().ConfigureAwait(false);
        Emit(new LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState.Disconnected, disconnect));
        events.Writer.TryComplete();
        completion.TrySetResult(disconnect);
    }

    private static string StateTag(LiveKitRoomConnectionState value) => value switch
    {
        LiveKitRoomConnectionState.Connected => "connected",
        LiveKitRoomConnectionState.Reconnecting => "reconnecting",
        _ => "connecting"
    };

    /// <summary>
    /// Keeps an event about a participant or a remote track until <see cref="PublishRoom"/>: who hears of it then finds it so in
    /// <see cref="Participants"/> and <see cref="RemoteTracks"/>. For the loop only; each step that holds events publishes before it waits.
    /// </summary>
    private void Hold(LiveKitRoomEvent next) => held.Add(next);

    private readonly List<LiveKitRoomEvent> held = [];

    /// <summary>Publishes the participants and the remote tracks as they are now, and then the events held.</summary>
    private void PublishRoom()
    {
        PublishParticipants();
        PublishRemoteTracks();
        foreach (LiveKitRoomEvent next in held)
        {
            Emit(next);
        }

        held.Clear();
    }

    private void Emit(LiveKitRoomEvent next)
    {
        if (events.Writer.TryWrite(next))
        {
            return;
        }

        long dropped = Interlocked.Increment(ref droppedEvents);
        if (dropped == 1 || dropped % 256 == 0)
        {
            LiveKitLog.EventsDropped(logger, dropped);
        }
    }

    private static WebRtcPeerConnection CreatePeerConnection(LiveKitRoomOptions options, List<ICEServer> iceServers, ClientConfiguration? configuration, ILogger logger)
    {
        bool forceRelay = configuration?.ForceRelay == ClientConfigSetting.Enabled;
        return WebRtcPeerConnection.Create(options.PeerConnection with
        {
            IceServers = IceServersOf(options, iceServers, logger),
            IcePolicy = forceRelay ? IceGatheringPolicy.RelayOnly : options.PeerConnection.IcePolicy,
            IceTcp = options.IceTcp,
            EnableDataChannelSection = options.Data,
            Sctp = options.Sctp
        });
    }

    /// <summary>The server's ICE servers (of a join or reconnect response) that parse, then the configured ones.</summary>
    private static IceServerOptions[] IceServersOf(LiveKitRoomOptions options, List<ICEServer> iceServers, ILogger logger)
    {
        var servers = new List<IceServerOptions>();
        foreach (ICEServer server in iceServers)
        {
            foreach (string url in server.Urls)
            {
                if (!IceServerUri.TryParse(url, out _, out string? error) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                {
                    LiveKitLog.IceServerSkipped(logger, $"'{url}' {error ?? "is not a URI."}");
                    continue;
                }

                servers.Add(new IceServerOptions
                {
                    Uri = uri,
                    Username = string.IsNullOrEmpty(server.Username) ? null : server.Username,
                    Credential = string.IsNullOrEmpty(server.Credential) ? null : server.Credential
                });
            }
        }

        servers.AddRange(options.PeerConnection.IceServers.Span);
        return servers.ToArray();
    }

    // ---- inputs ----

    private abstract class Input
    {
        public virtual void Abandon()
        {
        }
    }

    private sealed class SignalInput(LiveKitSignalClient source, SignalResponse message) : Input
    {
        public LiveKitSignalClient Source { get; } = source;

        public SignalResponse Message { get; } = message;
    }

    private sealed class SignalEndedInput(LiveKitSignalClient source, LiveKitSignalClosure closure) : Input
    {
        public LiveKitSignalClient Source { get; } = source;

        public LiveKitSignalClosure Closure { get; } = closure;
    }

    private sealed class PeerInput(WebRtcPeerConnection source, WebRtcPeerConnectionEvent peerEvent) : Input
    {
        public WebRtcPeerConnection Source { get; } = source;

        public WebRtcPeerConnectionEvent Event { get; } = peerEvent;
    }

    private sealed class SettingsDueInput(RemoteTrackState track) : Input
    {
        public RemoteTrackState Track { get; } = track;
    }

    private sealed class PublishTimeoutInput(LocalTrackState track) : Input
    {
        public LocalTrackState Track { get; } = track;
    }

    private abstract class CommandInput : Input
    {
        /// <summary>Gets a value indicating whether the command needs the server, so it waits while the session is recovered.</summary>
        public bool WhenConnected { get; init; }

        public abstract ValueTask RunAsync();
    }

    private sealed class Command<T>(Func<ValueTask<T>> action, T? abandonedResult, bool abandonSucceeds) : CommandInput
    {
        private readonly TaskCompletionSource<T> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => result.Task;

        public override async ValueTask RunAsync()
        {
            try
            {
                result.TrySetResult(await action().ConfigureAwait(false));
            }
            catch (Exception exception)
            {
                result.TrySetException(exception);
            }
        }

        public override void Abandon()
        {
            if (abandonSucceeds)
            {
                result.TrySetResult(abandonedResult!);
            }
            else
            {
                result.TrySetException(new ObjectDisposedException(nameof(LiveKitRoomConnection), "The room membership has ended."));
            }
        }
    }

    // ---- state records ----

    private sealed class RemoteParticipant(LiveKitParticipantInfo info)
    {
        public LiveKitParticipantInfo Info { get; set; } = info;
    }

    private sealed class RemoteTrackState(string identity, string participantSid, LiveKitTrackInfo info, long order)
    {
        public string Identity { get; } = identity;

        public string ParticipantSid { get; set; } = participantSid;

        public LiveKitTrackInfo Info { get; set; } = info;

        /// <summary>Gets the order the track became known in: the first published track of a source is the one subscribed.</summary>
        public long Order { get; } = order;

        /// <summary>Whether a subscribe request is in force for the track.</summary>
        public bool Subscribed { get; set; }

        /// <summary>Whether the server reported the subscription failed; cleared by a refresh.</summary>
        public bool Failed { get; set; }

        /// <summary>Whether the track was refused (encrypted); reported once.</summary>
        public bool Refused { get; set; }

        /// <summary>The m-line the track arrives on, or null.</summary>
        public LiveKitRemoteTrack? Mapped { get; set; }

        public bool IsVideo => Info.Type == LiveKitTrackType.Video;

        /// <summary>What was said to be wanted of a video track, or null: not wanted.</summary>
        public LiveKitTrackSettings? Settings { get; set; }

        /// <summary>When the last settings message was sent, and the timer of the one that waits for the spacing.</summary>
        public long? SettingsSentAt { get; set; }

        public ITimer? SettingsTimer { get; set; }

        /// <summary>The SSRCs the answer named for the track when it was mapped.</summary>
        public uint[] Ssrcs { get; set; } = [];
    }

    private sealed class LocalTrackState(LiveKitLocalTrack track, AddTrackRequest request, WebRtcTransceiverInit init, IReadOnlyList<RtpCodecCapability>? codecs, IReadOnlyList<RtpCodecCapability>? backupCodecs)
    {
        public LiveKitLocalTrack Track { get; } = track;

        /// <summary>Gets the request the track was published with; a full rejoin sends it again.</summary>
        public AddTrackRequest Request { get; } = request;

        /// <summary>Gets how the track's transceiver was added; a full rejoin adds one like it to the new peer connection.</summary>
        public WebRtcTransceiverInit Init { get; } = init;

        public IReadOnlyList<RtpCodecCapability>? Codecs { get; } = codecs;

        /// <summary>Gets the codec the server was told the track has as its backup, or null without one.</summary>
        public IReadOnlyList<RtpCodecCapability>? BackupCodecs { get; } = backupCodecs;

        /// <summary>Gets or sets the transceiver of the backup, from when the server first asks for it.</summary>
        public WebRtcTransceiver? Backup { get; set; }

        /// <summary>Gets or sets the track as the server published it (a resume reports it in the sync state).</summary>
        public TrackInfo? Published { get; set; }

        public TaskCompletionSource<LiveKitLocalTrack>? Pending { get; set; }

        public ITimer? Timer { get; set; }

        /// <summary>Gets or sets the track id it had before a full rejoin while it is published again; otherwise null.</summary>
        public string? RepublishingFrom { get; set; }

        /// <summary>
        /// Gets or sets the qualities the server last asked for, a bit for each <see cref="VideoQuality"/> up to high, or null while it
        /// has said nothing about the track as it is published now.
        /// </summary>
        public int? Qualities { get; set; }

        /// <summary>Gets or sets the qualities the server last asked for of the backup codec.</summary>
        public int BackupQualities { get; set; }
    }

    /// <summary>Participant ids that no longer belong to a live participant, so late updates of them are dropped. Bounded.</summary>
    private sealed class RetiredSids
    {
        private const int Capacity = 1024;
        private readonly HashSet<string> set = new(StringComparer.Ordinal);
        private readonly Queue<string> order = new();

        public bool Contains(string sid) => set.Contains(sid);

        public void Add(string sid)
        {
            if (!set.Add(sid))
            {
                return;
            }

            order.Enqueue(sid);
            if (order.Count > Capacity)
            {
                set.Remove(order.Dequeue());
            }
        }
    }
}
