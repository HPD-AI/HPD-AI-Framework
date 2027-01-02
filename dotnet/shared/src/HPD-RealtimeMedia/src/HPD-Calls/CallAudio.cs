#nullable enable

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>
/// One audio of a call, <see cref="Call.Audio"/> (the caller's voice) or <see cref="Call.ScreenAudio"/> (the sound of a
/// shared screen): the inbound and outbound endpoints, real-time playback, what the listener has heard, and the audio
/// counters. It is never null, and its endpoints exist before the call is admitted and stay the same for the whole call, so
/// audio can be wired up front.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IsSupported"/> says whether the route carries this audio. When it is false, <see cref="Inbound"/> has ended,
/// <see cref="Outbound"/> refuses writes and <see cref="ReadStatesAsync"/> ends at once, so one handler serves every route.
/// </para>
/// <para>
/// Inbound audio arrives once media flows, and outbound frames are dropped until the call kind opens its outbound path: on
/// connect, or earlier for early media the call kind starts on purpose.
/// </para>
/// <para>
/// Directions come and go during a call (<see cref="State"/>, <see cref="ReadStatesAsync"/>); the endpoints stay, and end
/// with the call, or before it when the call kind ends this audio (<see cref="CallAudioRoute.EndAsync"/>). While the call does not receive, the frames that waited are dropped and a reader waits; the first
/// frame after it returns has <see cref="AudioFrameFlags.Discontinuity"/>. While the call does not send, what is written is
/// dropped, and <see cref="Playback"/> stands still.
/// </para>
/// <para>
/// <see cref="ReadAsync"/> reads the inbound audio until the call ends, and <see cref="PlayAsync(IAudioSource, CancellationToken)"/>
/// plays a source in real time, converted to the call's format. <see cref="Playback"/> says how much of the outbound audio
/// the listener has heard, and <see cref="ClearAsync"/> reports where a clear cut it off.
/// </para>
/// </remarks>
public sealed partial class CallAudio
{
    private readonly Call call;
    private readonly AudioPlayback playback = new();
    private readonly CancellationTokenSource endedSource = new();
    private IAudioFrameViewSink? directSink;
    private int inboundFrameCapacity;
    private Func<AudioStatistics>? statisticsSource;
    private volatile bool supported;
    private volatile bool ended;
    private readonly object endpointGate = new();
    private BoundedAudioFramePipe? inboundPipe;
    private IAudioSource? inboundSource;
    private IAudioFrameViewSink? inboundSink;
    private OutboundProxy? outbound;
    private AudioFormat endpointFormat;
    private volatile bool endpointsCreated;
    private volatile bool canReceive;
    private volatile bool canSend;
    private volatile bool discontinuity;
    private int sendStops;
    private readonly StateBroadcast<CallAudioState> states;

    internal CallAudio(Call call, IAudioFrameViewSink? inboundAudioSink, int inboundFrameCapacity)
    {
        this.call = call;
        directSink = inboundAudioSink;
        this.inboundFrameCapacity = inboundFrameCapacity;
        states = new StateBroadcast<CallAudioState>(call, default, completed: true);
    }

    /// <summary>Gets a value indicating whether the route carries this audio; fixed for the call.</summary>
    public bool IsSupported => supported;

    /// <summary>
    /// Gets decoded audio from the peer; it ends when the call ends. It is a source that is already completed when a sink
    /// (<see cref="CallAudioOptions.InboundAudioSink"/>) receives the frames instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">The call kind has not created its audio endpoints; every call kind creates them before the call is admitted.</exception>
    public IAudioSource Inbound => Volatile.Read(ref inboundSource) ?? (supported ? throw NoEndpoints() : Unsupported.Source);

    /// <summary>
    /// Gets the sink for audio to send, in the call's format (<see cref="IAudioSink.PreferredFormat"/>). It stays open until
    /// the call ends; while the call does not send (<see cref="State"/>) what is written is dropped.
    /// </summary>
    /// <exception cref="InvalidOperationException">The call kind has not created its audio endpoints; every call kind creates them before the call is admitted.</exception>
    public IAudioSink Outbound => (IAudioSink?)Volatile.Read(ref outbound) ?? (supported ? throw NoEndpoints() : Unsupported.Sink);

    /// <summary>Gets which audio directions run now, as negotiated; both false before the call kind creates its endpoints.</summary>
    public CallAudioState State => states.Current;

    /// <summary>Reads the state, starting with the current one, until the call closes. Any number of readers may read at once.</summary>
    /// <param name="cancellationToken">Stops reading. When it fires because the call ended, the enumeration ends without an exception.</param>
    public IAsyncEnumerable<CallAudioState> ReadStatesAsync(CancellationToken cancellationToken = default) =>
        states.ReadAsync(cancellationToken);

    /// <summary>Gets the audio counters.</summary>
    public AudioStatistics Statistics => Volatile.Read(ref statisticsSource)?.Invoke() ?? default;

    /// <summary>
    /// Gets what the listener has heard of <see cref="Outbound"/>: the audio played and still queued, marks in the
    /// audio, and the playback changes, with the accuracy the call's route allows.
    /// </summary>
    public AudioPlayback Playback => playback;

    /// <summary>
    /// Drops the outbound audio written but not yet played, such as speech the listener interrupted, and returns where the
    /// cut fell on the playback timeline (<see cref="Playback"/>). A running <see cref="PlayAsync(IAudioSource, CancellationToken)"/>
    /// stops with <see cref="AudioPlaybackOutcome.Cleared"/>, and pending marks resolve as <see cref="AudioPlaybackMarkOutcome.Cleared"/>.
    /// </summary>
    /// <remarks>
    /// On a carrier the call also tells the carrier to drop the audio it buffered; <see cref="AudioPlaybackClear.PlayedAt"/>
    /// is then the last position the carrier confirmed plus the time since, at most what was sent. On RTP it is the exact
    /// position sent. Completes at once, with nothing discarded, when the call does not send or keeps no queue. While the
    /// playbacks are paused (<see cref="PauseAsync"/>) the clear ends them at the pause point, counts the audio
    /// they kept as discarded, and ends the application's pause.
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting for the clear.</param>
    public ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken = default) =>
        Volatile.Read(ref outbound) is { } proxy
            ? playback.ClearAsync(proxy, cancellationToken)
            : new ValueTask<AudioPlaybackClear>(new AudioPlaybackClear(playback.Played, TimeSpan.Zero));

    /// <summary>
    /// Pauses the running playbacks (<see cref="PlayAsync(IAudioSource, CancellationToken)"/>) and returns where the pause
    /// fell on the playback timeline (<see cref="Playback"/>): they stop writing, the outbound path (and a carrier's buffer)
    /// drops what they queued, and each keeps the audio of its own that had not played, so nothing is lost. The running
    /// playbacks stay open, paused, until <see cref="Resume"/> sends the kept audio first and goes on with the
    /// same playback; the timeline stays continuous, so what played is still exact.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While paused: <see cref="ClearAsync"/> ends the playbacks as <see cref="AudioPlaybackOutcome.Cleared"/>
    /// at the pause point and discards the kept audio; the call ending ends them as <see cref="AudioPlaybackOutcome.CallEnded"/>
    /// with the pause point as what played; a playback's own cancellation ends it as <see cref="AudioPlaybackOutcome.Canceled"/>
    /// the same way. A <see cref="PlayAsync(IAudioSource, CancellationToken)"/> started while paused starts paused: it writes
    /// nothing until the pause ends, and a clear ends it at once. Marks placed in the paused audio stay pending and are
    /// reached when the audio plays after the resume. Frames written straight to <see cref="Outbound"/> are not paused.
    /// <see cref="AudioPlayback.IsPaused"/> says whether a pause is in effect, and <see cref="AudioPlayback.ReadEventsAsync"/>
    /// reports <see cref="AudioPlaybackEventKind.Paused"/> and <see cref="AudioPlaybackEventKind.Resumed"/>.
    /// </para>
    /// <para>
    /// The pause point is as exact as the call's <see cref="AudioPlayback.Accuracy"/>: on RTP (WebRTC, SIP) and LiveKit
    /// it is what was sent and the kept audio is exactly what was not; on a carrier with marks it is the carrier's
    /// confirmed position plus the time since, and the carrier is told to drop its buffer. A carrier that cannot clear
    /// plays what it buffered, which counts as played. A call kind whose outbound path does not track playback counts
    /// audio as played once handed over: its queue is not cleared, it plays out, and the pause falls after it.
    /// </para>
    /// <para>
    /// Idempotent: pausing while paused returns the pause in effect. With nothing playing it does nothing and returns
    /// <see cref="AudioPlaybackPause.Paused"/> false with the played position. A SIP call this side holds pauses its
    /// playbacks the same way, independently of this pause: playback resumes once neither holds it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting for the outbound path to clear; the playbacks then pause after what was already queued.</param>
    public ValueTask<AudioPlaybackPause> PauseAsync(CancellationToken cancellationToken = default) =>
        new(playback.PauseAsync(Volatile.Read(ref outbound), PlaybackPauseOwners.Application, cancellationToken));

    /// <summary>
    /// Ends the pause <see cref="PauseAsync"/> made: each paused playback sends the audio it kept, then goes on
    /// reading its source, paced as at its start (its first 100 ms at once). Does nothing when not paused.
    /// </summary>
    /// <remarks>
    /// It is synchronous because there is nothing to wait for: the paused playbacks do the sending on their own schedule,
    /// and any failure surfaces from their <see cref="PlayAsync(IAudioSource, CancellationToken)"/>. Called while the pause
    /// is still clearing, the playbacks resume as soon as it has. While the call kind holds its own pause (a held SIP call)
    /// they wait for that too.
    /// </remarks>
    /// <returns>True when a pause by <see cref="PauseAsync"/> was in effect and has ended.</returns>
    public bool Resume() => playback.Resume(PlaybackPauseOwners.Application);

    internal bool IsForwarding => Volatile.Read(ref outbound) is { IsForwarding: true };

    /// <summary>
    /// Gets a value indicating whether a playback sends on this audio now: it runs and is not paused. A bridge drops what it
    /// would send meanwhile (design V-S8 section 4.5).
    /// </summary>
    internal bool IsPlaybackSending => playback.IsSending;

    internal AudioFormat? EndpointFormat => endpointsCreated ? endpointFormat : null;

    internal IAudioFrameViewSink? InboundFrameSink => Volatile.Read(ref inboundSink);

    internal ValueTask<AudioPlaybackPause> PauseForCallKindAsync(CancellationToken cancellationToken) =>
        new(playback.PauseAsync(Volatile.Read(ref outbound), PlaybackPauseOwners.CallKind, cancellationToken));

    internal bool ResumeForCallKind() => playback.Resume(PlaybackPauseOwners.CallKind);

    internal CallAudioRoute Support()
    {
        lock (endpointGate)
        {
            if (supported || ended || call.CurrentState != CallState.New)
            {
                throw new InvalidOperationException("Audio is supported once, before the call starts connecting.");
            }

            supported = true;
            states.Open();
        }

        return new CallAudioRoute(this);
    }

    internal void SetInboundOptions(IAudioFrameViewSink? sink, int frameCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCapacity);
        lock (endpointGate)
        {
            if (endpointsCreated)
            {
                throw new InvalidOperationException("The call's audio endpoints already exist.");
            }

            directSink = sink;
            inboundFrameCapacity = frameCapacity;
        }
    }

    internal void SetStatisticsSource(Func<AudioStatistics>? read) => Volatile.Write(ref statisticsSource, read);

    // Ends this audio alone; the call's own end runs CompleteAsync for every audio.
    internal async ValueTask EndAsync()
    {
        lock (endpointGate)
        {
            if (ended)
            {
                return;
            }

            ended = true;
            canReceive = false;
            canSend = false;
        }

        // In this order: a running playback sees the end rather than a clear, and the marks resolve as ended.
        await endedSource.CancelAsync().ConfigureAwait(false);
        playback.OnCallEnded();
        outbound?.SetSending(false);
        if (endpointsCreated)
        {
            states.Set(new CallAudioState());
        }

        await CompleteAsync().ConfigureAwait(false);
    }

    internal void CreateEndpoints(AudioFormat pcm, bool canReceive, bool canSend)
    {
        lock (endpointGate)
        {
            if (ended)
            {
                throw new InvalidOperationException("This audio has ended.");
            }

            if (endpointsCreated)
            {
                throw new InvalidOperationException("The call's audio endpoints already exist; they are created once per call.");
            }

            endpointFormat = pcm;
            this.canReceive = canReceive;
            this.canSend = canSend;
            if (directSink is { } direct)
            {
                Volatile.Write(ref inboundSink, new ReceivingSink(this, direct));
                Volatile.Write(ref inboundSource, new CompletedAudioSource(pcm));
            }
            else
            {
                inboundPipe = new BoundedAudioFramePipe(pcm, inboundFrameCapacity);
                Volatile.Write(ref inboundSink, new ReceivingSink(this, new CopyingSink(inboundPipe)));
                Volatile.Write(ref inboundSource, inboundPipe);
            }

            Volatile.Write(ref outbound, new OutboundProxy(this, pcm, canSend));
            endpointsCreated = true;
            states.Set(new CallAudioState { CanReceive = canReceive, CanSend = canSend });
        }
    }

    internal void SetDirections(bool receive, bool send)
    {
        lock (endpointGate)
        {
            if (!endpointsCreated)
            {
                throw new InvalidOperationException("The call's audio endpoints do not exist yet.");
            }

            if (ended)
            {
                return;
            }

            if (receive != canReceive)
            {
                canReceive = receive;
                if (!receive)
                {
                    discontinuity = true;

                    // What waited is from before the peer stopped; a waiting reader goes on waiting.
                    while (inboundPipe?.TryRead(out _) == true)
                    {
                    }
                }
            }

            if (send != canSend)
            {
                canSend = send;
                if (!send)
                {
                    Interlocked.Increment(ref sendStops);
                }

                outbound!.SetSending(send);
            }

            states.Set(new CallAudioState { CanReceive = receive, CanSend = send });
        }
    }

    internal void AttachOutbound(IAudioSink? sink, IAudioPlaybackTracker? tracker) =>
        outbound?.Attach(sink, tracker ?? sink as IAudioPlaybackTracker);

    internal void OpenOutbound() => outbound?.Open();

    // Runs when the call closes: lets a reader take what already arrived and then see the end, and completes the outbound
    // sink. The call does not wait for the inbound reader, which may never come back for the rest.
    internal async ValueTask CompleteAsync()
    {
        if (inboundPipe is not null)
        {
            _ = inboundPipe.CompleteAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        if (outbound is not null)
        {
            await outbound.CompleteAsync().ConfigureAwait(false);
        }

        states.Complete();
    }

    private static InvalidOperationException NoEndpoints() =>
        new("The call kind has not created its audio endpoints; a call kind creates them before the call is admitted.");

    /// <summary>Passes decoded views on while the call receives, marking the first after a time off.</summary>
    private sealed class ReceivingSink(CallAudio owner, IAudioFrameViewSink inner) : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame)
        {
            // Under the gate, so that no frame follows the drain of a direction that went off.
            lock (owner.endpointGate)
            {
                if (!owner.canReceive)
                {
                    return false;
                }

                if (!owner.discontinuity)
                {
                    return inner.TryWrite(frame);
                }

                bool taken = inner.TryWrite(new AudioFrameView(
                    frame.Data, frame.Format, frame.SamplesPerChannel, frame.SequenceNumber, frame.CaptureTime, frame.ObservedAt,
                    frame.RecoveryKind, frame.Flags | AudioFrameFlags.Discontinuity));
                if (taken)
                {
                    owner.discontinuity = false;
                }

                return taken;
            }
        }
    }

    /// <summary>Copies decoded views into the call's inbound pipe.</summary>
    private sealed class CopyingSink(BoundedAudioFramePipe pipe) : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => pipe.TryWrite(new AudioFrame
        {
            Data = frame.Data.ToArray(),
            Format = frame.Format,
            SamplesPerChannel = frame.SamplesPerChannel,
            RecoveryKind = frame.RecoveryKind,
            Flags = frame.Flags,
            CaptureTime = frame.CaptureTime,
            ObservedAt = DateTimeOffset.UtcNow
        });
    }

    /// <summary>The duration of each frame <see cref="PlayAsync(IAudioSource, CancellationToken)"/> writes.</summary>
    internal static readonly TimeSpan PlayFrameDuration = TimeSpan.FromMilliseconds(20);

    /// <summary>The most audio <see cref="PlayAsync(IAudioSource, CancellationToken)"/> leaves queued in the outbound path.</summary>
    private static readonly TimeSpan MaxPlayQueue = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How far ahead of real time <see cref="PlayAsync(IAudioSource, CancellationToken)"/> keeps its audio: 100 ms, five
    /// 20 ms frames. A carrier buffers what it receives and an RTP queue sends on its own pacer, so audio written strictly in
    /// real time leaves them a single frame of margin, and any jitter in the carrier's network or in thread scheduling
    /// becomes a gap the listener hears. The first frames are written at once, so the first audio is not delayed; the
    /// lead stays within the 200 ms queue bound (<see cref="MaxPlayQueue"/>), and a clear discards it with the rest of
    /// the queue, so barge-in still takes effect at once.
    /// </summary>
    private static readonly TimeSpan PlayLead = TimeSpan.FromMilliseconds(100);

    /// <summary>How many frames <see cref="PlayLead"/> holds.</summary>
    private static readonly int LeadFrames = (int)(PlayLead.Ticks / PlayFrameDuration.Ticks);

    /// <summary>How many frames playback writes at once to catch up after a late tick; beyond that it restarts its schedule.</summary>
    private const int MaxCatchUpFrames = 10;

    /// <summary>
    /// Reads the peer's audio (<see cref="Inbound"/>) until the call ends; while the call does not receive
    /// (<see cref="State"/>) it waits. Each frame is valid until the next
    /// <see cref="IAsyncEnumerator{T}.MoveNextAsync"/>. One reader at a time.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops reading. When it fires because the call ended (the host cancels a handler's token then), the enumeration ends
    /// without an exception; otherwise it throws <see cref="OperationCanceledException"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// <see cref="CallAudioOptions.InboundAudioSink"/> is set, so the sink receives the frames and there is nothing to read;
    /// or the call kind has not created its audio endpoints.
    /// </exception>
    public IAsyncEnumerable<AudioFrame> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (directSink is not null)
        {
            throw new InvalidOperationException(
                "This call delivers its inbound frames to CallOptions.Audio.InboundAudioSink, so ReadAsync has nothing to read; read them in the sink.");
        }

        return ReadCoreAsync(Inbound, cancellationToken);
    }

    // Ends the enumeration, rather than throwing, when the token fires because the call ended: the host cancels a
    // handler's token when its call ends, and code after the read loop should still run.
    private async IAsyncEnumerable<AudioFrame> ReadCoreAsync(IAudioSource source, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            AudioReadResult result;
            try
            {
                result = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && call.End is not null)
            {
                yield break;
            }

            if (!result.HasFrame)
            {
                yield break;
            }

            yield return result.Frame;
        }
    }

    /// <summary>
    /// Plays <paramref name="source"/> to the peer in real time and returns how far it got: the audio is converted to
    /// the call's format (<see cref="IAudioSink.PreferredFormat"/> of <see cref="Outbound"/>), resampled and mixed to
    /// its channel count, and written as 20 ms frames on the call's clock, 100 ms ahead of real time, with at most 200 ms
    /// queued in the outbound path so that <see cref="ClearAsync"/> (barge-in) takes effect at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The source's frames must be PCM16 at 8, 16, 24, 32, 44.1, or 48 kHz; other rates throw
    /// <see cref="NotSupportedException"/> naming the rate. Mono and stereo convert to the call's channel count; audio with
    /// more channels is averaged into mono first. Each frame is converted before the next is read. The caller keeps
    /// ownership of the source: playing neither completes nor disposes it. Audio written before the call kind opens its
    /// outbound path (on connect, or for early media) is dropped, as any outbound audio is. One playback at a time.
    /// </para>
    /// <para>
    /// The first five frames (100 ms) are written at once and then one frame per 20 ms, so the outbound path always holds
    /// about 100 ms ahead of what is playing: a margin against jitter in the carrier's network and in thread scheduling,
    /// without delaying the first audio. A clear drops that lead with the rest of the queue; a playback started after the
    /// clear writes its own lead at once again.
    /// </para>
    /// <para>
    /// <see cref="PauseAsync"/> stops the playback without ending it: the audio it queued and had not played
    /// is taken back, and on <see cref="Resume"/> it is written again first, with the lead, and the playback
    /// goes on. A playback started while paused waits for the pause to end. The source is not read while paused.
    /// </para>
    /// <para>
    /// The result says how the playback ended and how much of its audio played, on the call's
    /// <see cref="AudioPlayback.Accuracy"/>: <see cref="AudioPlaybackOutcome.Completed"/> once all of it played,
    /// <see cref="AudioPlaybackOutcome.Cleared"/> when a clear cut it off (up to the cut),
    /// <see cref="AudioPlaybackOutcome.CallEnded"/> when the call ended meanwhile, and
    /// <see cref="AudioPlaybackOutcome.Canceled"/> when <paramref name="cancellationToken"/> stopped it (what had played
    /// by then; what was queued still plays unless cleared).
    /// </para>
    /// <para>
    /// When the call stops sending while it plays, the playback goes on in real time, unheard. <see cref="AudioPlayback.Played"/>
    /// counts only what was sent, so it stands still, and the result reports the same.
    /// </para>
    /// <para>
    /// Playback rents its buffers and allocates nothing per frame once it runs. It writes each frame from one reused
    /// buffer, so it relies on the outbound path copying a frame before <see cref="IAudioSink.WriteAsync"/> returns, as
    /// every call kind's outbound path does.
    /// </para>
    /// </remarks>
    /// <param name="source">The audio to play.</param>
    /// <param name="cancellationToken">Stops playing, with <see cref="AudioPlaybackOutcome.Canceled"/>; what is already queued still goes out unless cleared.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="NotSupportedException">The source's format cannot be converted to the call's.</exception>
    /// <exception cref="CallException">
    /// The call ended before the playback started, or the call does not send audio (<see cref="State"/>); the
    /// reason is <see cref="CallFailure.InvalidState"/>.
    /// </exception>
    public Task<AudioPlaybackResult> PlayAsync(IAudioSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        IAudioSink sink = PreparePlayback();
        return PlayCoreAsync(sink, source, default, default, null, cancellationToken);
    }

    // Call.PlayAsync and Call.PlayScreenAsync: the same run, with a picture that follows it.
    internal Task<AudioPlaybackResult> PlayWithVideoAsync(IAudioSource audio, IVideoSource video, CallVideo target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(video);
        IAudioSink sink = PreparePlayback(target);
        return PlayWithPictureAsync(sink, audio, PicturePlayback.Open(call, this, target, video), cancellationToken);
    }

    private async Task<AudioPlaybackResult> PlayWithPictureAsync(IAudioSink sink, IAudioSource audio, PicturePlayback picture, CancellationToken cancellationToken)
    {
        AudioPlaybackResult result;
        try
        {
            result = await PlayCoreAsync(sink, audio, default, default, picture, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await picture.FinishAsync(completed: false).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The audio's failure is the one to report.
            }

            throw;
        }

        // A failure of the video source surfaces here, once the voice has played.
        await picture.FinishAsync(result.Outcome == AudioPlaybackOutcome.Completed).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Plays interleaved PCM16 samples to the peer in real time and returns how far they got, as
    /// <see cref="PlayAsync(IAudioSource, CancellationToken)"/> plays a source.
    /// </summary>
    /// <param name="samples">The samples, interleaved by channel; the caller must not change them while they play.</param>
    /// <param name="format">Their format: PCM16 at 8, 16, 24, 32, 44.1, or 48 kHz, with any channel count (more than two are averaged into mono).</param>
    /// <param name="cancellationToken">Stops playing, with <see cref="AudioPlaybackOutcome.Canceled"/>; what is already queued still goes out unless cleared.</param>
    /// <exception cref="ArgumentException"><paramref name="samples"/> does not hold whole sample frames of <paramref name="format"/>.</exception>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be converted to the call's.</exception>
    /// <exception cref="CallException">
    /// The call ended before the playback started, or the call does not send audio (<see cref="State"/>); the
    /// reason is <see cref="CallFailure.InvalidState"/>.
    /// </exception>
    public Task<AudioPlaybackResult> PlayAsync(ReadOnlyMemory<short> samples, AudioFormat format, CancellationToken cancellationToken = default)
    {
        if (format.ChannelCount > 0 && samples.Length % format.ChannelCount != 0)
        {
            throw new ArgumentException($"{samples.Length} samples are not whole frames of {format.ChannelCount} channels.", nameof(samples));
        }

        IAudioSink sink = PreparePlayback();
        PlaybackConverter.Validate(format, sink.PreferredFormat!.Value);
        return PlayCoreAsync(sink, null, samples, format, null, cancellationToken);
    }


    // With a picture to go with it, a playback runs as long as either of the two can be sent.
    private IAudioSink PreparePlayback(CallVideo? picture = null)
    {
        IAudioSink sink = Outbound;
        if (IsEnded)
        {
            throw new CallException(CallFailure.InvalidState, ended && !call.IsEnding
                ? "This audio has ended; there is nobody to play to."
                : "The call has ended; there is nobody to play to.");
        }

        // The published state, so that a caller that reads State after a refusal sees why, or that the direction is back.
        bool picturing = picture?.State.CanSend == true;
        if (!State.CanSend && !picturing)
        {
            throw new CallException(CallFailure.InvalidState, picture is not null
                ? "The call sends neither this audio nor its picture (their State.CanSend is false)."
                : supported
                    ? "The call does not send audio (State.CanSend is false)."
                    : "The call does not carry this audio (IsSupported is false).");
        }

        // A route without this audio still shows the picture: the audio is read in step and dropped.
        return supported ? sink : Unsupported.Discard;
    }

    private bool IsEnded => ended || call.IsEnding || call.State is CallState.Failed or CallState.Closed;

    private async Task<AudioPlaybackResult> PlayCoreAsync(IAudioSink sink, IAudioSource? source, ReadOnlyMemory<short> samples, AudioFormat samplesFormat, PicturePlayback? picture, CancellationToken cancellationToken)
    {
        AudioFormat output = sink.PreferredFormat!.Value;
        TimeProvider clock = call.Clock;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(call.EndedToken, endedSource.Token);
        AudioPlayback.PlaybackRun run = playback.BeginRun(cancellationToken, either.Token, clock);
        CancellationToken token = run.Token;
        TimeSpan start = playback.Written;
        run.StartTicks = start.Ticks;
        int stopsAtStart = Volatile.Read(ref sendStops);
        picture?.Start(run);
        try
        {
            using var converter = new PlaybackConverter(output);
            using var timer = new PeriodicTimer(PlayFrameDuration, clock);
            int inputChunk = source is null ? Math.Max(samplesFormat.SampleRate / 50, 1) * samplesFormat.ChannelCount : 0;
            int offset = 0;
            bool sourceDone = false;

            // The scheduling schedule: frames written since it started, and real time since then (less any restart).
            long scheduled = 0;
            long pausesSeen = 0;
            TimeSpan scheduleOffset = TimeSpan.Zero;
            long started = clock.GetTimestamp();
            while (true)
            {
                // One frame of converted audio, or the padded rest once the source ends.
                while (!converter.HasFrame && !sourceDone)
                {
                    if (source is not null)
                    {
                        AudioReadResult result = await source.ReadAsync(token).ConfigureAwait(false);
                        if (result.HasFrame)
                        {
                            converter.Append(result.Frame.Data.Span, result.Frame.Format);
                        }
                        else
                        {
                            sourceDone = true;
                        }
                    }
                    else if (offset < samples.Length)
                    {
                        int count = Math.Min(inputChunk, samples.Length - offset);
                        converter.Append(MemoryMarshal.AsBytes(samples.Span.Slice(offset, count)), samplesFormat);
                        offset += count;
                    }
                    else
                    {
                        sourceDone = true;
                    }

                    if (sourceDone)
                    {
                        converter.Finish();
                    }
                }

                // Each pause, even one already over, is waited out and its held audio put back first.
                if (run.Pauses != pausesSeen)
                {
                    pausesSeen = run.Pauses;
                    await WaitOutPauseAsync(run, converter, sourceDone).ConfigureAwait(false);
                    scheduled = 0;
                    scheduleOffset = TimeSpan.Zero;
                    started = clock.GetTimestamp();
                    continue;
                }

                if (!converter.HasFrame)
                {
                    // Returns once what was written has gone out. A clear meanwhile ends the wait early; a pause
                    // interrupts it, and the audio the pause took back is sent again before the wait resumes.
                    try
                    {
                        await sink.FlushAsync(run.WakeToken).ConfigureAwait(false);
                        if (picture is not null)
                        {
                            await picture.DrainAsync(run.WakeToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (run.Pauses != pausesSeen)
                    {
                        // Paused during the drain: what the pause held is sent again before the drain is waited for.
                        continue;
                    }

                    break;
                }

                // Write when the frame is due on the schedule and the outbound path has room.
                bool due = false;
                while (!due)
                {
                    // Frame n is due once real time reaches its start less the lead: the first LeadFrames at once.
                    TimeSpan elapsed = clock.GetElapsedTime(started) - scheduleOffset;
                    long dueFrames = (elapsed.Ticks / PlayFrameDuration.Ticks) + LeadFrames;
                    if (dueFrames - scheduled > MaxCatchUpFrames + LeadFrames - 1)
                    {
                        // Far behind (a stalled source or outbound path): start the schedule again from now, lead and all.
                        scheduleOffset += elapsed - TimeSpan.FromTicks(scheduled * PlayFrameDuration.Ticks);
                        dueFrames = scheduled + LeadFrames;
                    }

                    if (scheduled < dueFrames && QueuedDuration(sink) < MaxPlayQueue)
                    {
                        due = true;
                        break;
                    }

                    try
                    {
                        await timer.WaitForNextTickAsync(run.WakeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // The wake token fired: a pause.
                        break;
                    }
                }

                // A pause between the schedule and the write, even one already resumed: nothing is written, and the frame stays
                // behind the audio that pause held, which the next pass puts back first.
                if (!due || !run.BeginWrite(pausesSeen))
                {
                    continue;
                }

                try
                {
                    // Counted before the write ends, so a pause waiting for it holds this frame too.
                    await sink.WriteAsync(converter.TakeFrame(), token).ConfigureAwait(false);
                    run.AddWritten(PlayFrameDuration);
                    picture?.Written(run.WrittenTicks);
                }
                finally
                {
                    run.EndWrite();
                }

                scheduled++;
                if (run.Cleared)
                {
                    return await ClearedAsync(run, start).ConfigureAwait(false);
                }
            }

            if (run.Cleared)
            {
                return await ClearedAsync(run, start).ConfigureAwait(false);
            }

            // All of it played, unless the call stopped sending meanwhile: then only what was sent.
            bool allSent = canSend && stopsAtStart == Volatile.Read(ref sendStops);
            return new AudioPlaybackResult(allSent ? TimeSpan.FromTicks(run.WrittenTicks) : PlayedSince(start, run), AudioPlaybackOutcome.Completed);
        }
        catch (OperationCanceledException) when (run.Cleared)
        {
            return await ClearedAsync(run, start).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsEnded)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.CallEnded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.Canceled);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or AudioStreamException &&
                                          exception is not CallException && IsEnded)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.CallEnded);
        }
        finally
        {
            playback.EndRun(run);
        }
    }

    // Waits for the pause to end, then puts the audio the pause took back from the outbound path ahead of the rest.
    private static async Task WaitOutPauseAsync(AudioPlayback.PlaybackRun run, PlaybackConverter converter, bool sourceDone)
    {
        await run.WaitResumedAsync().ConfigureAwait(false);
        long held = run.TakeHeld();
        if (held > 0)
        {
            converter.Requeue(TimeSpan.FromTicks(held), sourceDone);
        }
    }

    // How much of this playback's audio has played: the timeline past where it started, at most what it wrote.
    private TimeSpan PlayedSince(TimeSpan start, AudioPlayback.PlaybackRun run) => Clamp(playback.Played - start, run.WrittenTicks);

    private static async Task<AudioPlaybackResult> ClearedAsync(AudioPlayback.PlaybackRun run, TimeSpan start)
    {
        AudioPlaybackClear cut = await run.Cut.ConfigureAwait(false);
        return new AudioPlaybackResult(Clamp(cut.PlayedAt - start, run.WrittenTicks), AudioPlaybackOutcome.Cleared);
    }

    private static TimeSpan Clamp(TimeSpan played, long writtenTicks)
    {
        TimeSpan most = TimeSpan.FromTicks(Math.Max(0, writtenTicks));
        return played < TimeSpan.Zero ? TimeSpan.Zero : played > most ? most : played;
    }

    private static TimeSpan QueuedDuration(IAudioSink sink) =>
        sink is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

    /// <summary>
    /// Converts PCM16 input in any supported format to whole 20 ms frames in one output format: channels mixed on the side
    /// with fewer channels, rates resampled, the result gathered until a frame is whole. Buffers are rented and reused.
    /// </summary>
    private sealed class PlaybackConverter : IDisposable
    {
        private readonly AudioFormat output;
        private readonly int frameBytes;
        private byte[] pending;
        private byte[] frame;
        private byte[] mixed = [];
        private byte[] resampled = [];
        private byte[] surround = [];
        private byte[] history = [];
        private int historyEnd;
        private int historyBytes;
        private int pendingBytes;
        private AudioFormat? input;
        private AudioResampler? resampler;

        public PlaybackConverter(AudioFormat output)
        {
            this.output = output;
            frameBytes = output.SampleRate / 50 * output.ChannelCount * sizeof(short);
            pending = ArrayPool<byte>.Shared.Rent(frameBytes * 4);
            frame = ArrayPool<byte>.Shared.Rent(frameBytes);
        }

        public bool HasFrame => pendingBytes >= frameBytes;

        /// <summary>Checks that <paramref name="format"/> converts to <paramref name="target"/>, naming the format when it does not.</summary>
        public static void Validate(in AudioFormat format, in AudioFormat target)
        {
            if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.ChannelCount < 1)
            {
                throw new NotSupportedException(
                    $"Audio in {format.SampleFormat} with {format.ChannelCount} channel(s) cannot be played; play PCM16 audio.");
            }

            int channels = Math.Min(MixedChannels(format.ChannelCount), target.ChannelCount);
            if (!AudioChannelMixer.IsSupported(MixedChannels(format.ChannelCount), target.ChannelCount) ||
                !AudioResampler.IsSupported(format.SampleRate, target.SampleRate, channels))
            {
                throw new NotSupportedException(
                    $"Audio at {format.SampleRate} Hz cannot be played on a call at {target.SampleRate} Hz with {target.ChannelCount} channel(s); " +
                    "play audio at 8000, 16000, 24000, 32000, 44100, or 48000 Hz.");
            }
        }

        public void Append(ReadOnlySpan<byte> data, AudioFormat format)
        {
            if (input is not { } current || !SameFormat(current, format))
            {
                Validate(format, output);
                Finish();
                input = format;
                int channels = Math.Min(MixedChannels(format.ChannelCount), output.ChannelCount);
                resampler = format.SampleRate == output.SampleRate
                    ? null
                    : new AudioResampler(format.SampleRate, output.SampleRate, channels, AudioResamplerQuality.Standard);
            }

            int inChannels = format.ChannelCount;
            int outChannels = output.ChannelCount;
            int sampleFrameBytes = inChannels * sizeof(short);
            data = data[..(data.Length / sampleFrameBytes * sampleFrameBytes)];
            if (data.IsEmpty)
            {
                return;
            }

            if (inChannels > 2)
            {
                // Surround and other multichannel audio: every channel averaged into mono first.
                int frames = data.Length / sampleFrameBytes;
                Ensure(ref surround, frames * sizeof(short));
                ReadOnlySpan<short> from = MemoryMarshal.Cast<byte, short>(data);
                Span<short> to = MemoryMarshal.Cast<byte, short>(surround.AsSpan(0, frames * sizeof(short)));
                for (int i = 0; i < frames; i++)
                {
                    int sum = 0;
                    ReadOnlySpan<short> sampleFrame = from.Slice(i * inChannels, inChannels);
                    foreach (short sample in sampleFrame)
                    {
                        sum += sample;
                    }

                    to[i] = (short)(sum / inChannels);
                }

                data = surround.AsSpan(0, frames * sizeof(short));
                inChannels = 1;
                sampleFrameBytes = sizeof(short);
            }

            if (inChannels > outChannels)
            {
                // Down-mix first, so the resampler runs on fewer channels.
                int samplesPerChannel = data.Length / sampleFrameBytes;
                Ensure(ref mixed, samplesPerChannel * outChannels * sizeof(short));
                Span<byte> down = mixed.AsSpan(0, samplesPerChannel * outChannels * sizeof(short));
                AudioChannelMixer.Mix(data, inChannels, down, outChannels, samplesPerChannel);
                AppendResampled(down);
            }
            else if (inChannels < outChannels)
            {
                // Resample first, then up-mix.
                ReadOnlySpan<byte> rate = Resample(data);
                int samplesPerChannel = rate.Length / sampleFrameBytes;
                int bytes = samplesPerChannel * outChannels * sizeof(short);
                EnsurePending(bytes);
                AudioChannelMixer.Mix(rate, inChannels, pending.AsSpan(pendingBytes, bytes), outChannels, samplesPerChannel);
                pendingBytes += bytes;
            }
            else
            {
                AppendResampled(data);
            }
        }

        /// <summary>Writes the resampler's delayed tail and pads the last partial frame with silence.</summary>
        public void Finish()
        {
            if (resampler is { } active && input is { } format)
            {
                int channels = Math.Min(MixedChannels(format.ChannelCount), output.ChannelCount);
                int maxSamples = active.GetMaxOutputLength((active.InputSampleRate / 50) * channels);
                short[] tail = ArrayPool<short>.Shared.Rent(Math.Max(maxSamples, 1));
                try
                {
                    int samples = active.Flush(tail);
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(tail.AsSpan(0, samples));
                    if (channels < output.ChannelCount)
                    {
                        int samplesPerChannel = samples / channels;
                        int size = samplesPerChannel * output.ChannelCount * sizeof(short);
                        EnsurePending(size);
                        AudioChannelMixer.Mix(bytes, channels, pending.AsSpan(pendingBytes, size), output.ChannelCount, samplesPerChannel);
                        pendingBytes += size;
                    }
                    else
                    {
                        EnsurePending(bytes.Length);
                        bytes.CopyTo(pending.AsSpan(pendingBytes));
                        pendingBytes += bytes.Length;
                    }
                }
                finally
                {
                    ArrayPool<short>.Shared.Return(tail);
                }

                active.Reset();
            }

            input = null;
            resampler = null;
            int partial = pendingBytes % frameBytes;
            if (partial != 0)
            {
                int padding = frameBytes - partial;
                EnsurePending(padding);
                pending.AsSpan(pendingBytes, padding).Clear();
                pendingBytes += padding;
            }
        }

        /// <summary>Takes the next whole frame; it stays valid until the next call. The last second taken is kept for <see cref="Requeue"/>.</summary>
        public AudioFrame TakeFrame()
        {
            pending.AsSpan(0, frameBytes).CopyTo(frame);
            pending.AsSpan(frameBytes, pendingBytes - frameBytes).CopyTo(pending);
            pendingBytes -= frameBytes;
            Remember(frame.AsSpan(0, frameBytes));
            return new AudioFrame
            {
                Data = frame.AsMemory(0, frameBytes),
                Format = output,
                SamplesPerChannel = frameBytes / (output.ChannelCount * sizeof(short))
            };
        }

        /// <summary>
        /// Puts the last <paramref name="duration"/> of the frames taken back ahead of what is pending, to be taken again:
        /// the audio a pause took back from the outbound path. At most the last second is kept. Once the input has
        /// finished (<paramref name="finished"/>) the result is padded to whole frames again.
        /// </summary>
        /// <returns>How much audio was put back.</returns>
        public TimeSpan Requeue(TimeSpan duration, bool finished)
        {
            int sampleFrameBytes = output.ChannelCount * sizeof(short);
            long sampleFrames = (long)Math.Round(duration.Ticks * (double)output.SampleRate / TimeSpan.TicksPerSecond);
            int bytes = (int)Math.Min(sampleFrames * sampleFrameBytes, historyBytes);
            bytes -= bytes % sampleFrameBytes;
            if (bytes <= 0)
            {
                return TimeSpan.Zero;
            }

            EnsurePending(bytes);
            pending.AsSpan(0, pendingBytes).CopyTo(pending.AsSpan(bytes));

            // The newest bytes of the ring, oldest first.
            int begin = historyEnd - bytes;
            if (begin >= 0)
            {
                history.AsSpan(begin, bytes).CopyTo(pending);
            }
            else
            {
                int wrapped = -begin;
                history.AsSpan(history.Length - wrapped, wrapped).CopyTo(pending);
                history.AsSpan(0, historyEnd).CopyTo(pending.AsSpan(wrapped));
            }

            // Taken again, they are remembered again.
            historyEnd = begin >= 0 ? begin : history.Length + begin;
            historyBytes -= bytes;
            pendingBytes += bytes;
            if (finished)
            {
                int partial = pendingBytes % frameBytes;
                if (partial != 0)
                {
                    int padding = frameBytes - partial;
                    EnsurePending(padding);
                    pending.AsSpan(pendingBytes, padding).Clear();
                    pendingBytes += padding;
                }
            }

            return TimeSpan.FromTicks(bytes / sampleFrameBytes * TimeSpan.TicksPerSecond / output.SampleRate);
        }

        // Keeps the last second of the frames taken, in a ring rented on first use.
        private void Remember(ReadOnlySpan<byte> taken)
        {
            if (history.Length == 0)
            {
                history = ArrayPool<byte>.Shared.Rent(frameBytes * 50);
            }

            int capacity = history.Length;
            int first = Math.Min(taken.Length, capacity - historyEnd);
            taken[..first].CopyTo(history.AsSpan(historyEnd));
            taken[first..].CopyTo(history);
            historyEnd = (historyEnd + taken.Length) % capacity;
            historyBytes = Math.Min(capacity, historyBytes + taken.Length);
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(pending);
            ArrayPool<byte>.Shared.Return(frame);
            if (history.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(history);
            }

            if (mixed.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(mixed);
            }

            if (resampled.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(resampled);
            }

            if (surround.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(surround);
            }

            pending = frame = mixed = resampled = surround = history = [];
        }

        private void AppendResampled(ReadOnlySpan<byte> data)
        {
            ReadOnlySpan<byte> rate = Resample(data);
            EnsurePending(rate.Length);
            rate.CopyTo(pending.AsSpan(pendingBytes));
            pendingBytes += rate.Length;
        }

        private ReadOnlySpan<byte> Resample(ReadOnlySpan<byte> data)
        {
            if (resampler is null)
            {
                return data;
            }

            Ensure(ref resampled, resampler.GetMaxOutputLength(data.Length / sizeof(short)) * sizeof(short));
            int bytes = resampler.Process(data, resampled);
            return resampled.AsSpan(0, bytes);
        }

        private void EnsurePending(int more)
        {
            if (pendingBytes + more <= pending.Length)
            {
                return;
            }

            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(pendingBytes + more, pending.Length * 2));
            pending.AsSpan(0, pendingBytes).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(pending);
            pending = larger;
        }

        private static void Ensure(ref byte[] buffer, int size)
        {
            if (buffer.Length >= size)
            {
                return;
            }

            if (buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            buffer = ArrayPool<byte>.Shared.Rent(size);
        }

        // More than two channels are averaged into mono before anything else.
        private static int MixedChannels(int channels) => channels > 2 ? 1 : channels;

        private static bool SameFormat(in AudioFormat left, in AudioFormat right) =>
            left.SampleFormat == right.SampleFormat && left.SampleRate == right.SampleRate && left.ChannelCount == right.ChannelCount;
    }

    /// <summary>
    /// The call's outbound sink: frames go to the attached sink once the path is open and are dropped before.
    /// Queue reporting, clearing, and backpressure come from the attached sink; the playback timeline comes from the
    /// sink's tracker, or from the frames handed to a sink that tracks none.
    /// </summary>
    private sealed class OutboundProxy(CallAudio owner, AudioFormat format, bool send) : IClearableAudioSink
    {
        private readonly object attachGate = new();
        private IAudioSink? routeSink;
        private IAudioPlaybackTracker? routeTracker;
        private bool sending = send;
        private IAudioSink? target;
        private ForwardedPlaybackTracker? forwarded;
        private volatile bool open;
        private volatile bool completed;
        private volatile bool disposed;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public TimeSpan QueuedDuration => Volatile.Read(ref target) is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

        /// <summary>Takes the call kind's sink, attached while the call sends.</summary>
        public void Attach(IAudioSink? sink, IAudioPlaybackTracker? tracker)
        {
            ForwardedPlaybackTracker? replaced;
            lock (attachGate)
            {
                routeSink = sink;
                routeTracker = tracker;
                replaced = ApplyLocked();
            }

            replaced?.Dispose();
        }

        /// <summary>
        /// Stops or restarts sending. Stopping detaches the sink and its playback timeline, and drops what it had queued:
        /// old sound is not worth keeping. Restarting attaches both again.
        /// </summary>
        public void SetSending(bool value)
        {
            ForwardedPlaybackTracker? replaced;
            IAudioSink? stopped = null;
            lock (attachGate)
            {
                sending = value;
                if (!value)
                {
                    stopped = Volatile.Read(ref target);
                }

                replaced = ApplyLocked();
            }

            replaced?.Dispose();
            if (stopped is IClearableAudioSink clearable)
            {
                _ = clearable.ClearAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }
        }

        // Called with the attach gate held; returns the timeline to dispose.
        private ForwardedPlaybackTracker? ApplyLocked()
        {
            IAudioSink? sink = sending ? routeSink : null;
            IAudioPlaybackTracker? tracker = sending ? routeTracker : null;

            // The same sink again keeps its timeline; a tracker given for it is checked by reference below.
            if (ReferenceEquals(Volatile.Read(ref target), sink) && (sink is null || (tracker is null && forwarded is not null)))
            {
                return null;
            }

            ForwardedPlaybackTracker? replaced = forwarded;
            forwarded = sink is not null && tracker is null ? new ForwardedPlaybackTracker(owner.call.Clock) : null;
            Volatile.Write(ref target, sink);
            owner.playback.Attach(tracker ?? forwarded);
            return replaced;
        }

        public void Open() => open = true;

        /// <summary>Gets a value indicating whether written frames go to a sink; false while they are dropped.</summary>
        public bool IsForwarding => Forward is not null;

        /// <summary>Gets the sink to forward to: the attached one once the path is open, else null.</summary>
        private IAudioSink? Forward => open ? Volatile.Read(ref target) : null;

        public bool TryWrite(in AudioFrame frame)
        {
            if (completed || disposed)
            {
                return false;
            }

            // Before the path opens, and while the call does not send, there is nowhere to send: real-time audio is dropped.
            if (Forward is not { } sink)
            {
                return true;
            }

            bool accepted = sink.TryWrite(frame);
            if (accepted)
            {
                Volatile.Read(ref forwarded)?.OnForwarded(frame.Duration);
            }

            return accepted;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed || disposed)
            {
                throw new InvalidOperationException("The outbound audio cannot be written because the call has ended.");
            }

            // Before the path opens, and while the call does not send, the frame is dropped; else the attached sink applies backpressure.
            if (Forward is not { } sink)
            {
                return ValueTask.CompletedTask;
            }

            ValueTask write = sink.WriteAsync(frame, cancellationToken);
            if (Volatile.Read(ref forwarded) is not { } counter)
            {
                return write;
            }

            if (write.IsCompletedSuccessfully)
            {
                counter.OnForwarded(frame.Duration);
                return ValueTask.CompletedTask;
            }

            return CountWhenWrittenAsync(write, counter, frame.Duration);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref target) is not IClearableAudioSink clearable)
            {
                return ValueTask.CompletedTask;
            }

            if (Volatile.Read(ref forwarded) is not { } counter)
            {
                return clearable.ClearAsync(cancellationToken);
            }

            return ClearForwardedAsync(clearable, counter, cancellationToken);
        }

        // Waits until the attached sink has sent what it queued; before the path opens nothing is queued.
        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            Forward is { } sink ? sink.FlushAsync(cancellationToken) : ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            completed = true;
            ReleaseForwarded();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            ReleaseForwarded();
            return ValueTask.CompletedTask;
        }

        // Nothing more is written once the call ends: the drain timer of a sink without a tracker goes.
        private void ReleaseForwarded()
        {
            ForwardedPlaybackTracker? replaced;
            lock (attachGate)
            {
                replaced = forwarded;
            }

            replaced?.Dispose();
        }

        private static async ValueTask CountWhenWrittenAsync(ValueTask write, ForwardedPlaybackTracker counter, TimeSpan duration)
        {
            await write.ConfigureAwait(false);
            counter.OnForwarded(duration);
        }

        private static async ValueTask ClearForwardedAsync(IClearableAudioSink clearable, ForwardedPlaybackTracker counter, CancellationToken cancellationToken)
        {
            TimeSpan queued = clearable.QueuedDuration;
            await clearable.ClearAsync(cancellationToken).ConfigureAwait(false);
            counter.OnCleared(queued);
        }
    }

    /// <summary>What an audio the route does not carry answers with.</summary>
    private static class Unsupported
    {
        private static readonly AudioFormat Format = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48_000, ChannelCount = 2 };

        public static readonly IAudioSource Source = new CompletedAudioSource(Format);

        public static readonly IAudioSink Sink = new UnsupportedSink(Format, refuses: true);

        // Where a playback with a picture writes: taken, and nothing of it sent.
        public static readonly IAudioSink Discard = new UnsupportedSink(Format, refuses: false);
    }

    private sealed class UnsupportedSink(AudioFormat format, bool refuses) : IAudioSink
    {
        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => refuses ? AudioSinkState.Completed : AudioSinkState.Open;

        public bool TryWrite(in AudioFrame frame) => !refuses;

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return refuses
                ? throw new InvalidOperationException("The route does not carry this audio (IsSupported is false).")
                : ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The inbound endpoint of a call whose frames go to a configured sink: already completed, so reads end at once.</summary>
    private sealed class CompletedAudioSource(AudioFormat format) : IAudioSource
    {
        public AudioFormat Format => format;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Completed;

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = false });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
