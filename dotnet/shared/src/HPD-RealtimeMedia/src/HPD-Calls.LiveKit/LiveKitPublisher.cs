using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;
using HPD.Video.Pipeline;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// The call that a <see cref="LiveKitPublisher"/> publishes for: the outbound audio's home, and what happens when sending
/// becomes possible or cannot go on. The members that the publisher calls under its gate say so.
/// </summary>
internal interface ILiveKitPublisherHost
{
    string Id { get; }

    LiveKitCallScope LogScope { get; }

    bool IsClosing { get; }

    AudioPipeline? Pipeline { get; }

    RtpCaptureTimeline Timeline { get; }

    /// <summary>Attaches the pipeline the outbound audio goes to (gate held).</summary>
    void Attach(AudioPipeline sending);

    /// <summary>Pauses the outbound playbacks, taking back what was queued and not sent (gate held).</summary>
    Task PauseAudioAsync(CancellationToken cancellationToken);

    /// <summary>Attaches the sink that drops and counts what is written while the media is down (gate held).</summary>
    void AttachGap(LiveKitOutboundGap gap);

    /// <summary>Lets the paused playbacks go on (gate held).</summary>
    void ResumeAudio();

    /// <summary>The audio can be sent from now on (gate held).</summary>
    void OnSendReady();

    void FailPublishing(CallFailure failure, string message);
}

/// <summary>
/// What publishes the tracks of a call or of a broadcast: the sound when it starts and each picture with its first frame, in the
/// sizes of that frame; a picture that has outgrown what was published is published again; publishes are taken up again on the new
/// m-lines after a full rejoin; and while the room's media is down the sound goes to a gap.
/// </summary>
/// <remarks>Every member but <see cref="SetMediaUp"/> is safe from any thread; the outbound state is kept under one gate.</remarks>
internal sealed class LiveKitPublisher(
    LiveKitRoom room, LiveKitCallOptions options, ILiveKitPublisherHost host, string audioCid, CancellationToken lifetime, ILogger logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<LiveKitVideoPublication> videos = [];
    private volatile LiveKitLocalTrack? audioTrack;
    private volatile bool mediaUp = true;

    // Touched under the gate.
    private LiveKitOutboundGap? gap;
    private WebRtcTransceiver? sendingOn;
    private bool awaitingRepublish;
    private long droppedOutboundTicks;

    /// <summary>Gets the published audio track, or null before the server published it.</summary>
    public LiveKitLocalTrack? AudioTrack => audioTrack;

    /// <summary>Gets the outbound audio dropped because the room's media was down, across every gap so far.</summary>
    public TimeSpan OutboundAudioDropped => TimeSpan.FromTicks(Interlocked.Read(ref droppedOutboundTicks) + (Volatile.Read(ref gap)?.Dropped.Ticks ?? 0));

    /// <summary>Says whether the room's media is up, as the room's loop learns it; <see cref="OnMediaChangedAsync"/> acts on it.</summary>
    public void SetMediaUp(bool up) => mediaUp = up;

    /// <summary>Gets the client ids of every track that is or may be published: who may subscribe is said in these.</summary>
    public IReadOnlyList<string> Cids { get; private set; } = [audioCid];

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
            askPeer => new RtpVideoChannel(
                route, video, role, budget, host.Timeline, room.TimeProvider, room.LoggerFactory, askPeer,
                (width, height, cancellationToken) => publication!.PublishAsync(width, height, cancellationToken),
                minimumPictureSide: LiveKitMedia.MinimumPictureSide,
                outgrown: (width, height) => publication!.Outgrown(width, height),

                // The server drops a size that goes quiet; it gives a screen longer, which the pipeline's own repeats meet.
                keepSizesAlive: role == RtpVideoRole.Camera),
            wantedChanged,
            () => room.Membership.IsReceiveBandwidthLimited,
            room.TimeProvider);
        publication = new LiveKitVideoPublication(this, cids, source, name, stream, created);
        videos.Add(publication);
        Cids = [.. Cids, cids.First, cids.Second];
        return created;
    }

    /// <summary>Ends the pictures: no publication of them is under way or starts after this returns.</summary>
    public async Task DisposeVideosAsync()
    {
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

    /// <summary>Publishes the sound, waits for the room's media, and starts sending.</summary>
    public async Task PublishAudioAsync(LiveKitTrackOptions track, CancellationToken cancellationToken)
    {
        LiveKitLocalTrack published = await room.Membership.PublishTrackAsync(track, cancellationToken).ConfigureAwait(false);
        audioTrack = published;
        LiveKitAudioLog.CallTrackPublished(logger, host.Id, published.Cid, published.Sid, published.Mid);
        await room.Membership.WaitForMediaConnectedAsync(cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
            gate.Release();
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
            if (host.Pipeline is not { } running)
            {
                return;
            }

            if (!up)
            {
                await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (gap is not null && audioTrack is { } track && ReferenceEquals(sendingOn, track.Transceiver))
            {
                // The same m-line (a resume): the running pipeline sends again.
                host.Attach(running);
                EndGap();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A rejoin published a track again on a new m-line: sending moves to it.</summary>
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

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            audioTrack = track;
            if (awaitingRepublish)
            {
                await StartSendingOnAsync(track, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (host.Pipeline is not { } old || ReferenceEquals(sendingOn, track.Transceiver))
            {
                // Not sending yet: the setup sends on the track's current m-line.
                return;
            }

            AudioPipeline sending = StartSending(track.Transceiver);
            host.Attach(sending);
            sendingOn = track.Transceiver;
            EndGap();
            LiveKitAudioLog.CallTrackRepublished(logger, host.Id, track.Cid, track.Sid, track.Mid);
            await old.DisposeAsync().ConfigureAwait(false);
        }
        catch (CallException exception)
        {
            LiveKitAudioLog.CallSetupFailed(logger, host.Id, exception.Reason, exception);
            host.FailPublishing(exception.Reason, "The call's track could not be sent again after the room rejoined: " + exception.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The server took a track back: returns whether it was a picture, whose sending then ends.</summary>
    public bool OnVideoUnpublished(string cid)
    {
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

    /// <summary>Starts the audio pipeline that sends the outbound audio on the sender of a send-only m-line of the room.</summary>
    private AudioPipeline StartSending(WebRtcTransceiver transceiver) =>
        AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            MediaMap = LiveKitMedia.CreateAudioMap(transceiver),
            Codecs = room.Codecs,
            Scheduling = options.Scheduling,
            SendPacketTime = LiveKitMedia.PacketTime,
            Dtmf = options.Dtmf,
            CaptureTimeline = host.Timeline,
            LoggerFactory = room.LoggerFactory
        });

    // Gate held: the first time from the setup, or after a rejoin published the track again before the setup could send.
    private async Task StartSendingOnAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
    {
        WebRtcTransceiver transceiver = track.Transceiver;
        AudioPipeline sending = StartSending(transceiver);
        if (cancellationToken.IsCancellationRequested)
        {
            await sending.DisposeAsync().ConfigureAwait(false);
            return;
        }

        awaitingRepublish = false;
        host.Attach(sending);
        sendingOn = transceiver;
        if (!mediaUp)
        {
            await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
        }

        host.OnSendReady();
    }

    // Gate held. The playbacks pause first, taking back what the session had queued and not sent, so none of it counts as
    // played; then frames written straight to the outbound path go to the gap, which drops and counts them.
    private async Task PauseOutboundAsync(CancellationToken cancellationToken)
    {
        if (gap is not null)
        {
            return;
        }

        await host.PauseAudioAsync(cancellationToken).ConfigureAwait(false);
        var next = new LiveKitOutboundGap();
        host.AttachGap(next);
        Volatile.Write(ref gap, next);
        LiveKitAudioLog.CallOutboundPaused(logger, host.Id);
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
        host.ResumeAudio();
        Interlocked.Add(ref droppedOutboundTicks, ended.Dropped.Ticks);
        LiveKitAudioLog.CallOutboundResumed(logger, host.Id, ended.Dropped.TotalMilliseconds, ended.DroppedFrames);
    }

    /// <summary>The publication of one picture: none until its first frame, and a new track each time it is outgrown.</summary>
    private sealed class LiveKitVideoPublication(
        LiveKitPublisher publisher,
        (string First, string Second) cids,
        LiveKitTrackSource source,
        string name,
        string stream,
        LiveKitCallVideo video)
    {
        // One publication at a time.
        private readonly SemaphoreSlim publishing = new(1, 1);

        private readonly Lock state = new();

        // Touched under the state's lock: the track published now, the one it replaced, the size a republication waits for.
        private LiveKitLocalTrack? current;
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
                    video.SetWatched(track.IsWatched);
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
                LiveKitLocalTrack track = await publisher.Room.Membership.PublishTrackAsync(new LiveKitVideoTrackOptions
                {
                    Cid = string.Equals(old?.Cid, cids.First, StringComparison.Ordinal) ? cids.Second : cids.First,
                    Name = name,
                    Source = source,
                    StreamId = stream,
                    Sizes =
                    [
                        .. video.Channel.SizesFor(width, height).Select(size => new LiveKitVideoSize
                        {
                            Width = Math.Max(size.Width, 2),
                            Height = Math.Max(size.Height, 2),
                            ScaleResolutionDownBy = size.ScaleResolutionDownBy,
                            Bitrate = (int)Math.Min(size.MaxBitrate, most)
                        })
                    ]
                }, cancellationToken).ConfigureAwait(false);
                LiveKitAudioLog.CallTrackPublished(publisher.Logger, host.Id, track.Cid, track.Sid, track.Mid);
                lock (state)
                {
                    replaced = old;
                    current = track;
                    video.SetWatched(track.IsWatched);
                }

                await SendOnAsync(track, cancellationToken).ConfigureAwait(false);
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
            }
            finally
            {
                publisher.gate.Release();
            }

            await retired.ConfigureAwait(false);
        }
    }

    private LiveKitRoom Room => room;

    private LiveKitCallOptions Options => options;

    private ILiveKitPublisherHost Host => host;

    private CancellationToken Lifetime => lifetime;

    private ILogger Logger => logger;
}
