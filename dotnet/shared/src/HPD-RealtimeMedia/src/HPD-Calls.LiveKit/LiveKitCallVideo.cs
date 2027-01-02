using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.RtpTransport;
using HPD.Video.Pipeline;

namespace HPD.Calls.LiveKit;

/// <summary>
/// One picture of a LiveKit call, camera or screen: its <see cref="RtpVideoChannel"/>, the section it is published on and
/// the track of the participant it receives, and the watch for a picture the server holds back.
/// </summary>
internal sealed class LiveKitCallVideo : IAsyncDisposable
{
    /// <summary>How often a picture that may be held back is looked at.</summary>
    private static readonly TimeSpan HoldInterval = TimeSpan.FromMilliseconds(100);

    private readonly Lock gate = new();

    // What is told under the video's lock, so it takes a lock of its own, and the gate never under this one.
    private readonly Lock endedGate = new();
    private readonly CallVideoRoute route;
    private readonly Func<bool> limited;
    private readonly TimeProvider time;
    private (RtpVideoMediaMap Map, RtpSender Sender)? send;
    private (RtpVideoMediaMap Map, RtpReceiver Receiver)? receive;
    private LiveKitRemoteTrack? track;
    private VideoReceiveWanted wanted;
    private LiveKitReceiveHold hold;
    private bool serverHeld;
    private bool watched = true;
    private bool heardWatched = true;
    private bool ended;
    private ITimer? holdTimer;
    private bool disposed;

    /// <param name="source">Camera or screen share.</param>
    /// <param name="route">The video's route.</param>
    /// <param name="channel">Makes the channel, given what tells the other side the wish and the end of the picture.</param>
    /// <param name="wantedChanged">Told that the wish changed; it must not block.</param>
    /// <param name="limited">Whether the receive estimate is limited.</param>
    /// <param name="time">The clock.</param>
    public LiveKitCallVideo(
        LiveKitTrackSource source,
        CallVideoRoute route,
        Func<Action<VideoReceiveWanted>, Action<bool>, RtpVideoChannel> channel,
        Action<LiveKitCallVideo> wantedChanged,
        Func<bool> limited,
        TimeProvider time)
    {
        Source = source;
        this.route = route;
        this.limited = limited;
        this.time = time;
        wanted = route.ReceiveWanted;
        Channel = channel(next =>
        {
            lock (gate)
            {
                wanted = next;
            }

            wantedChanged(this);
        }, SetPictureEnded);
    }

    public LiveKitTrackSource Source { get; }

    public RtpVideoChannel Channel { get; }

    /// <summary>
    /// Gets a value indicating whether the application ended the picture published and none has begun since: its track is
    /// muted.
    /// </summary>
    public bool IsPictureEnded
    {
        get
        {
            lock (endedGate)
            {
                return ended;
            }
        }
    }

    /// <summary>Gets or sets what is told that <see cref="IsPictureEnded"/> changed; it must not block.</summary>
    public Action? PictureEndedChanged { get; set; }

    /// <summary>Gets the participant's track received now, or null.</summary>
    public LiveKitRemoteTrack? Track
    {
        get
        {
            lock (gate)
            {
                return track;
            }
        }
    }

    /// <summary>Gets what the track's subscription is to say now: the whole wish.</summary>
    public LiveKitTrackSettings Settings
    {
        get
        {
            lock (gate)
            {
                return new LiveKitTrackSettings
                {
                    Disabled = wanted.IsPaused,
                    MaxWidth = wanted.Request.MaxWidth,
                    MaxHeight = wanted.Request.MaxHeight,
                    MaxFrameRate = wanted.Request.MaxFrameRate
                };
            }
        }
    }

    /// <summary>Takes the section the picture is published on.</summary>
    public Task SendOnAsync((RtpVideoMediaMap Map, RtpSender Sender)? section)
    {
        lock (gate)
        {
            send = section;
            return Channel.UpdateAsync(send, receive);
        }
    }

    /// <summary>
    /// Receives a track on its m-line, or none. A muted track is kept and not received: <see cref="CallVideoState.CanReceive"/>
    /// is false until it is unmuted.
    /// </summary>
    public Task ReceiveAsync(LiveKitRemoteTrack? next, RtpVideoMediaMap? map)
    {
        lock (gate)
        {
            if (disposed)
            {
                return Task.CompletedTask;
            }

            if (next is null || !string.Equals(next.TrackSid, track?.TrackSid, StringComparison.Ordinal))
            {
                hold.Reset();
                serverHeld = false;
                route.SetReceivePaused(VideoPause.Bandwidth, false);
            }

            track = next;
            receive = next is { Info.Muted: false } && map is not null ? (map, next.Receiver) : null;
            if (next is not null)
            {
                holdTimer ??= time.CreateTimer(static video => ((LiveKitCallVideo)video!).Watch(), this, HoldInterval, HoldInterval);
            }
            else
            {
                holdTimer?.Dispose();
                holdTimer = null;
            }

            return Channel.UpdateAsync(send, receive);
        }
    }

    /// <summary>
    /// The server asks for something of the picture this side publishes, or for nothing. A picture that is watched again starts with a
    /// keyframe. While the picture is ended, and its track muted, the server asking for nothing is not said: a source that was
    /// told of it would be asked to stop, and could not start the next picture.
    /// </summary>
    public void SetWatched(bool next)
    {
        lock (gate)
        {
            heardWatched = next;
            ApplyWatchedLocked();
        }
    }

    /// <summary>What the server's watched sizes say of the picture this side publishes (<see cref="CallVideoState.PeerRequest"/>).</summary>
    public void SetPeerRequest(VideoReceiveRequest request) => route.SetPeerRequest(request);

    private void ApplyWatchedLocked()
    {
        bool next = heardWatched || IsPictureEnded;
        if (watched == next)
        {
            return;
        }

        watched = next;
        route.SetSendPaused(VideoPause.NotWatched, !next);
        if (next)
        {
            Channel.ForceKeyFrame();
        }
    }

    // Under the video's lock: nothing of the channel is taken here.
    private void SetPictureEnded(bool next)
    {
        lock (endedGate)
        {
            ended = next;
        }

        PictureEndedChanged?.Invoke();
    }

    /// <summary>Says again what is watched, once what was ended began anew.</summary>
    public void RefreshWatched()
    {
        lock (gate)
        {
            ApplyWatchedLocked();
        }
    }

    /// <summary>The server said it holds the track back, or sends it again.</summary>
    public void SetServerHeld(bool held)
    {
        lock (gate)
        {
            serverHeld = held;
            route.SetReceivePaused(VideoPause.Bandwidth, serverHeld || hold.IsHeld);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposed = true;
            holdTimer?.Dispose();
            holdTimer = null;
        }

        await Channel.DisposeAsync().ConfigureAwait(false);
    }

    private void Watch()
    {
        bool restricted = limited();
        lock (gate)
        {
            // Nothing is read, and nothing allocated, while the estimate is not limited and nothing is held.
            if (disposed || track is null)
            {
                return;
            }

            if (!restricted && !hold.IsHeld)
            {
                hold.Reset();
                return;
            }

            bool held = hold.Observe(!wanted.IsPaused, track.Info.Muted, restricted, Channel.ReceivedMediaPackets, time.GetTimestamp(), time);
            route.SetReceivePaused(VideoPause.Bandwidth, serverHeld || held);
        }
    }
}
