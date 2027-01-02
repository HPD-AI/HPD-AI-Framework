#nullable enable

using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Calls.Bridging;

/// <summary>
/// Joins two calls of any kind: the voice, the camera, the shared screen and its sound of each go to the other
/// (<see cref="CallBridgeOptions.Media"/>), and DTMF follows <see cref="CallBridgeOptions.Dtmf"/>.
/// </summary>
/// <remarks>
/// <para>
/// A medium passes when both calls carry it, at any time during the bridge: a camera turned on later passes from then on, and
/// none is needed to begin. Sound is converted to the receiving call's sample rate and channel count and regrouped into 20 ms
/// frames. A picture is handed over with its ownership, without a copy, and encoded again for the other side; it waits until
/// the sound of its moment has left, for half a second at most, and the sound never waits for a picture. A picture that ends
/// on one side ends on the other (<see cref="CallVideo.EndPicture"/>).
/// </para>
/// <para>
/// No more is asked of a picture than the other side watches: what the receiving call's peer asks for
/// (<see cref="CallVideoState.PeerRequest"/>) is asked of the sending side, and while the receiving side takes no picture
/// none is asked for or decoded. The application's own <see cref="CallVideo.ReceiveRequest"/> stays as it is, and the smaller
/// of the two counts. A camera is seen on the other side only if that page asked to receive video: a call cannot add a
/// section to an offer its peer made.
/// </para>
/// <para>
/// While a playback sends on a call (<see cref="Call.PlayAsync"/>, <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/>),
/// what the bridge would send to it in the same media is dropped, and goes on afterwards. A call is bridged by one bridge at
/// a time, and the bridge is the only reader of what it passes.
/// </para>
/// <para>
/// When a call's outbound path reports its queue (an <see cref="IClearableAudioSink"/>) and that queue holds more than
/// <see cref="CallBridgeOptions.MaxQueuedLatency"/>, the bridge drops the frame, so clock drift between the calls cannot grow
/// the delay without bound.
/// </para>
/// <para>
/// When either call ends, or fails to connect, the bridge stops, sets <see cref="EndedBy"/>, and with
/// <see cref="CallBridgeOptions.HangUpTogether"/> hangs up the other. <see cref="StopAsync"/> detaches the bridge and leaves
/// both running. The bridge never completes or disposes a call's endpoints, so the caller can keep using a call it detached.
/// </para>
/// </remarks>
public sealed class CallBridge : IAsyncDisposable
{
    private static readonly TimeSpan MinDtmfTone = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan MaxDtmfTone = TimeSpan.FromSeconds(5);

    private readonly Call first;
    private readonly Call second;
    private readonly CallBridgeLeg firstLeg;
    private readonly CallBridgeLeg secondLeg;
    private readonly CallBridgeOptions options;
    private readonly CancellationTokenSource stopping = new();

    // One for each direction and each pair of sound and picture.
    private readonly CallBridgeLane voiceForth;
    private readonly CallBridgeLane voiceBack;
    private readonly CallBridgeLane screenForth;
    private readonly CallBridgeLane screenBack;
    private readonly Task completion;
    private Call? endedBy;
    private long dtmfForwarded;
    private long dtmfNotForwarded;

    private CallBridge(CallBridgeLeg firstLeg, CallBridgeLeg secondLeg, CallBridgeOptions options)
    {
        this.firstLeg = firstLeg;
        this.secondLeg = secondLeg;
        first = firstLeg.Call;
        second = secondLeg.Call;
        this.options = options;
        voiceForth = CallBridgeLane.Voice(firstLeg, secondLeg, options);
        voiceBack = CallBridgeLane.Voice(secondLeg, firstLeg, options);
        screenForth = CallBridgeLane.Screen(firstLeg, secondLeg, options);
        screenBack = CallBridgeLane.Screen(secondLeg, firstLeg, options);
        completion = RunCoreAsync();
    }

    /// <summary>Gets a task that completes when the bridge has stopped, after it hung up the other call when it does; it faults when the bridge failed.</summary>
    public Task Completion => completion;

    /// <summary>Gets the call whose end, or failure to connect, stopped the bridge; null while it runs and after <see cref="StopAsync"/> stopped it.</summary>
    public Call? EndedBy => Volatile.Read(ref endedBy);

    /// <summary>Gets the bridge's counters.</summary>
    public CallBridgeStatistics Statistics => new()
    {
        FirstToSecond = Direction(voiceForth, screenForth),
        SecondToFirst = Direction(voiceBack, screenBack),
        DtmfForwarded = Interlocked.Read(ref dtmfForwarded),
        DtmfNotForwarded = Interlocked.Read(ref dtmfNotForwarded)
    };

    /// <summary>Starts bridging two calls and returns the running bridge.</summary>
    /// <param name="first">One call.</param>
    /// <param name="second">The other call.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="first"/> or <paramref name="second"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The two are the same call; a sound to be passed goes to an <c>InboundAudioSink</c> and so cannot be read; or it is not
    /// PCM16 mono or stereo at a rate the resampler supports (8, 16, 24, 32, 44.1, or 48 kHz).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="CallBridgeOptions.MaxQueuedLatency"/> is not positive, or <see cref="CallBridgeOptions.Media"/> names an unknown medium.
    /// </exception>
    /// <exception cref="InvalidOperationException">One of the calls is bridged already.</exception>
    public static CallBridge Start(Call first, Call second, CallBridgeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        options ??= new CallBridgeOptions();
        if (ReferenceEquals(first, second))
        {
            throw new ArgumentException("A call cannot be bridged to itself.", nameof(second));
        }

        if (options.MaxQueuedLatency <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxQueuedLatency, "MaxQueuedLatency must be positive.");
        }

        if ((options.Media & ~CallBridgeMedia.All) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Media, "Media names an unknown medium.");
        }

        ValidateSound(first, second, CallBridgeMedia.Voice, options.Media, nameof(first), nameof(second));
        ValidateSound(first, second, CallBridgeMedia.ScreenAudio, options.Media, nameof(first), nameof(second));

        CallBridgeLeg firstLeg = CallBridgeLeg.TryClaim(first) ?? throw Bridged(first);
        if (CallBridgeLeg.TryClaim(second) is not { } secondLeg)
        {
            firstLeg.Dispose();
            throw Bridged(second);
        }

        return new CallBridge(firstLeg, secondLeg, options);
    }

    /// <summary>
    /// Waits for both calls to connect, bridges them, and returns when the bridge stops: when either
    /// call ends, which with <see cref="CallBridgeOptions.HangUpTogether"/> also hangs up the other.
    /// </summary>
    /// <param name="first">One call.</param>
    /// <param name="second">The other call.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <param name="cancellationToken">
    /// Stops the bridge as <see cref="StopAsync"/> does and throws <see cref="OperationCanceledException"/>,
    /// unless a call had already ended, in which case the bridge ends as for that call and returns.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="first"/> or <paramref name="second"/> is null.</exception>
    /// <exception cref="ArgumentException">The calls cannot be bridged; see <see cref="Start"/>.</exception>
    /// <exception cref="InvalidOperationException">One of the calls is bridged already.</exception>
    public static async Task RunAsync(Call first, Call second, CallBridgeOptions? options = null, CancellationToken cancellationToken = default)
    {
        CallBridge bridge = Start(first, second, options);
        using (cancellationToken.Register(static state => ((CallBridge)state!).RequestStop(), bridge))
        {
            await bridge.Completion.ConfigureAwait(false);
        }

        if (bridge.EndedBy is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Stops bridging and leaves both calls running: neither is hung up, and their endpoints stay
    /// open. Completes when the bridge has stopped; a failure stays on <see cref="Completion"/>. A call
    /// that had already ended still ends the bridge as usual.
    /// </summary>
    public async ValueTask StopAsync()
    {
        RequestStop();
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The failure is observed through Completion.
        }
    }

    /// <summary>Stops the bridge as <see cref="StopAsync"/> does.</summary>
    public ValueTask DisposeAsync() => StopAsync();

    private static InvalidOperationException Bridged(Call call) => new($"Call {call.Id} is bridged already.");

    private static void ValidateSound(
        Call first, Call second, CallBridgeMedia medium, CallBridgeMedia media, string firstName, string secondName)
    {
        if ((media & medium) == 0)
        {
            return;
        }

        CallAudio one = medium == CallBridgeMedia.Voice ? first.Audio : first.ScreenAudio;
        CallAudio other = medium == CallBridgeMedia.Voice ? second.Audio : second.ScreenAudio;
        ValidateReadable(first, one, firstName);
        ValidateReadable(second, other, secondName);
        if (one.IsSupported && other.IsSupported)
        {
            ValidateFormats(one.Inbound.Format, other.Outbound.PreferredFormat, firstName);
            ValidateFormats(other.Inbound.Format, one.Outbound.PreferredFormat, secondName);
        }
    }

    private static void ValidateReadable(Call call, CallAudio audio, string paramName)
    {
        // A live call whose Inbound is already completed delivers its frames to an InboundAudioSink instead.
        if (audio.IsSupported && audio.Inbound.State == AudioSourceState.Completed && call.State is not (CallState.Failed or CallState.Closed))
        {
            throw new ArgumentException($"Call {call.Id} does not receive into Inbound; a bridged call must receive into it (no InboundAudioSink).", paramName);
        }
    }

    private static void ValidateFormats(AudioFormat input, AudioFormat? output, string paramName)
    {
        if (output is not { } target || !CallBridgeLane.Supports(input, target))
        {
            throw new ArgumentException(
                $"Audio from {Describe(input)} cannot be bridged to {(output is { } o ? Describe(o) : "a sink with no preferred format")}; both must be PCM16, mono or stereo, at 8, 16, 24, 32, 44.1, or 48 kHz.",
                paramName);
        }
    }

    private static string Describe(in AudioFormat format) =>
        $"{format.SampleFormat} {format.SampleRate} Hz {format.ChannelCount} ch";

    private static CallBridgeDirectionStatistics Direction(CallBridgeLane voice, CallBridgeLane screen) => new()
    {
        Voice = voice.SoundStatistics,
        Camera = voice.PictureStatistics,
        ScreenAudio = screen.SoundStatistics,
        Screen = screen.PictureStatistics
    };

    private void RequestStop() => stopping.Cancel();

    private async Task RunCoreAsync()
    {
        // Return the bridge to Start before any work runs.
        await Task.Yield();
        CancellationToken stop = stopping.Token;
        using var loops = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var running = new List<Task>();
        CallBridgeLane[] lanes = [voiceForth, voiceBack, screenForth, screenBack];
        Call? ender = null;
        Exception? failure = null;
        try
        {
            try
            {
                ender = await WaitForBothConnectedAsync(stop).ConfigureAwait(false);
                if (ender is null)
                {
                    // DTMF readers subscribe before the queues are cleared, and audio starts after.
                    CancellationToken token = loops.Token;
                    running.Add(PumpDtmfAsync(first, second, token));
                    running.Add(PumpDtmfAsync(second, first, token));
                    running.Add(WatchEndAsync(first, token));
                    running.Add(WatchEndAsync(second, token));
                    foreach (CallBridgeLane lane in lanes)
                    {
                        await lane.ClearAsync(stop).ConfigureAwait(false);
                    }

                    foreach (CallBridgeLane lane in lanes)
                    {
                        lane.Start(running, token);
                    }

                    // A loop that has no more to carry ends by itself; the bridge goes on until a call ends or a loop fails.
                    while (ender is null)
                    {
                        Task done = await Task.WhenAny(running).ConfigureAwait(false);
                        if (done is Task<Call> end)
                        {
                            ender = await end.ConfigureAwait(false);
                        }
                        else
                        {
                            await done.ConfigureAwait(false);
                            running.Remove(done);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Stopped: detach without hanging up, unless a call has already ended.
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                loops.Cancel();
                foreach (Task task in running)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Each loop stops by cancellation; the first result already decided the outcome.
                    }
                }

                foreach (CallBridgeLane lane in lanes)
                {
                    lane.EndPicture();
                }
            }
        }
        finally
        {
            // Gives both calls back, with the bridge's wishes taken off their pictures.
            firstLeg.Dispose();
            secondLeg.Dispose();
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        ender ??= first.End is not null ? first : second.End is not null ? second : null;
        if (ender is not null)
        {
            Volatile.Write(ref endedBy, ender);
            if (options.HangUpTogether)
            {
                Call other = ReferenceEquals(ender, first) ? second : first;
                await other.HangUpAsync(CallEnd.HungUp).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Returns null when both calls connected, or the one that failed or ended first.</summary>
    private async Task<Call?> WaitForBothConnectedAsync(CancellationToken cancellationToken)
    {
        Task firstConnected = first.WaitForConnectedAsync(cancellationToken);
        Task secondConnected = second.WaitForConnectedAsync(cancellationToken);
        Task pending = await Task.WhenAny(firstConnected, secondConnected).ConfigureAwait(false);
        if (Ended(pending, cancellationToken))
        {
            return ReferenceEquals(pending, firstConnected) ? first : second;
        }

        Task other = ReferenceEquals(pending, firstConnected) ? secondConnected : firstConnected;
        await Task.WhenAny(other).ConfigureAwait(false);
        if (Ended(other, cancellationToken))
        {
            return ReferenceEquals(other, firstConnected) ? first : second;
        }

        return null;
    }

    /// <summary>Gets whether a completed connect wait says the call will not connect; throws when the bridge is stopping.</summary>
    private static bool Ended(Task connect, CancellationToken cancellationToken)
    {
        if (connect.IsCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return connect.IsFaulted;
    }

    private static async Task<Call> WatchEndAsync(Call call, CancellationToken cancellationToken)
    {
        await call.WaitForEndAsync(cancellationToken).ConfigureAwait(false);
        return call;
    }

    private async Task PumpDtmfAsync(Call from, Call to, CancellationToken cancellationToken)
    {
        await foreach (DtmfEvent dtmf in from.Dtmf.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (options.Dtmf == CallBridgeDtmf.ForwardWhenSupported && to.Dtmf.CanSend)
            {
                try
                {
                    TimeSpan? tone = dtmf.Duration is { } duration
                        ? TimeSpan.FromTicks(Math.Clamp(duration.Ticks, MinDtmfTone.Ticks, MaxDtmfTone.Ticks))
                        : null;
                    await to.Dtmf.SendAsync(DtmfDigits.ToChar(dtmf.Digit).ToString(), tone, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref dtmfForwarded);
                    continue;
                }
                catch (CallException)
                {
                    // The other call is not connected at the moment (for example reconnecting): not forwarded.
                }
            }

            Interlocked.Increment(ref dtmfNotForwarded);
            options.DtmfReceived?.Invoke(from, dtmf);
        }
    }
}
