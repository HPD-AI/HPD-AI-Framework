using System.Net;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls.LiveKit;

/// <summary>Joins LiveKit rooms on demand; each joined room turns its selected participants into calls.</summary>
public interface ILiveKitRooms
{
    /// <summary>Gets the rooms joined now, on demand and configured.</summary>
    IReadOnlyCollection<LiveKitRoom> Rooms { get; }

    /// <summary>
    /// Joins a room, or returns the room when it is already joined. With no token in <paramref name="options"/>, a token is
    /// minted for the room with the configured API key. A room joined on demand is left when its last call ends unless
    /// <see cref="LiveKitJoinOptions.LeaveWhenEmpty"/> says otherwise.
    /// </summary>
    /// <param name="room">The room name.</param>
    /// <param name="options">The join options, or null for the configured ones.</param>
    /// <param name="cancellationToken">Cancels joining.</param>
    /// <returns>The joined room.</returns>
    /// <exception cref="LiveKitJoinException">The server refused the join, or could not be reached.</exception>
    /// <exception cref="InvalidOperationException">No token was given and no API key is configured, or Opus is not available.</exception>
    /// <exception cref="ObjectDisposedException">The rooms are stopped.</exception>
    ValueTask<LiveKitRoom> JoinAsync(string room, LiveKitJoinOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>How a configured room (<see cref="LiveKitOptions.Rooms"/>) is doing.</summary>
public enum LiveKitConfiguredRoomStatus
{
    /// <summary>The rooms have not started.</summary>
    NotStarted,

    /// <summary>The first join is in progress.</summary>
    Joining,

    /// <summary>The room is joined.</summary>
    Joined,

    /// <summary>The room is joined and recovering a lost session.</summary>
    Reconnecting,

    /// <summary>Joining failed, or the membership ended; the room is joined again after a back-off.</summary>
    Retrying,

    /// <summary>The room was left on purpose (the application left it, or it emptied with <see cref="LiveKitOptions.LeaveWhenEmpty"/>); it is not joined again.</summary>
    Left,

    /// <summary>Another client joined with this side's identity and took the membership over; the room is not joined again.</summary>
    TakenOver,

    /// <summary>The rooms stopped.</summary>
    Stopped
}

/// <summary>The state of one configured room.</summary>
/// <param name="Name">The room name.</param>
/// <param name="Status">How the room is doing.</param>
/// <param name="Room">The joined room, or null while it is not joined.</param>
/// <param name="FailedAttempts">The failed joins since the room was last joined.</param>
/// <param name="FailingSince">When the room stopped being joined (or its session was lost), or null while it is joined and connected.</param>
/// <param name="LastError">Why the last join failed or the last membership ended, or null.</param>
public sealed record LiveKitConfiguredRoom(
    string Name,
    LiveKitConfiguredRoomStatus Status,
    LiveKitRoom? Room,
    int FailedAttempts,
    DateTimeOffset? FailingSince,
    string? LastError);

/// <summary>
/// This application's LiveKit rooms on one route: the rooms joined at start (<see cref="LiveKitOptions.Rooms"/>), kept joined
/// with retries until <see cref="StopAsync"/>, and rooms joined on demand (<see cref="JoinAsync"/>). Every selected participant
/// of every room becomes a <see cref="LiveKitCall"/> admitted into the <see cref="CallHost"/>.
/// </summary>
/// <remarks>
/// <para>
/// A configured room that fails to join is joined again with a back-off (0 s, 0.3 s, 1.2 s, 2.7 s, 4.8 s, then every 7 s,
/// ±20 %) until the rooms stop, and so is one whose membership ends unless this side left it or another client took its
/// identity over. <see cref="ConfiguredRooms"/> reports each one's status for health checks.
/// </para>
/// <para>
/// Each membership joins with a token minted for it (identity <see cref="LiveKitOptions.Identity"/>, or
/// <see cref="LiveKitOptions.IdentityPrefix"/> and 8 random hex digits) unless the join supplies one. <see cref="StopAsync"/>
/// ends every call with <see cref="CallEnd.HostStopped"/> and leaves every room.
/// </para>
/// </remarks>
public sealed class LiveKitRooms : ILiveKitRooms, IAsyncDisposable
{
    private static readonly TimeSpan[] DefaultRetryDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(1200),
        TimeSpan.FromMilliseconds(2700),
        TimeSpan.FromMilliseconds(4800),
        TimeSpan.FromSeconds(7)
    ];

    private readonly ILogger logger;
    private readonly object gate = new();
    private readonly List<LiveKitRoom> rooms = [];
    private readonly Dictionary<string, Task<LiveKitRoom>> joining = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConfiguredRoom> configured = new(StringComparer.Ordinal);
    private readonly List<Task> maintainers = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly bool ownsServer;
    private int state;

    private const int Created = 0;
    private const int Running = 1;
    private const int Stopped = 2;

    /// <summary>Initializes the rooms of one route.</summary>
    /// <param name="host">The host the calls are admitted into.</param>
    /// <param name="options">The options.</param>
    /// <param name="server">
    /// The server API client of the rooms' server (hanging up and transferring SIP participants, dialing), or null: with the
    /// API key and secret configured the rooms create their own (and dispose it with themselves), without them there is none.
    /// </param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public LiveKitRooms(CallHost host, LiveKitOptions options, LiveKitServerClient? server = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Calls = host.CreateGroup();
        Options = options;
        if (server is null && options.HasCredentials)
        {
            server = new LiveKitServerClient(new LiveKitServerOptions
            {
                Url = options.Url,
                ApiKey = options.ApiKey!,
                ApiSecret = options.ApiSecret!,
                TimeProvider = options.TimeProvider,
                LoggerFactory = options.LoggerFactory,
                MeterFactory = options.MeterFactory
            });
            ownsServer = true;
        }

        Server = server;
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(LiveKitAudioLog.Category);
        foreach (string room in options.Rooms)
        {
            configured[room] = new ConfiguredRoom(room);
        }
    }

    /// <summary>Gets the options.</summary>
    public LiveKitOptions Options { get; }

    /// <summary>
    /// Gets the server API client of the rooms' server, or null when no API key and secret are configured (SIP participants'
    /// phone legs then stay in the room when their calls end, and SIP participants cannot be transferred).
    /// </summary>
    public LiveKitServerClient? Server { get; }

    /// <summary>Gets the route of the calls (<see cref="LiveKitOptions.RouteName"/>).</summary>
    public string RouteName => Options.RouteName;

    /// <summary>Gets a value indicating whether the rooms are started and not stopped.</summary>
    public bool IsRunning => Volatile.Read(ref state) == Running;

    /// <inheritdoc />
    public IReadOnlyCollection<LiveKitRoom> Rooms
    {
        get
        {
            lock (gate)
            {
                return [.. rooms];
            }
        }
    }

    /// <summary>Gets the status of every configured room, in configuration order.</summary>
    public IReadOnlyList<LiveKitConfiguredRoom> ConfiguredRooms
    {
        get
        {
            int current = Volatile.Read(ref state);
            var snapshot = new List<LiveKitConfiguredRoom>(Options.Rooms.Count);
            foreach (string name in Options.Rooms)
            {
                snapshot.Add(configured[name].Snapshot(current));
            }

            return snapshot;
        }
    }

    /// <summary>Gets the delays between join attempts; tests shorten them.</summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; set; } = DefaultRetryDelays;

    /// <summary>Gets or sets how a membership is connected; tests replace it.</summary>
    internal LiveKitMembershipFactory Connect { get; set; } = LiveKitConnectionMembership.ConnectAsync;

    /// <summary>Gets the rooms' calls in the host they are admitted into.</summary>
    internal CallGroup Calls { get; }

    /// <summary>Gets the rooms' logger.</summary>
    internal ILogger Logger => logger;

    /// <summary>Gets a token that is canceled when the rooms stop.</summary>
    internal CancellationToken Stopping => stopping.Token;

    /// <summary>Gets how long a successful transfer waits for LiveKit SIP to end the phone leg before the call ends anyway.</summary>
    internal TimeSpan TransferHangUpWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Starts the configured rooms: logs the startup warnings, joins every configured room concurrently, and returns once each
    /// has been tried once. A room that failed keeps being joined in the background; the application starts anyway.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the first attempts (the rooms keep being joined).</param>
    /// <exception cref="ObjectDisposedException">The rooms were stopped.</exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        int previous = Interlocked.CompareExchange(ref state, Running, Created);
        ObjectDisposedException.ThrowIf(previous == Stopped, this);
        if (previous == Running)
        {
            return;
        }

        LogStartupWarnings();
        if (configured.Count == 0)
        {
            return;
        }

        LiveKitAudioLog.RoomsStarting(logger, RouteName, configured.Count, Options.Url.GetLeftPart(UriPartial.Path));
        var firstAttempts = new List<Task>(configured.Count);
        lock (gate)
        {
            foreach (string name in Options.Rooms)
            {
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                firstAttempts.Add(first.Task);
                maintainers.Add(MaintainAsync(configured[name], first, stopping.Token));
            }
        }

        await Task.WhenAll(firstAttempts).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<LiveKitRoom> JoinAsync(string room, LiveKitJoinOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(room);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref state) == Stopped, this);
        Task<LiveKitRoom> pending;
        lock (gate)
        {
            foreach (LiveKitRoom existing in rooms)
            {
                if (string.Equals(existing.Name, room, StringComparison.Ordinal) && existing.State != LiveKitRoomState.Left)
                {
                    return ValueTask.FromResult(existing);
                }
            }

            if (!joining.TryGetValue(room, out pending!))
            {
                pending = JoinCoreAsync(room, options ?? new LiveKitJoinOptions());
                joining[room] = pending;
            }
        }

        return new ValueTask<LiveKitRoom>(pending.WaitAsync(cancellationToken));
    }

    /// <summary>
    /// Stops retrying, ends every call with <see cref="CallEnd.HostStopped"/>, leaves every room, and returns once the host has
    /// reported the end of each of the rooms' calls. Idempotent.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting; the rooms are left anyway.</param>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref state, Stopped) == Stopped)
        {
            return;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        Task[] running;
        Task<LiveKitRoom>[] inFlight;
        lock (gate)
        {
            running = [.. maintainers];
            inFlight = [.. joining.Values];
        }

        await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await ((Task)Task.WhenAll(inFlight)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        LiveKitRoom[] leaving;
        lock (gate)
        {
            leaving = [.. rooms];
        }

        await Task.WhenAll(leaving.Select(room => room.LeaveWithAsync(CallEnd.HostStopped))).WaitAsync(cancellationToken).ConfigureAwait(false);

        // Every call's end reported, also of calls that ended before the stop (and of rooms already left).
        await Calls.EndAsync(CallEnd.HostStopped).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        LiveKitAudioLog.RoomsStopped(logger, RouteName, leaving.Length);
    }

    /// <summary>Stops the rooms (<see cref="StopAsync"/>), and disposes the server API client they created.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (ownsServer)
        {
            Server?.Dispose();
        }

        stopping.Dispose();
    }

    /// <summary>Forgets a room once it has been left.</summary>
    internal void OnRoomLeft(LiveKitRoom room)
    {
        lock (gate)
        {
            rooms.Remove(room);
        }
    }

    private async Task<LiveKitRoom> JoinCoreAsync(string name, LiveKitJoinOptions join)
    {
        await Task.Yield();
        try
        {
            string identity = join.Identity ?? Options.Identity ?? LiveKitAccessToken.CreateIdentity(Options.IdentityPrefix);
            string token = join.Token ?? MintToken(name, identity, join);
            IReadOnlyList<HPD.Calls.Rtp.RtpAudioCodec> opus = LiveKitMedia.AvailableOpus(Options.Calls);
            if (opus.Count == 0)
            {
                throw new InvalidOperationException("No Opus codec is available (libopus did not load); LiveKit rooms need Opus.");
            }

            var admitted = new LiveKitAdmittedParticipants();
            bool data = join.Data ?? Options.Data;
            LiveKitCallOptions calls = Options.Calls;
            RtpVideoOptions? video = LiveKitMedia.VideoOf(calls);
            var microphones = new LiveKitTrackSubscription
            {
                Participants = participant => admitted.Contains(participant.Identity),
                Selection = LiveKitTrackSelection.FirstPerSource
            };
            var roomOptions = new LiveKitRoomOptions
            {
                Url = Options.Url,
                Token = token,
                PeerConnection = new WebRtcPeerConnectionOptions
                {
                    Dtls = calls.Dtls,
                    Srtp = LiveKitMedia.SrtpProtectors.Instance,
                    Codecs = video is null
                        ? new RtpCodecCapabilities { Audio = LiveKitMedia.Capabilities(opus) }
                        : new RtpCodecCapabilities { Audio = LiveKitMedia.Capabilities(opus), Video = LiveKitMedia.VideoCapabilities(video, screen: false) },

                    // With video each stream reports within its first second, so that voice and picture can be matched.
                    Transport = new WebRtcTransportOptions { Rtcp = new RtpRtcpOptions { Interval = calls.RtcpInterval, ReducedMinimum = video is not null } },
                    FormatRules = AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default),
                    Certificate = calls.Certificate,
                    SrtpProfiles = calls.SrtpProfiles,
                    BindAddress = calls.BindAddress,
                    Ports = calls.Ports,
                    AdvertisedAddress = calls.AdvertisedAddress,
                    IceServers = calls.IceServers,
                    IcePolicy = calls.IcePolicy,
                    GatheringTimeout = calls.GatheringTimeout,
                    TimeProvider = Options.TimeProvider,
                    LoggerFactory = Options.LoggerFactory,
                    MeterFactory = Options.MeterFactory
                },
                IceTcp = calls.IceTcp,
                Data = data,
                Subscriptions = new LiveKitSubscriptions
                {
                    Audio = video?.ScreenAudio is null
                        ? microphones
                        : microphones with { Sources = [LiveKitTrackSource.Microphone, LiveKitTrackSource.ScreenShareAudio] },
                    Video = video is null ? null : microphones
                },
                JoinTimeout = Options.JoinTimeout,
                PublishTimeout = Options.PublishTimeout,
                ReconnectTimeout = Options.ReconnectTimeout,
                ConfigureWebSocket = Options.ConfigureWebSocket,
                TimeProvider = Options.TimeProvider,
                LoggerFactory = Options.LoggerFactory,
                MeterFactory = Options.MeterFactory
            };

            ILiveKitMembership membership = await Connect(roomOptions, stopping.Token).ConfigureAwait(false);
            var room = new LiveKitRoom(
                this,
                Calls,
                Options,
                membership,
                join.Participants ?? Options.Participants,
                join.TrackVisibility ?? Options.TrackVisibility,
                join.LeaveWhenEmpty ?? true,
                data,
                admitted,
                logger);
            bool stopped;
            lock (gate)
            {
                stopped = Volatile.Read(ref state) == Stopped;
                if (!stopped)
                {
                    rooms.Add(room);
                }
            }

            room.Start();
            if (stopped)
            {
                await room.LeaveWithAsync(CallEnd.HostStopped).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(LiveKitRooms), "The rooms stopped while the room was being joined.");
            }

            return room;
        }
        finally
        {
            lock (gate)
            {
                joining.Remove(name);
            }
        }
    }

    private string MintToken(string room, string identity, LiveKitJoinOptions join)
    {
        if (string.IsNullOrWhiteSpace(Options.ApiKey) || string.IsNullOrWhiteSpace(Options.ApiSecret))
        {
            throw new InvalidOperationException("Joining a room needs a token: pass LiveKitJoinOptions.Token, or configure the API key and secret.");
        }

        return LiveKitAccessToken.Create(new LiveKitApiCredentials(Options.ApiKey, Options.ApiSecret), new LiveKitTokenOptions
        {
            Identity = identity,
            Name = join.Name ?? Options.Name,
            Kind = Options.Kind,
            Metadata = join.Metadata ?? Options.Metadata,
            Attributes = join.Attributes ?? Options.Attributes,
            TimeToLive = Options.TokenTimeToLive,
            Video = new LiveKitVideoGrant
            {
                RoomJoin = true,
                Room = room,
                CanPublish = true,
                CanSubscribe = true,
                CanPublishData = true,
                CanUpdateOwnMetadata = true,
                CanPublishSources = LiveKitMedia.VideoOf(Options.Calls) is not { } video
                    ? [LiveKitTrackSource.Microphone]
                    : video.ScreenAudio is null
                        ? [LiveKitTrackSource.Microphone, LiveKitTrackSource.Camera, LiveKitTrackSource.ScreenShare]
                        : [LiveKitTrackSource.Microphone, LiveKitTrackSource.Camera, LiveKitTrackSource.ScreenShare, LiveKitTrackSource.ScreenShareAudio]
            }
        }, Options.TimeProvider);
    }

    /// <summary>Keeps a configured room joined: joins it, waits for its membership to end, and joins it again after a back-off.</summary>
    private async Task MaintainAsync(ConfiguredRoom entry, TaskCompletionSource firstAttempt, CancellationToken stop)
    {
        await Task.Yield();
        int attempt = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                entry.Joining();
                LiveKitRoom room;
                try
                {
                    room = await JoinAsync(entry.Name, new LiveKitJoinOptions { LeaveWhenEmpty = Options.LeaveWhenEmpty }, stop).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stop.IsCancellationRequested && exception is not ObjectDisposedException)
                {
                    attempt++;
                    entry.Failed(Describe(exception), Options.TimeProvider.GetUtcNow());
                    LiveKitAudioLog.RoomJoinFailed(logger, entry.Name, exception is LiveKitJoinException join ? join.Failure.ToString() : exception.GetType().Name, exception.Message);
                    firstAttempt.TrySetResult();
                    await DelayAsync(entry.Name, attempt, stop).ConfigureAwait(false);
                    continue;
                }

                attempt = 0;
                entry.Joined(room);
                firstAttempt.TrySetResult();
                LiveKitRoomDisconnect ended = await room.Completion.WaitAsync(stop).ConfigureAwait(false);
                if (ended.Kind == LiveKitRoomDisconnectKind.Left)
                {
                    entry.Left();
                    return;
                }

                if (ended is { Kind: LiveKitRoomDisconnectKind.ServerLeave, Reason: LiveKitDisconnectReason.DuplicateIdentity })
                {
                    LiveKitAudioLog.ConfiguredRoomTakenOver(logger, entry.Name);
                    entry.TakenOver(Options.TimeProvider.GetUtcNow());
                    return;
                }

                LiveKitAudioLog.ConfiguredRoomEnded(logger, entry.Name, ended.Kind, ended.Reason);
                attempt++;
                entry.Failed($"The membership ended ({ended.Kind}, {ended.Reason}): {ended.Message}", Options.TimeProvider.GetUtcNow());
                await DelayAsync(entry.Name, attempt, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            firstAttempt.TrySetResult();
        }
    }

    private async Task DelayAsync(string room, int attempt, CancellationToken stop)
    {
        IReadOnlyList<TimeSpan> delays = RetryDelays;
        TimeSpan delay = delays[Math.Min(attempt - 1, delays.Count - 1)];
        if (delay > TimeSpan.Zero)
        {
            // ±20 % jitter, so instances that lost the same server do not retry in step.
            delay = TimeSpan.FromTicks((long)(delay.Ticks * (0.8 + (Random.Shared.NextDouble() * 0.4))));
        }

        LiveKitAudioLog.RoomJoinRetry(logger, room, delay.TotalMilliseconds, attempt + 1);
        await Task.Delay(delay, Options.TimeProvider, stop).ConfigureAwait(false);
    }

    private void LogStartupWarnings()
    {
        Uri url = Options.Url;
        if (url.Scheme is "ws" or "http" && !IsLoopback(url))
        {
            LiveKitAudioLog.InsecureUrl(logger, RouteName, url.GetLeftPart(UriPartial.Path));
        }

        int kinds = Options.Participants.Kinds.Distinct().Count();
        if (Options.TrackVisibility == LiveKitTrackVisibility.Room && kinds > 1)
        {
            LiveKitAudioLog.RoomVisibilityShared(logger, RouteName, kinds);
        }

        if (Options.RemoveSipOnHangUp && Server is null && Options.Participants.Kinds.Contains(LiveKitParticipantKind.Sip))
        {
            LiveKitAudioLog.SipLegsStayWithoutCredentials(logger, RouteName);
        }

        if (!Options.Data && Options.Sip is not null)
        {
            LiveKitAudioLog.DataOffWithDialing(logger, RouteName);
        }
    }

    private static bool IsLoopback(Uri url) =>
        url.IsLoopback || (IPAddress.TryParse(url.DnsSafeHost, out IPAddress? address) && IPAddress.IsLoopback(address));

    private static string Describe(Exception exception) => exception is LiveKitJoinException join
        ? $"{join.Failure}: {join.Message}"
        : exception.Message;

    /// <summary>The status of one configured room, written by its maintainer and read by health checks.</summary>
    private sealed class ConfiguredRoom(string name)
    {
        private readonly object gate = new();
        private LiveKitConfiguredRoomStatus status = LiveKitConfiguredRoomStatus.Joining;
        private LiveKitRoom? room;
        private int failed;
        private DateTimeOffset? failingSince;
        private string? lastError;

        public string Name { get; } = name;

        public void Joining()
        {
            lock (gate)
            {
                room = null;
                status = failed == 0 ? LiveKitConfiguredRoomStatus.Joining : LiveKitConfiguredRoomStatus.Retrying;
            }
        }

        public void Joined(LiveKitRoom joined)
        {
            lock (gate)
            {
                room = joined;
                status = LiveKitConfiguredRoomStatus.Joined;
                failed = 0;
                failingSince = null;
            }
        }

        public void Failed(string error, DateTimeOffset now)
        {
            lock (gate)
            {
                room = null;
                failed++;
                failingSince ??= now;
                lastError = error;
                status = LiveKitConfiguredRoomStatus.Retrying;
            }
        }

        public void Left()
        {
            lock (gate)
            {
                room = null;
                status = LiveKitConfiguredRoomStatus.Left;
            }
        }

        public void TakenOver(DateTimeOffset now)
        {
            lock (gate)
            {
                room = null;
                failingSince ??= now;
                lastError = "Another client joined with this side's identity.";
                status = LiveKitConfiguredRoomStatus.TakenOver;
            }
        }

        public LiveKitConfiguredRoom Snapshot(int roomsState)
        {
            lock (gate)
            {
                LiveKitConfiguredRoomStatus current = roomsState switch
                {
                    Created => LiveKitConfiguredRoomStatus.NotStarted,
                    Stopped => LiveKitConfiguredRoomStatus.Stopped,
                    _ => status
                };
                DateTimeOffset? since = failingSince;
                if (current == LiveKitConfiguredRoomStatus.Joined && room is { State: LiveKitRoomState.Reconnecting } recovering)
                {
                    current = LiveKitConfiguredRoomStatus.Reconnecting;
                    since = recovering.ReconnectingSince;
                }

                return new LiveKitConfiguredRoom(Name, current, room, failed, since, lastError);
            }
        }
    }
}
