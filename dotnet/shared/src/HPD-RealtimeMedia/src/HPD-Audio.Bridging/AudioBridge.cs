#nullable enable

using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Audio.Bridging;

/// <summary>What an <see cref="AudioBridge"/> does with the DTMF digits one leg receives.</summary>
public enum AudioBridgeDtmf
{
    /// <summary>Never sends the digits to the other leg; <see cref="AudioBridgeOptions.DtmfReceived"/> still sees them.</summary>
    Drop,

    /// <summary>
    /// Sends each digit to the other leg with <see cref="CallDtmf.SendAsync"/> when that leg can
    /// send DTMF (<see cref="CallDtmf.CanSend"/>); otherwise <see cref="AudioBridgeOptions.DtmfReceived"/> sees it.
    /// </summary>
    ForwardWhenSupported
}

/// <summary>Configures an <see cref="AudioBridge"/>. A record, so defaults can be adjusted with <c>with { ... }</c>.</summary>
public sealed record AudioBridgeOptions
{
    /// <summary>Gets the resampling filter quality used when the legs run at different rates. <see cref="AudioResamplerQuality.LowLatency"/> by default.</summary>
    public AudioResamplerQuality Quality { get; init; } = AudioResamplerQuality.LowLatency;

    /// <summary>
    /// Gets how much audio a leg's outbound queue may hold before the bridge drops audio for it
    /// instead of queueing more. 200 ms by default; must be positive. Applies to legs whose
    /// outbound path reports its queue, such as paced RTP and carrier calls. A carrier leg's queue
    /// includes the audio it keeps buffered at the carrier on purpose (its playout lead, 100 ms by
    /// default), so keep this comfortably above that lead plus one frame.
    /// </summary>
    public TimeSpan MaxQueuedLatency { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets what the bridge does with received DTMF digits. <see cref="AudioBridgeDtmf.ForwardWhenSupported"/> by default.</summary>
    public AudioBridgeDtmf Dtmf { get; init; } = AudioBridgeDtmf.ForwardWhenSupported;

    /// <summary>
    /// Gets a callback that receives each DTMF digit the bridge does not send to the other leg, with
    /// the call that received it. It runs on the bridge's DTMF loop; an exception it throws stops
    /// the bridge and faults <see cref="AudioBridge.Completion"/>.
    /// </summary>
    public Action<Call, DtmfEvent>? DtmfReceived { get; init; }

    /// <summary>
    /// Gets a value indicating whether the bridge hangs up the other leg, with
    /// <see cref="CallEnd.HungUp"/>, when one leg ends. True by default.
    /// </summary>
    public bool HangUpTogether { get; init; } = true;
}

/// <summary>A snapshot of an <see cref="AudioBridge"/>'s counters.</summary>
/// <param name="FirstToSecondFrames">The audio frames read from the first leg and written to the second.</param>
/// <param name="SecondToFirstFrames">The audio frames read from the second leg and written to the first.</param>
/// <param name="DroppedForLatency">The frames dropped, in either direction, because the receiving leg's outbound queue held more than <see cref="AudioBridgeOptions.MaxQueuedLatency"/>.</param>
/// <param name="DtmfForwarded">The DTMF digits sent to the other leg.</param>
/// <param name="DtmfNotForwarded">The DTMF digits received but not sent to the other leg.</param>
public readonly record struct AudioBridgeStatistics(
    long FirstToSecondFrames,
    long SecondToFirstFrames,
    long DroppedForLatency,
    long DtmfForwarded,
    long DtmfNotForwarded);

/// <summary>
/// Connects two calls of any kind so each hears the other: audio read from one leg's
/// <see cref="CallAudio.Inbound"/> goes to the other leg's <see cref="CallAudio.Outbound"/>,
/// converted to that leg's sample rate and channel count, and DTMF follows
/// <see cref="AudioBridgeOptions.Dtmf"/>.
/// </summary>
/// <remarks>
/// <para>
/// The bridge waits for both legs to connect, clears both outbound queues, then forwards audio in
/// both directions. Stereo becomes mono by averaging the channels and mono becomes stereo by copying
/// the channel; rates change through a streaming resampler (<see cref="ResamplingAudioSink"/>) whose
/// output is regrouped into 20 ms frames.
/// </para>
/// <para>
/// When a leg's outbound path reports its queue (an <see cref="IClearableAudioSink"/>) and that
/// queue holds more than <see cref="AudioBridgeOptions.MaxQueuedLatency"/>, the bridge drops the
/// frame and counts it in <see cref="AudioBridgeStatistics.DroppedForLatency"/>, so clock drift
/// between the legs cannot grow the delay without bound.
/// </para>
/// <para>
/// A leg must carry audio both ways when the bridge starts. A leg that later stops sending or receiving does not end the
/// bridge: nothing is read from it, or what is written to it is dropped, until the direction returns.
/// </para>
/// <para>
/// When either leg ends, or fails to connect, the bridge stops both directions, sets
/// <see cref="EndedBy"/>, and with <see cref="AudioBridgeOptions.HangUpTogether"/> hangs up the
/// other leg. <see cref="StopAsync"/> detaches the bridge and leaves both legs running. The bridge
/// never completes or disposes a leg's audio endpoints, so the caller can keep using a leg it detached.
/// </para>
/// </remarks>
public sealed class AudioBridge : IAsyncDisposable
{
    private static readonly TimeSpan FrameDuration = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan MinDtmfTone = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan MaxDtmfTone = TimeSpan.FromSeconds(5);

    private readonly Call first;
    private readonly Call second;
    private readonly AudioBridgeOptions options;
    private readonly CancellationTokenSource stopping = new();
    private readonly Direction firstToSecond;
    private readonly Direction secondToFirst;
    private readonly Task completion;
    private Call? endedBy;
    private long droppedForLatency;
    private long dtmfForwarded;
    private long dtmfNotForwarded;

    private AudioBridge(Call first, Call second, AudioBridgeOptions options)
    {
        this.first = first;
        this.second = second;
        this.options = options;
        firstToSecond = new Direction(first, second, options.Quality);
        secondToFirst = new Direction(second, first, options.Quality);
        completion = RunCoreAsync();
    }

    /// <summary>Gets a task that completes when the bridge has stopped, after it hung up the other leg when it does; it faults when the bridge failed.</summary>
    public Task Completion => completion;

    /// <summary>Gets the leg whose end, or failure to connect, stopped the bridge; null while it runs and after <see cref="StopAsync"/> stopped it.</summary>
    public Call? EndedBy => Volatile.Read(ref endedBy);

    /// <summary>Gets the bridge's counters.</summary>
    public AudioBridgeStatistics Statistics => new(
        Interlocked.Read(ref firstToSecond.Frames),
        Interlocked.Read(ref secondToFirst.Frames),
        Interlocked.Read(ref droppedForLatency),
        Interlocked.Read(ref dtmfForwarded),
        Interlocked.Read(ref dtmfNotForwarded));

    /// <summary>Starts bridging two calls and returns the running bridge.</summary>
    /// <param name="first">One leg.</param>
    /// <param name="second">The other leg.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="first"/> or <paramref name="second"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The legs are the same call; a leg has no <see cref="CallAudio.Inbound"/> or no
    /// <see cref="CallAudio.Outbound"/>; or a leg's audio is not PCM16 mono or stereo at a rate the
    /// resampler supports (8, 16, 24, 32, 44.1, or 48 kHz).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AudioBridgeOptions.MaxQueuedLatency"/> is not positive.</exception>
    public static AudioBridge Start(Call first, Call second, AudioBridgeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        options ??= new AudioBridgeOptions();
        if (ReferenceEquals(first, second))
        {
            throw new ArgumentException("A call cannot be bridged to itself.", nameof(second));
        }

        if (options.MaxQueuedLatency <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxQueuedLatency, "MaxQueuedLatency must be positive.");
        }

        ValidateLeg(first, nameof(first));
        ValidateLeg(second, nameof(second));
        ValidateFormats(first.Audio.Inbound!.Format, second.Audio.Outbound!.PreferredFormat, nameof(first));
        ValidateFormats(second.Audio.Inbound!.Format, first.Audio.Outbound!.PreferredFormat, nameof(second));
        return new AudioBridge(first, second, options);
    }

    /// <summary>
    /// Waits for both calls to connect, bridges them, and returns when the bridge stops: when either
    /// leg ends, which with <see cref="AudioBridgeOptions.HangUpTogether"/> also hangs up the other.
    /// </summary>
    /// <param name="first">One leg.</param>
    /// <param name="second">The other leg.</param>
    /// <param name="options">The options, or null for the defaults.</param>
    /// <param name="cancellationToken">
    /// Stops the bridge as <see cref="StopAsync"/> does and throws <see cref="OperationCanceledException"/>,
    /// unless a leg had already ended, in which case the bridge ends as for that leg and returns.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="first"/> or <paramref name="second"/> is null.</exception>
    /// <exception cref="ArgumentException">The legs are the same call or cannot be bridged; see <see cref="Start"/>.</exception>
    public static async Task RunAsync(Call first, Call second, AudioBridgeOptions? options = null, CancellationToken cancellationToken = default)
    {
        AudioBridge bridge = Start(first, second, options);
        using (cancellationToken.Register(static state => ((AudioBridge)state!).RequestStop(), bridge))
        {
            await bridge.Completion.ConfigureAwait(false);
        }

        if (bridge.EndedBy is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Stops bridging and leaves both legs running: neither is hung up, and their audio endpoints stay
    /// open. Completes when the bridge has stopped; a failure stays on <see cref="Completion"/>. A leg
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

    private static void ValidateLeg(Call call, string paramName)
    {
        // A live call whose Audio.Inbound is already completed delivers its frames to an Audio.InboundAudioSink instead.
        CallAudioState state = call.Audio.State;
        if (!state.CanReceive ||
            (call.Audio.Inbound.State == AudioSourceState.Completed && call.State is not (CallState.Failed or CallState.Closed)))
        {
            throw new ArgumentException($"Call {call.Id} does not receive into Audio.Inbound; a bridged call must receive into Audio.Inbound (no Audio.InboundAudioSink).", paramName);
        }

        if (!state.CanSend)
        {
            throw new ArgumentException($"Call {call.Id} does not send audio; a bridged call must send.", paramName);
        }
    }

    private static void ValidateFormats(AudioFormat input, AudioFormat? output, string paramName)
    {
        if (output is not { } target || !Supports(input, target))
        {
            throw new ArgumentException(
                $"Audio from {Describe(input)} cannot be bridged to {(output is { } o ? Describe(o) : "a sink with no preferred format")}; both must be PCM16, mono or stereo, at 8, 16, 24, 32, 44.1, or 48 kHz.",
                paramName);
        }
    }

    private static bool Supports(in AudioFormat input, in AudioFormat output) =>
        input.SampleFormat == AudioSampleFormat.Pcm16 &&
        output.SampleFormat == AudioSampleFormat.Pcm16 &&
        AudioChannelMixer.IsSupported(input.ChannelCount, output.ChannelCount) &&
        AudioResampler.IsSupported(input.SampleRate, output.SampleRate, 1);

    private static string Describe(in AudioFormat format) =>
        $"{format.SampleFormat} {format.SampleRate} Hz {format.ChannelCount} ch";

    private void RequestStop() => stopping.Cancel();

    private async Task RunCoreAsync()
    {
        // Return the bridge to Start before any work runs.
        await Task.Yield();
        CancellationToken stop = stopping.Token;
        using var loops = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task<Call>[] running = [];
        Call? ender = null;
        Exception? failure = null;
        try
        {
            ender = await WaitForBothConnectedAsync(stop).ConfigureAwait(false);
            if (ender is null)
            {
                // DTMF readers subscribe before the queues are cleared, and audio starts after.
                CancellationToken token = loops.Token;
                running =
                [
                    PumpDtmfAsync(first, second, token),
                    PumpDtmfAsync(second, first, token),
                    WatchEndAsync(first, token),
                    WatchEndAsync(second, token)
                ];
                await first.Audio.ClearAsync(stop).ConfigureAwait(false);
                await second.Audio.ClearAsync(stop).ConfigureAwait(false);
                running = [.. running, PumpAudioAsync(firstToSecond, token), PumpAudioAsync(secondToFirst, token)];
                ender = await (await Task.WhenAny(running).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped: detach without hanging up, unless a leg has already ended.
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
        }

        if (failure is not null)
        {
            throw failure;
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

    /// <summary>Returns null when both legs connected, or the leg that failed or ended first.</summary>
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

    /// <summary>Gets whether a completed connect wait says the leg will not connect; throws when the bridge is stopping.</summary>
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

    private async Task<Call> PumpAudioAsync(Direction direction, CancellationToken cancellationToken)
    {
        Call from = direction.From;
        Call to = direction.To;
        IAudioSource source = from.Audio.Inbound!;
        IAudioSink outbound = to.Audio.Outbound!;
        long maxQueued = options.MaxQueuedLatency.Ticks;
        while (true)
        {
            AudioReadResult read = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!read.HasFrame)
            {
                return from;
            }

            if (outbound is IClearableAudioSink clearable && clearable.QueuedDuration.Ticks > maxQueued)
            {
                Interlocked.Increment(ref droppedForLatency);
                continue;
            }

            if (direction.GetSink(read.Frame.Format) is not { } sink)
            {
                continue; // A format the bridge cannot convert; Start validated the declared one.
            }

            try
            {
                await sink.WriteAsync(read.Frame, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && to.End is not null)
            {
                return to; // The receiving leg ended under the write.
            }

            Interlocked.Increment(ref direction.Frames);
        }
    }

    private async Task<Call> PumpDtmfAsync(Call from, Call to, CancellationToken cancellationToken)
    {
        await foreach (DtmfEvent dtmf in from.Dtmf.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (options.Dtmf == AudioBridgeDtmf.ForwardWhenSupported && to.Dtmf.CanSend)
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
                    // The other leg is not connected at the moment (for example reconnecting): not forwarded.
                }
            }

            Interlocked.Increment(ref dtmfNotForwarded);
            options.DtmfReceived?.Invoke(from, dtmf);
        }

        return from;
    }

    /// <summary>One direction's conversion chain and counter.</summary>
    private sealed class Direction(Call from, Call to, AudioResamplerQuality quality)
    {
        public long Frames;
        private IAudioSink? sink;
        private AudioFormat input;

        public Call From { get; } = from;

        public Call To { get; } = to;

        /// <summary>Gets the chain for frames in <paramref name="format"/>, building it on first use or when the format changes; null when it cannot be converted.</summary>
        public IAudioSink? GetSink(in AudioFormat format)
        {
            if (sink is not null &&
                input.SampleFormat == format.SampleFormat &&
                input.SampleRate == format.SampleRate &&
                input.ChannelCount == format.ChannelCount)
            {
                return sink;
            }

            AudioFormat output = To.Audio.Outbound!.PreferredFormat!.Value;
            if (!Supports(format, output))
            {
                return null;
            }

            input = format;
            sink = CreateChain(format, To.Audio.Outbound!, quality);
            return sink;
        }

        /// <summary>
        /// Mixes channels on the side with fewer of them, so the resampler always runs on the smaller
        /// channel count: stereo input is mixed to mono before resampling, mono input is resampled before
        /// it is copied to stereo.
        /// </summary>
        private static IAudioSink CreateChain(in AudioFormat input, IAudioSink target, AudioResamplerQuality quality)
        {
            AudioFormat output = target.PreferredFormat!.Value;
            if (input.ChannelCount > output.ChannelCount)
            {
                var resampling = new ResamplingAudioSink(target, input with { ChannelCount = output.ChannelCount }, quality, FrameDuration, reuseOutputBuffer: true);
                return new ChannelMixingAudioSink(resampling, input);
            }

            if (input.ChannelCount < output.ChannelCount)
            {
                var mixing = new ChannelMixingAudioSink(target, output with { ChannelCount = input.ChannelCount });
                return new ResamplingAudioSink(mixing, input, quality, FrameDuration, reuseOutputBuffer: true);
            }

            return new ResamplingAudioSink(target, input, quality, FrameDuration, reuseOutputBuffer: true);
        }
    }
}
