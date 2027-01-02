using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Video.Codecs;
using HPD.Media.LiveKit;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using HPD.Video.Pipeline;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>The call, or the broadcast, that a <see cref="LiveKitPublisher"/> publishes for.</summary>
internal interface ILiveKitPublisherHost
{
    string Id { get; }

    LiveKitCallScope LogScope { get; }

    bool IsClosing { get; }

    RtpCaptureTimeline Timeline { get; }

    /// <summary>Gets the timeline of the received screen and its sound; <see cref="Timeline"/> where nothing is received.</summary>
    RtpCaptureTimeline ScreenTimeline => Timeline;
}

/// <summary>
/// What publishes the tracks of a call or of a broadcast: the voice when it starts, the screen's sound with its first write,
/// and each picture with its first frame, in the
/// sizes of that frame; a picture that has outgrown what was published is published again; publishes are taken up again on the new
/// m-lines after a full rejoin; and while the room's media is down the sound goes to a gap.
/// </summary>
/// <remarks>Every member but <see cref="SetMediaUp"/> is safe from any thread; the outbound state is kept under one gate.</remarks>
internal sealed class LiveKitPublisher(
    LiveKitRoom room, LiveKitCallOptions options, ILiveKitPublisherHost host, CancellationToken lifetime, ILogger logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    // How much of the screen's sound is held before the server has its track.
    private static readonly TimeSpan HeldAudio = TimeSpan.FromSeconds(1);

    private readonly List<LiveKitAudioPublication> audios = [];
    private readonly List<LiveKitVideoPublication> videos = [];
    private LiveKitScreenAudio? screenAudio;
    private volatile bool mediaUp = true;

    /// <summary>Says whether the room's media is up, as the room's loop learns it; <see cref="OnMediaChangedAsync"/> acts on it.</summary>
    public void SetMediaUp(bool up) => mediaUp = up;

    /// <summary>Gets the client ids of every track that is or may be published: who may subscribe is said in these.</summary>
    public IReadOnlyList<string> Cids { get; private set; } = [];

    /// <summary>Makes one audio: published once <see cref="LiveKitAudioPublication.PublishAsync"/> is called.</summary>
    /// <param name="channel">The audio's channel.</param>
    /// <param name="cid">The client id of its track.</param>
    /// <param name="encoding">How it is encoded.</param>
    /// <param name="dtmf">The phone keys its pipeline sends, for the voice; null for another audio.</param>
    /// <param name="sendReady">The audio can be sent from now on (gate held).</param>
    /// <param name="failed">The audio cannot be sent any more (gate held).</param>
    public LiveKitAudioPublication CreateAudio(
        RtpAudioChannel channel, string cid, AudioEncodingOptions encoding, RtpDtmfOptions? dtmf, Action sendReady,
        Action<CallFailure, string> failed)
    {
        var created = new LiveKitAudioPublication(this, channel, cid, encoding, dtmf, sendReady, failed);
        audios.Add(created);
        Cids = [.. Cids, cid];
        return created;
    }

    /// <summary>
    /// Makes the screen's sound: nothing is published until the first write after <see cref="LiveKitScreenAudio.Start"/>.
    /// What it cannot send ends nothing but itself.
    /// </summary>
    /// <param name="channel">The audio's channel.</param>
    /// <param name="cid">The client id of its track.</param>
    /// <param name="encoding">How it is encoded.</param>
    /// <param name="name">The track's name.</param>
    /// <param name="stream">The stream the track shares with the screen's picture.</param>
    public LiveKitScreenAudio CreateScreenAudio(
        RtpAudioChannel channel, string cid, AudioEncodingOptions encoding, string name, string stream)
    {
        var created = new LiveKitScreenAudio(this, channel, new LiveKitTrackOptions
        {
            Cid = cid,
            Name = name,
            Source = LiveKitTrackSource.ScreenShareAudio,
            StreamId = stream,

            // The defaults are those of a microphone.
            Stereo = true,
            Dtx = false
        });
        created.Publication = CreateAudio(channel, cid, encoding, dtmf: null, static () => { }, (_, _) => created.FailLocked(null));
        screenAudio = created;
        return created;
    }

    /// <summary>Makes one picture: its channel now, and its publication with its first frame.</summary>
    /// <param name="route">The video's route.</param>
    /// <param name="video">The video options.</param>
    /// <param name="role">Camera or screen share.</param>
    /// <param name="budget">What the pictures share.</param>
    /// <param name="cids">
    /// Two client ids, taken in turn: a picture published again is a new track, and it is published before the old one goes.
    /// </param>
    /// <param name="name">The track's name.</param>
    /// <param name="stream">The stream the track belongs to.</param>
    /// <param name="wantedChanged">Told that what is wanted of the received picture changed; it must not block.</param>
    public LiveKitCallVideo CreateVideo(
        CallVideoRoute route, RtpVideoOptions video, RtpVideoRole role, RtpVideoBudget budget,
        (string First, string Second) cids, string name, string stream, Action<LiveKitCallVideo> wantedChanged)
    {
        LiveKitTrackSource source = role == RtpVideoRole.Camera ? LiveKitTrackSource.Camera : LiveKitTrackSource.ScreenShare;
        LiveKitVideoPublication? publication = null;
        var created = new LiveKitCallVideo(
            source,
            route,
            (askPeer, pictureEnded) => new RtpVideoChannel(
                route, video, role, budget, role == RtpVideoRole.Screen ? host.ScreenTimeline : host.Timeline, room.TimeProvider, room.LoggerFactory, askPeer,
                (width, height, cancellationToken) => publication!.PublishAsync(width, height, cancellationToken),
                minimumPictureSide: LiveKitMedia.MinimumPictureSide,
                outgrown: (width, height) => publication!.Outgrown(width, height),

                // The server drops a size that goes quiet; it gives a screen longer, which the pipeline's own repeats meet.
                keepSizesAlive: role == RtpVideoRole.Camera,
                pictureEnded: pictureEnded,

                // The server leaves upper layers out for a viewer on a weak path, and for one that asked for fewer pictures.
                scalabilityMode: VideoScalabilityMode.L1T3),
            wantedChanged,
            () => room.Membership.IsReceiveBandwidthLimited,
            room.TimeProvider);
        publication = new LiveKitVideoPublication(this, video, cids, source, name, stream, created);
        created.PictureEndedChanged = publication.FollowPictureEnded;
        videos.Add(publication);
        Cids = [.. Cids, cids.First, cids.Second];
        return created;
    }

    /// <summary>Ends what is published by a first write: no publication of a picture or of the screen's sound is under way or starts after this returns.</summary>
    public async Task DisposeLaterPublicationsAsync()
    {
        if (screenAudio is not null)
        {
            await screenAudio.DisposeAsync().ConfigureAwait(false);
        }

        foreach (LiveKitVideoPublication video in videos)
        {
            await video.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The server asks for something of a published track, or for nothing.</summary>
    public void OnWatchedChanged(LiveKitLocalTrack track)
    {
        foreach (LiveKitVideoPublication video in videos)
        {
            video.OnWatchedChanged(track);
        }
    }

    /// <summary>The backup codec of a published picture is asked for, and its sender is there.</summary>
    public async Task OnBackupStartedAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
    {
        foreach (LiveKitVideoPublication video in videos)
        {
            if (video.Owns(track.Cid))
            {
                await video.OnBackupStartedAsync(track, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Runs an action under the outbound gate, in order with what starts and pauses the sending.</summary>
    public async Task UnderGateAsync(Action action, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            action();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Stops the outbound audio while the media is down, and lets it go on once a resume brought it back.</summary>
    public async Task OnMediaChangedAsync(bool up, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (LiveKitAudioPublication audio in audios)
            {
                await audio.OnMediaChangedAsync(up, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A rejoin published a track again on a new m-line: its owner, found by the client id, moves its sending to it.</summary>
    public async Task OnRepublishedAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
    {
        foreach (LiveKitVideoPublication video in videos)
        {
            if (video.Owns(track.Cid))
            {
                await video.OnRepublishedAsync(track, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        foreach (LiveKitAudioPublication audio in audios)
        {
            if (audio.Owns(track.Cid))
            {
                await audio.OnRepublishedAsync(track, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// The server took a track back: returns whether it was a picture or the screen's sound, whose sending then ends.
    /// </summary>
    public bool OnUnpublished(string cid)
    {
        if (screenAudio?.Publication.Owns(cid) == true)
        {
            _ = screenAudio.FailAsync();
            return true;
        }

        foreach (LiveKitVideoPublication video in videos)
        {
            if (video.Owns(cid))
            {
                video.OnUnpublished(cid);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The publication of one audio: its track, the m-line its channel sends on, and where its frames go while the room's media
    /// is down.
    /// </summary>
    internal sealed class LiveKitAudioPublication(
        LiveKitPublisher publisher,
        RtpAudioChannel channel,
        string cid,
        AudioEncodingOptions encoding,
        RtpDtmfOptions? dtmf,
        Action sendReady,
        Action<CallFailure, string> failed)
    {
        private volatile LiveKitLocalTrack? current;

        // Touched under the publisher's gate.
        private LiveKitOutboundGap? gap;
        private WebRtcTransceiver? sendingOn;
        private bool awaitingRepublish;
        private bool over;
        private long droppedOutboundTicks;

        /// <summary>Gets the published track, or null before the server published it.</summary>
        public LiveKitLocalTrack? Track => current;

        /// <summary>Gets the outbound audio dropped because the room's media was down, across every gap so far.</summary>
        public TimeSpan OutboundDropped => TimeSpan.FromTicks(Interlocked.Read(ref droppedOutboundTicks) + (Volatile.Read(ref gap)?.Dropped.Ticks ?? 0));

        public bool Owns(string other) => string.Equals(other, cid, StringComparison.Ordinal);

        /// <summary>Gate held: the audio is not sent any more, whatever a publication under way or a rejoin brings.</summary>
        public void StopLocked() => over = true;

        /// <summary>Publishes the sound, waits for the room's media, and starts sending.</summary>
        public async Task PublishAsync(LiveKitTrackOptions track, CancellationToken cancellationToken)
        {
            LiveKitLocalTrack published = await publisher.Room.Membership.PublishTrackAsync(track, cancellationToken).ConfigureAwait(false);
            current = published;
            LiveKitAudioLog.CallTrackPublished(publisher.Logger, publisher.Host.Id, published.Cid, published.Sid, published.Mid);
            await publisher.Room.Membership.WaitForMediaConnectedAsync(cancellationToken).ConfigureAwait(false);
            await publisher.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A rejoin may be publishing the track again on a new m-line: it then starts sending once that is negotiated.
                if (published.Transceiver.Negotiation is null)
                {
                    awaitingRepublish = true;
                    return;
                }

                await StartSendingOnAsync(published, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                publisher.gate.Release();
            }
        }

        // Gate held.
        public async Task OnMediaChangedAsync(bool up, CancellationToken cancellationToken)
        {
            if (channel.Pipeline is not { } running)
            {
                return;
            }

            if (!up)
            {
                await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (gap is not null && current is { } track && ReferenceEquals(sendingOn, track.Transceiver))
            {
                // The same m-line (a resume): the running pipeline sends again.
                channel.SetPipeline(running);
                EndGap();
            }
        }

        public async Task OnRepublishedAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
        {
            ILiveKitPublisherHost host = publisher.Host;
            await publisher.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (over)
                {
                    return;
                }

                current = track;
                if (awaitingRepublish)
                {
                    await StartSendingOnAsync(track, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (channel.Pipeline is not { } old || ReferenceEquals(sendingOn, track.Transceiver))
                {
                    // Not sending yet: the setup sends on the track's current m-line.
                    return;
                }

                AudioPipeline sending = StartSending(track.Transceiver);
                channel.SetPipeline(sending);
                sendingOn = track.Transceiver;
                EndGap();
                LiveKitAudioLog.CallTrackRepublished(publisher.Logger, host.Id, track.Cid, track.Sid, track.Mid);
                await old.DisposeAsync().ConfigureAwait(false);
            }
            catch (CallException exception)
            {
                LiveKitAudioLog.CallSetupFailed(publisher.Logger, host.Id, exception.Reason, exception);
                failed(exception.Reason, "The call's track could not be sent again after the room rejoined: " + exception.Message);
            }
            finally
            {
                publisher.gate.Release();
            }
        }

        // Starts the audio pipeline that sends the outbound audio on the sender of a send-only m-line of the room.
        private AudioPipeline StartSending(WebRtcTransceiver transceiver) =>
            AudioPipeline.Start(new AudioPipelineOptions
            {
                Sender = transceiver.Sender,
                MediaMap = LiveKitMedia.CreateAudioMap(transceiver),
                Codecs = publisher.Room.Codecs,
                Encoding = encoding,
                Scheduling = publisher.Options.Scheduling,
                SendPacketTime = LiveKitMedia.PacketTime,
                Dtmf = dtmf ?? new(),
                CaptureTimeline = publisher.Host.Timeline,
                LoggerFactory = publisher.Room.LoggerFactory
            });

        // Gate held: the first time from the setup, or after a rejoin published the track again before the setup could send.
        private async Task StartSendingOnAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
        {
            WebRtcTransceiver transceiver = track.Transceiver;
            if (over)
            {
                return;
            }

            AudioPipeline sending = StartSending(transceiver);
            if (cancellationToken.IsCancellationRequested)
            {
                await sending.DisposeAsync().ConfigureAwait(false);
                return;
            }

            awaitingRepublish = false;
            channel.SetPipeline(sending);
            sendingOn = transceiver;
            if (!publisher.mediaUp)
            {
                await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
            }

            sendReady();
        }

        // Gate held. The playbacks pause first, taking back what the session had queued and not sent, so none of it counts as
        // played; then frames written straight to the outbound path go to the gap, which drops and counts them.
        private async Task PauseOutboundAsync(CancellationToken cancellationToken)
        {
            if (gap is not null)
            {
                return;
            }

            await channel.Route.PauseForCallKindAsync(cancellationToken).ConfigureAwait(false);
            var next = new LiveKitOutboundGap();
            channel.Route.AttachOutbound(next, next);
            Volatile.Write(ref gap, next);
            LiveKitAudioLog.CallOutboundPaused(publisher.Logger, publisher.Host.Id);
        }

        // Gate held, the session attached: what was written straight to the outbound path meanwhile is counted as dropped, and
        // the paused playbacks go on.
        private void EndGap()
        {
            if (Volatile.Read(ref gap) is not { } ended)
            {
                return;
            }

            Volatile.Write(ref gap, null);
            channel.Route.ResumeForCallKind();
            Interlocked.Add(ref droppedOutboundTicks, ended.Dropped.Ticks);
            LiveKitAudioLog.CallOutboundResumed(publisher.Logger, publisher.Host.Id, ended.Dropped.TotalMilliseconds, ended.DroppedFrames);
        }
    }

    /// <summary>
    /// The sound of the shared screen: whether it is received and sent, and its publication, made by the first write. What is
    /// written before the server has the track is held, up to 1 s. A publication the server refuses, and a track it takes
    /// back, end the sending of this sound and nothing else.
    /// </summary>
    internal sealed class LiveKitScreenAudio(LiveKitPublisher publisher, RtpAudioChannel channel, LiveKitTrackOptions track)
    {
        private readonly Lock state = new();

        // Touched under the state's lock.
        private bool receiving;
        private bool sending;
        private bool failed;
        private bool stopped;
        private Task publishing = Task.CompletedTask;

        /// <summary>Gets the audio's channel.</summary>
        public RtpAudioChannel Channel => channel;

        /// <summary>Gets or sets the publication behind it.</summary>
        public LiveKitAudioPublication Publication { get; set; } = null!;

        /// <summary>Gate held: the room lets this side send from now on.</summary>
        public void Start()
        {
            lock (state)
            {
                // A recovery connects the call or the broadcast again: what was started goes on.
                if (sending || failed || stopped)
                {
                    return;
                }

                // No more than the pipeline's queue takes at once when it gets what was held.
                TimeSpan queue = publisher.Options.Scheduling?.MaxQueuedDuration ?? HeldAudio;
                channel.HoldOutbound(queue < HeldAudio ? queue : HeldAudio, OnFirstWrite);
                channel.Route.OpenOutbound();
                sending = true;
                channel.Route.SetDirections(receiving, sending);
            }
        }

        /// <summary>Says whether a track of the participant is received.</summary>
        public void SetReceiving(bool on)
        {
            lock (state)
            {
                receiving = on;
                channel.Route.SetDirections(receiving, sending);
            }
        }

        public async Task FailAsync()
        {
            try
            {
                await publisher.UnderGateAsync(() => FailLocked(null), publisher.Lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (publisher.Lifetime.IsCancellationRequested)
            {
            }
        }

        /// <summary>Gate held: ends the sending for good.</summary>
        public void FailLocked(Exception? exception)
        {
            lock (state)
            {
                if (failed || stopped)
                {
                    return;
                }

                failed = true;
                sending = false;
                Publication.StopLocked();
                AudioPipeline? running = channel.DetachPipeline();
                channel.Route.SetDirections(receiving, sending);
                LiveKitAudioLog.CallScreenAudioFailed(publisher.Logger, publisher.Host.Id, exception);
                if (running is not null)
                {
                    _ = running.DisposeAsync().AsTask();
                }
            }
        }

        // After the host's lifetime was cancelled, which ends a publication under way.
        public async Task DisposeAsync()
        {
            Task last;
            lock (state)
            {
                stopped = true;
                last = publishing;
            }

            await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (channel.DetachPipeline() is { } running)
            {
                await running.DisposeAsync().ConfigureAwait(false);
            }
        }

        // On the writer's thread.
        private void OnFirstWrite()
        {
            lock (state)
            {
                if (!failed && !stopped)
                {
                    publishing = Task.Run(PublishAsync);
                }
            }
        }

        private async Task PublishAsync()
        {
            ILiveKitPublisherHost host = publisher.Host;
            using IDisposable? scope = publisher.Logger.BeginScope(host.LogScope);
            CancellationToken lifetime = publisher.Lifetime;
            try
            {
                await Publication.PublishAsync(track, lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (publisher.Room.Membership.Disconnect is not null)
            {
                // The membership ended under the call; the room ends every call as the ending table says.
            }
            catch (Exception exception)
            {
                // A sound that cannot be published ends neither the call nor its voice. A closing call releases whatever
                // was published.
                if (!host.IsClosing)
                {
                    await publisher.UnderGateAsync(() => FailLocked(exception), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The publication of one picture: none until its first frame, and a new track each time it is outgrown.</summary>
    private sealed class LiveKitVideoPublication(
        LiveKitPublisher publisher,
        RtpVideoOptions options,
        (string First, string Second) cids,
        LiveKitTrackSource source,
        string name,
        string stream,
        LiveKitCallVideo video)
    {
        // One publication at a time.
        private readonly SemaphoreSlim publishing = new(1, 1);

        private readonly Lock state = new();

        // Touched under the state's lock: the track published now, the one it replaced, the size a republication waits for, and
        // its sizes.
        private LiveKitLocalTrack? current;
        private LiveKitVideoSize[] sizes = [];

        // What mutes and unmutes the track, one change after the other. A lock of its own: it is asked for under the video's lock,
        // which is taken under the state's.
        private readonly Lock muteState = new();
        private Task muting = Task.CompletedTask;
        private bool muteStopped;
        private LiveKitLocalTrack? replaced;
        private (int Width, int Height)? outgrownTo;
        private Task republishing = Task.CompletedTask;
        private bool stopped;

        // Touched under the publisher's gate.
        private WebRtcTransceiver? on;

        public bool Owns(string cid) =>
            string.Equals(cid, cids.First, StringComparison.Ordinal) || string.Equals(cid, cids.Second, StringComparison.Ordinal);

        public void OnUnpublished(string cid)
        {
            lock (state)
            {
                // The server taking back the track that was replaced changes nothing.
                if (current is not null && !string.Equals(current.Cid, cid, StringComparison.Ordinal))
                {
                    return;
                }
            }

            video.Channel.FailSending();
        }

        public void OnWatchedChanged(LiveKitLocalTrack track)
        {
            lock (state)
            {
                if (ReferenceEquals(current, track))
                {
                    ApplyWatchedLocked(track);
                }
            }
        }

        public async Task OnRepublishedAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
        {
            lock (state)
            {
                if (ReferenceEquals(replaced, track))
                {
                    return;
                }
            }

            await SendOnAsync(track, cancellationToken).ConfigureAwait(false);

            // The track was published again as it was when the room was left: what has changed since is said now.
            FollowPictureEnded();
        }

        /// <summary>The picture was ended, or began anew: the track is muted, or unmuted. Returns at once.</summary>
        public void FollowPictureEnded()
        {
            lock (muteState)
            {
                if (!muteStopped)
                {
                    Task before = muting;
                    muting = Task.Run(() => MuteAsync(before));
                }
            }
        }

        private async Task MuteAsync(Task before)
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            bool ended = video.IsPictureEnded;
            LiveKitLocalTrack? track;
            lock (state)
            {
                track = current;
            }

            // Without a track there is nothing to mute yet: it is published as it is to be.
            if (track is { IsUnpublished: false } && track.Muted != ended)
            {
                try
                {
                    await publisher.Room.Membership.SetTrackMutedAsync(track, ended, publisher.Lifetime).ConfigureAwait(false);
                    if (!ended)
                    {
                        // What was sent while the server still had it muted went to nobody.
                        video.Channel.ForceKeyFrame();
                    }
                }
                catch (OperationCanceledException) when (publisher.Lifetime.IsCancellationRequested)
                {
                }
                catch (InvalidOperationException)
                {
                    // The track is being published again, or the membership ended: a rejoin says it again, or nothing has to.
                }
            }

            if (!video.IsPictureEnded)
            {
                video.RefreshWatched();
            }
        }

        // Under the state's lock.
        private void ApplyWatchedLocked(LiveKitLocalTrack track)
        {
            bool watched = track.IsWatched;

            // The pause covers the change of the request: between the two nobody is to read a larger one than either.
            if (!watched)
            {
                video.SetWatched(false);
            }

            // The server names sizes by rank. The largest, and none, are no limit; another is the size the picture was
            // published with at that rank, and the publication keeps its size while the source is asked for less.
            int largest = track.LargestWatchedEncoding;
            video.SetPeerRequest(largest >= 0 && largest < sizes.Length - 1
                ? new VideoReceiveRequest { MaxWidth = sizes[largest].Width, MaxHeight = sizes[largest].Height }
                : VideoReceiveRequest.Full);
            if (watched)
            {
                video.SetWatched(true);
            }
        }

        /// <summary>Publishes the picture with the sizes of its first frame, and gives it the m-line to send on.</summary>
        public async Task PublishAsync(int width, int height, CancellationToken cancellationToken)
        {
            await publishing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await PublishTrackAsync(width, height, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                publishing.Release();
            }
        }

        /// <summary>The picture no longer fits what was published: it is published again. Returns at once.</summary>
        public void Outgrown(int width, int height)
        {
            lock (state)
            {
                if (stopped)
                {
                    return;
                }

                bool waiting = outgrownTo is not null;
                outgrownTo = (width, height);
                if (!waiting)
                {
                    Task before = republishing;
                    republishing = Task.Run(() => RepublishAsync(before));
                }
            }
        }

        public async Task DisposeAsync()
        {
            Task last;
            lock (state)
            {
                stopped = true;
                last = republishing;
            }

            // The channel first: it cancels the publication it waits for, and no longer says it is outgrown.
            await video.DisposeAsync().ConfigureAwait(false);
            await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Task muted;
            lock (muteState)
            {
                muteStopped = true;
                muted = muting;
            }

            await muted.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private async Task RepublishAsync(Task before)
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                await publishing.WaitAsync(publisher.Lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                (int Width, int Height) size;
                lock (state)
                {
                    // Without a track the first publication failed, and the picture is over.
                    if (outgrownTo is not { } next || current is not { IsUnpublished: false })
                    {
                        outgrownTo = null;
                        return;
                    }

                    outgrownTo = null;
                    size = next;
                }

                await PublishTrackAsync(size.Width, size.Height, publisher.Lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (publisher.Lifetime.IsCancellationRequested)
            {
            }
            finally
            {
                publishing.Release();
            }
        }

        // Under `publishing`. A track that replaces another is sent on before the other is unpublished, so that the picture
        // goes from one sender to the next without a time on none, which would lose the picture that is held.
        private async Task PublishTrackAsync(int width, int height, CancellationToken cancellationToken)
        {
            ILiveKitPublisherHost host = publisher.Host;
            using IDisposable? scope = publisher.Logger.BeginScope(host.LogScope);
            LiveKitLocalTrack? old;
            lock (state)
            {
                old = current;
            }

            try
            {
                long most = Math.Min(publisher.Options.Video?.MaxBitrate ?? int.MaxValue, int.MaxValue);
                LiveKitVideoSize[] published =
                [
                    .. video.Channel.SizesFor(width, height).Select(size => new LiveKitVideoSize
                    {
                        Width = Math.Max(size.Width, 2),
                        Height = Math.Max(size.Height, 2),
                        ScaleResolutionDownBy = size.ScaleResolutionDownBy,
                        Bitrate = (int)Math.Min(size.MaxBitrate, most)
                    })
                ];
                LiveKitLocalTrack track = await publisher.Room.Membership.PublishTrackAsync(new LiveKitVideoTrackOptions
                {
                    Cid = string.Equals(old?.Cid, cids.First, StringComparison.Ordinal) ? cids.Second : cids.First,
                    Name = name,
                    Source = source,
                    StreamId = stream,
                    Muted = video.IsPictureEnded,
                    Codecs = LiveKitMedia.VideoCapabilities(options, source == LiveKitTrackSource.ScreenShare),
                    Sizes = published,
                    HasBackup = true
                }, cancellationToken).ConfigureAwait(false);
                LiveKitAudioLog.CallTrackPublished(publisher.Logger, host.Id, track.Cid, track.Sid, track.Mid);
                lock (state)
                {
                    replaced = old;
                    current = track;
                    sizes = published;
                    ApplyWatchedLocked(track);
                }

                await SendOnAsync(track, cancellationToken).ConfigureAwait(false);
                FollowPictureEnded();
                if (old is { IsUnpublished: false })
                {
                    await publisher.Room.Membership.UnpublishTrackAsync(old, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException) when (publisher.Room.Membership.Disconnect is not null)
            {
                // The membership ended under the call; the room ends every call as the ending table says.
            }
            catch (Exception exception)
            {
                // A picture that cannot be published ends neither the call nor its sound. A closing call releases whatever
                // was published. One that cannot be published again stays as it was published.
                if (host.IsClosing)
                {
                    return;
                }

                if (old is null)
                {
                    LiveKitAudioLog.CallVideoFailed(publisher.Logger, host.Id, source, exception);
                    video.Channel.FailSending();
                }
                else
                {
                    LiveKitAudioLog.CallVideoNotRepublished(publisher.Logger, host.Id, source, exception);
                }
            }
        }

        private async Task SendOnAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
        {
            Task retired = Task.CompletedTask;
            await publisher.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                WebRtcTransceiver transceiver = track.Transceiver;

                // Without a negotiation a rejoin is publishing it again, and reports the new m-line.
                if (ReferenceEquals(on, transceiver) || transceiver.Negotiation is null)
                {
                    return;
                }

                RtpVideoMediaMap? map = LiveKitMedia.CreateVideoMap(transceiver, previous: null);
                if (map is null)
                {
                    LiveKitAudioLog.CallVideoFailed(publisher.Logger, publisher.Host.Id, source,
                        new CallException(CallFailure.NoCommonCodec, $"The negotiated video of m-line {transceiver.Mid} has no usable codec."));
                    video.Channel.FailSending();
                    return;
                }

                on = transceiver;
                retired = video.SendOnAsync((map, transceiver.Sender));
                if (track.Backup is not null)
                {
                    retired = SendBackup(track);
                }
            }
            finally
            {
                publisher.gate.Release();
            }

            await retired.ConfigureAwait(false);
        }

        public async Task OnBackupStartedAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
        {
            Task retired = Task.CompletedTask;
            await publisher.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Before the track itself is sent on, that is where the backup starts too.
                if (ReferenceEquals(on, track.Transceiver))
                {
                    retired = SendBackup(track);
                }
            }
            finally
            {
                publisher.gate.Release();
            }

            await retired.ConfigureAwait(false);
        }

        // Under the publisher's gate. A backup without a usable codec leaves its viewers without a picture, as before it was asked for.
        private Task SendBackup(LiveKitLocalTrack track) =>
            track.Backup is { } backup && LiveKitMedia.CreateVideoMap(backup, previous: null) is { CanSend: true } map
                ? video.Channel.SendBackupOnAsync(map, backup.Sender)
                : Task.CompletedTask;
    }

    private LiveKitRoom Room => room;

    private LiveKitCallOptions Options => options;

    private ILiveKitPublisherHost Host => host;

    private CancellationToken Lifetime => lifetime;

    private ILogger Logger => logger;
}
