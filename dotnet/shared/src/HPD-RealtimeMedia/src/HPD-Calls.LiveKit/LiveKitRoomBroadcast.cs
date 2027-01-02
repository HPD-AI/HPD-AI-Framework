using System.Diagnostics;
using System.Threading.Channels;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// One voice and picture that this side sends to the whole room (<see cref="LiveKitRoom.OpenBroadcastAsync"/>): a <see cref="Call"/>
/// that only sends. Its <see cref="Call.Audio"/>, <see cref="Call.Video"/>, <see cref="Call.Screen"/> and
/// <see cref="Call.ScreenAudio"/> are written and played into as any call's, and each is encoded once however many participants watch.
/// </summary>
/// <remarks>
/// <para>
/// <b>Publishing.</b> The voice is published when the broadcast is opened, so that no first word is lost; the screen's sound
/// with its first write; the camera and the
/// screen with their first frame, in the sizes of that frame, and again when the source outgrows them, as a call's are
/// (<see cref="LiveKitCall"/>). Every participant the room selects (<see cref="LiveKitOptions.Participants"/>) and every
/// recorder may subscribe.
/// </para>
/// <para>
/// <b>Picking it in a page.</b> A participant also sees the private tracks of the other calls, which it may not subscribe to, so
/// "the agent's microphone" names more than one track. The broadcast's tracks are all named <see cref="TrackName"/>, and its
/// voice and camera are in the stream <see cref="StreamName"/>, its screen and the screen's sound in <see cref="ScreenStreamName"/>: a page takes the
/// publication with that track name and the source it wants.
/// </para>
/// <para>
/// It is not a participant: no handler runs for it, it counts against no limit, and it is not in <see cref="LiveKitRoom.Calls"/>.
/// It never receives (<see cref="CallAudioState.CanReceive"/> and <see cref="CallVideoState.CanReceive"/> are false). Hanging up
/// unpublishes its tracks, after which another can be opened; it ends with the room. While the room recovers a lost session it is
/// <see cref="CallState.Disconnected"/>, then connected again, with what was published before.
/// </para>
/// </remarks>
public sealed class LiveKitRoomBroadcast : RtpCall, ILiveKitPublisherHost
{
    /// <summary>The name of every track of a broadcast.</summary>
    public const string TrackName = "hpd-broadcast";

    /// <summary>The stream of a broadcast's voice and camera.</summary>
    public const string StreamName = "hpd-broadcast";

    /// <summary>The stream of a broadcast's screen share.</summary>
    public const string ScreenStreamName = "hpd-broadcast-screen";

    private const int InputCapacity = 256;

    private readonly LiveKitRoom room;
    private readonly LiveKitCallOptions options;
    private readonly ILogger logger;
    private readonly string cid;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken ending;
    private readonly LiveKitPublisher publisher;
    private readonly LiveKitPublisher.LiveKitAudioPublication voice;
    private readonly LiveKitCallVideo? camera;
    private readonly LiveKitCallVideo? screen;
    private readonly LiveKitPublisher.LiveKitScreenAudio? screenSound;
    private readonly Channel<Func<CancellationToken, Task>> inputs = Channel.CreateBounded<Func<CancellationToken, Task>>(
        new BoundedChannelOptions(InputCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private Task setup = Task.CompletedTask;
    private Task worker = Task.CompletedTask;
    private volatile bool recovering;

    /// <param name="room">The room.</param>
    /// <param name="number">Which broadcast of the room it is: its id and track ids are its own.</param>
    /// <param name="identity">Who it is from and to.</param>
    /// <param name="options">The options of the room's calls.</param>
    /// <param name="logger">The room's logger.</param>
    internal LiveKitRoomBroadcast(LiveKitRoom room, int number, CallIdentity identity, LiveKitCallOptions options, ILogger logger)
        : base("lk-broadcast:" + room.Name + ":" + number.ToString(System.Globalization.CultureInfo.InvariantCulture), CallDirection.Outbound, identity, options)
    {
        this.room = room;
        this.options = options;
        this.logger = logger;
        ending = lifetime.Token;
        LogScope = new LiveKitCallScope(Id, identity.Route, CallDirection.Outbound);
        cid = LiveKitMedia.TrackCid(Id);
        Voice.Route.CreateEndpoints(LiveKitMedia.EndpointFormat, canReceive: false, canSend: true);
        publisher = new LiveKitPublisher(room, options, this, ending, logger);
        voice = publisher.CreateAudio(Voice, cid, options.Audio.Encoding, options.Dtmf, OnSendReady, FailPublishing);
        if (LiveKitMedia.VideoOf(options) is { } video)
        {
            var budget = new RtpVideoBudget(video.MaxBitrate);
            camera = publisher.CreateVideo(
                SupportVideo(Video, video.InboundFrameCapacity), video, RtpVideoRole.Camera, budget,
                (LiveKitMedia.TrackCid("camera:" + Id), LiveKitMedia.TrackCid("camera2:" + Id)), TrackName, StreamName, static _ => { });
            screen = publisher.CreateVideo(
                SupportVideo(Screen, video.InboundFrameCapacity), video, RtpVideoRole.Screen, budget,
                (LiveKitMedia.TrackCid("screen:" + Id), LiveKitMedia.TrackCid("screen2:" + Id)), TrackName, ScreenStreamName, static _ => { });
            if (video.ScreenAudio is { } sound)
            {
                RtpAudioChannel channel = CreateAudioChannel(ScreenAudio);
                channel.Route.CreateEndpoints(LiveKitMedia.ScreenEndpointFormat, canReceive: false, canSend: false);
                screenSound = publisher.CreateScreenAudio(channel, LiveKitMedia.TrackCid("screenaudio:" + Id), sound.Encoding, TrackName, ScreenStreamName);
            }
        }
    }

    /// <summary>
    /// Gets the kinds of media the broadcast carries: <see cref="CallMediaKinds.Audio"/>, and <see cref="CallMediaKinds.Video"/>
    /// when the room's calls have <see cref="LiveKitCallOptions.Video"/>.
    /// </summary>
    public override CallMediaKinds Media => LiveKitMedia.KindsOf(options);

    /// <summary>Gets the room the broadcast is in.</summary>
    public LiveKitRoom Room => room;

    /// <inheritdoc />
    protected override TimeProvider TimeProvider => room.TimeProvider;

    /// <inheritdoc />
    protected override bool CanSendDtmfCore => false;

    /// <summary>Gets the round-trip time to the server from the RTCP of the broadcast's sound, and the room's bandwidth estimate.</summary>
    public override CallStatistics Statistics
    {
        get
        {
            var bandwidth = room.Membership.Bandwidth;
            return new CallStatistics
            {
                RoundTripTime = Voice.Pipeline?.RoundTripTime,
                TargetBitrate = bandwidth?.TargetBitrate,
                AvailableBitrate = bandwidth is { State: not HPD.Media.Congestion.BandwidthState.NoFeedback } measured ? measured.TargetBitrate : null
            };
        }
    }

    internal LiveKitCallScope LogScope { get; }

    /// <summary>Gets the client track ids of every track the broadcast may publish.</summary>
    internal IReadOnlyList<string> Cids => publisher.Cids;

    /// <summary>Publishes the sound and starts; the room has permitted the tracks before.</summary>
    internal void Start()
    {
        Transition(CallState.Connecting);
        using (logger.BeginScope(LogScope))
        {
            setup = SetupAsync(ending);
            worker = RunWorkerAsync(ending);
        }
    }

    internal void OnRoomRecovering()
    {
        recovering = true;
        if (State == CallState.Connected)
        {
            Transition(CallState.Disconnected);
        }
    }

    // After the inputs posted before it: a track published again by a rejoin is sent on before the broadcast says it is connected.
    internal void OnRoomRecovered() => Post(_ =>
    {
        recovering = false;
        if (State == CallState.Disconnected)
        {
            Transition(CallState.Connected);
        }

        return Task.CompletedTask;
    });

    internal void OnMediaStateChanged(bool up)
    {
        publisher.SetMediaUp(up);
        Post(async cancellationToken =>
        {
            camera?.Channel.SetMediaUp(up);
            screen?.Channel.SetMediaUp(up);
            await publisher.OnMediaChangedAsync(up, cancellationToken).ConfigureAwait(false);
        });
    }

    internal void OnTrackRepublished(LiveKitLocalTrack track) =>
        Post(cancellationToken => publisher.OnRepublishedAsync(track, cancellationToken));

    internal void OnBackupStarted(LiveKitLocalTrack track) =>
        Post(cancellationToken => publisher.OnBackupStartedAsync(track, cancellationToken));

    internal void OnTrackWatchedChanged(LiveKitLocalTrack track) => publisher.OnWatchedChanged(track);

    /// <summary>The server took back one of the broadcast's tracks: a picture or the screen's sound stops being sent, the voice ends the broadcast.</summary>
    internal void OnTrackUnpublishedByServer(LiveKitLocalTrack track)
    {
        if (!publisher.OnUnpublished(track.Cid))
        {
            _ = HangUpAsync(CallEnd.RemoteHungUp);
        }
    }

    /// <summary>Ends the broadcast as the room says: it closes itself, since no handler holds it.</summary>
    internal void EndWith(LiveKitCallEnding how, string message)
    {
        if (how.Failure is { } failure)
        {
            Fail(failure, message);
        }

        _ = HangUpAsync(how.End);
    }

    /// <inheritdoc />
    protected override async ValueTask OnClosingAsync()
    {
        using IDisposable? scope = logger.BeginScope(LogScope);
        await lifetime.CancelAsync().ConfigureAwait(false);
        inputs.Writer.TryComplete();
        await setup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await publisher.DisposeLaterPublicationsAsync().ConfigureAwait(false);
        if (Voice.DetachPipeline() is { } sending)
        {
            await sending.DisposeAsync().ConfigureAwait(false);
        }

        await room.ReleaseAsync(this).ConfigureAwait(false);
        lifetime.Dispose();
    }

    private void Post(Func<CancellationToken, Task> input)
    {
        if (!inputs.Writer.TryWrite(input) && !IsClosing)
        {
            _ = inputs.Writer.WriteAsync(input).AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
    }

    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await foreach (Func<CancellationToken, Task> input in inputs.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await input(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task SetupAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await voice.PublishAsync(new LiveKitTrackOptions
            {
                Cid = cid,
                Name = TrackName,
                Source = LiveKitTrackSource.Microphone,
                Dtx = options.Dtx,
                StreamId = StreamName
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (room.Membership.Disconnect is not null)
        {
            // The membership ended under the broadcast; the room ends it.
        }
        catch (Exception exception) when (!IsClosing)
        {
            CallFailure failure = exception switch
            {
                CallException call => call.Reason,
                LiveKitRequestException => CallFailure.NotAcceptable,
                TimeoutException => CallFailure.ConnectionLost,
                _ => CallFailure.InvalidState
            };
            LiveKitAudioLog.CallSetupFailed(logger, Id, failure, exception);
            FailPublishing(failure, "The broadcast's track could not start: " + exception.Message);
        }
        catch (Exception)
        {
            // The broadcast is closing; its closing releases whatever was published.
        }
    }

    LiveKitCallScope ILiveKitPublisherHost.LogScope => LogScope;

    bool ILiveKitPublisherHost.IsClosing => IsClosing;

    RtpCaptureTimeline ILiveKitPublisherHost.Timeline => CaptureTimeline;

    private void OnSendReady()
    {
        if (State is not CallState.Connecting)
        {
            return;
        }

        CaptureTimeline.Connected();
        Voice.Route.OpenOutbound();
        screenSound?.Start();
        SetConnected();
        camera?.Channel.Start();
        screen?.Channel.Start();
        if (recovering)
        {
            Transition(CallState.Disconnected);
        }
    }

    private void FailPublishing(CallFailure failure, string message)
    {
        Fail(failure, message);
        _ = HangUpAsync();
    }
}
