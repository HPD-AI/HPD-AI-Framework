#nullable enable

using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Audio.Carriers;

/// <summary>A snapshot of a carrier call's media counters.</summary>
/// <param name="MediaMessagesReceived">The media messages received and decoded.</param>
/// <param name="MediaMessagesSent">The media messages sent.</param>
/// <param name="DroppedMessages">The messages dropped: malformed, duplicate, or longer than <see cref="CarrierAudioCallOptions.MaxMessageBytes"/>.</param>
/// <param name="ConcealedAudio">The audio concealed, for timestamp gaps and paced-playout underruns.</param>
/// <param name="Underruns">The times paced playout ran dry.</param>
/// <param name="DroppedForLatency">The inbound frames paced playout dropped to cut its delay.</param>
/// <param name="MarksSent">The marks sent.</param>
/// <param name="MarksAcknowledged">The marks the carrier echoed.</param>
/// <param name="CarrierBuffered">The outbound audio estimated to be buffered at the carrier, or null before any was sent.</param>
public readonly record struct CarrierAudioCallStatistics(
    long MediaMessagesReceived,
    long MediaMessagesSent,
    long DroppedMessages,
    TimeSpan ConcealedAudio,
    long Underruns,
    long DroppedForLatency,
    long MarksSent,
    long MarksAcknowledged,
    TimeSpan? CarrierBuffered);

/// <summary>Ends a carrier call through the carrier's own API, such as a REST request.</summary>
public interface ICarrierCallControl
{
    /// <summary>Ends the call.</summary>
    /// <returns>True when the call ended or had already ended; false when the carrier could not be reached or refused.</returns>
    ValueTask<bool> HangUpAsync(CarrierCallInfo call, CancellationToken cancellationToken);
}

/// <summary>
/// A phone call carried over a carrier's media WebSocket, such as Twilio Media Streams: G.711 audio
/// both ways, DTMF both ways, and the carrier's marks and clear. The call is connected when
/// created: the carrier has already answered.
/// </summary>
/// <remarks>
/// <para>
/// Inbound media is decoded and, at another <see cref="CarrierAudioCallOptions.SampleRate"/>,
/// resampled. Gaps in the carrier's timestamps are concealed; duplicates are dropped. By default
/// each message is delivered as it arrives; <see cref="CarrierAudioCallOptions.InboundPlayout"/>
/// paces it instead. Outbound audio is regrouped into <see cref="CarrierAudioCallOptions.FrameDuration"/>
/// frames, encoded, and paced so the carrier buffers about <see cref="CarrierAudioCallOptions.PlayoutLead"/>;
/// <see cref="AudioCall.ClearOutboundAudioAsync"/> drops the local queue and the carrier's buffer,
/// which is how a voice agent stops speaking when interrupted.
/// </para>
/// <para>
/// DTMF from the caller arrives as the carrier's own events (<see cref="DtmfSource.Carrier"/>). With
/// <see cref="AudioCallOptions.DetectInBandDtmf"/>, a <see cref="DtmfToneDetector"/> also listens to the
/// decoded inbound audio and delivers tones it finds as <see cref="DtmfSource.InBand"/> digits, unless
/// the carrier reported the same digit within 200 ms (<see cref="DtmfDeduplicator"/>). Media streams
/// carry no outbound DTMF events, so <see cref="AudioCall.SendDtmfAsync"/> sends digits as dual tones
/// in the outbound audio (<see cref="CarrierAudioCallOptions.SendDtmfAsTones"/>), rendered at the
/// carrier's rate and queued whole behind the audio already written: audio written meanwhile goes
/// before or after a digit, never inside it. Audio written to
/// <see cref="AudioCall.OutboundAudio"/> at another <see cref="CarrierAudioCallOptions.SampleRate"/>
/// passes a resampler that can hold up to one frame; that remainder follows the digits.
/// </para>
/// <para>
/// The call owns the socket: one receive loop reads it and one sender writes it. Hanging up ends
/// the call through <see cref="ICarrierCallControl"/> when given (unless the carrier already said the
/// stream stopped), else with the protocol's in-band hang-up when it has one; then the socket closes
/// with a normal closure.
/// </para>
/// </remarks>
public sealed class CarrierAudioCall : AudioCall
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PlayoutTick = TimeSpan.FromMilliseconds(10);

    private readonly WebSocket socket;
    private readonly ICarrierProtocol protocol;
    private readonly CarrierAudioCallOptions options;
    private readonly ICarrierCallControl? control;
    private readonly TimeProvider time;
    private readonly AudioEncoding encoding;
    private readonly int carrierRate;
    private readonly int frameSamples;
    private readonly AudioFormat carrierFormat;
    private readonly CarrierOutboundSink outbound;
    private readonly PcmLossConcealer concealer;
    private readonly CarrierPlayoutBuffer? playout;
    private readonly object playoutGate = new();
    private readonly short[] pcm;
    private readonly short[] playoutFrame;
    private readonly DtmfToneGenerator? toneGenerator;
    private byte[] toneBuffer;
    private readonly int toneGapSamples;
    private readonly SemaphoreSlim dtmfSend = new(1, 1);
    private readonly DtmfToneDetector? toneDetector;
    private readonly DtmfDeduplicator? dtmfDeduplicator;
    private readonly Action<DtmfEvent> deliverDtmf;
    private readonly Action<DtmfEvent> inBandDetected;
    private readonly object releaseGate = new();
    private ITimer? releaseTimer;
    private ResamplingFrameViewSink? resampler;
    private Task receiveLoop = Task.CompletedTask;
    private Task playoutLoop = Task.CompletedTask;
    private PeriodicTimer? playoutTimer;

    private volatile bool stopReceived;
    private bool hasExpected;
    private double expectedTimestampMs;
    private long? lastChunk;
    private bool discontinuity;
    private long mediaMessagesReceived;
    private long droppedMessages;
    private long concealedSamples;

    private CarrierAudioCall(WebSocket socket, ICarrierProtocol protocol, CarrierCallInfo info, CarrierAudioCallOptions options, ICarrierCallControl? control)
        : base(info.CallId, info.Direction, options)
    {
        this.socket = socket;
        this.protocol = protocol;
        this.options = options;
        this.control = control;
        Info = info;
        time = options.TimeProvider;
        encoding = info.MediaFormat.Encoding;
        carrierRate = info.MediaFormat.SampleRate;
        frameSamples = (int)(options.FrameDuration.Ticks * carrierRate / TimeSpan.TicksPerSecond);
        carrierFormat = new AudioFormat { SampleRate = carrierRate, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
        concealer = new PcmLossConcealer(carrierRate, 1);
        pcm = new short[options.MaxMessageBytes];
        playoutFrame = new short[frameSamples];
        if (options.InboundPlayout is { } paced)
        {
            playout = new CarrierPlayoutBuffer(paced, carrierRate, frameSamples);
        }

        outbound = new CarrierOutboundSink(socket, protocol, encoding, carrierRate, options);
        deliverDtmf = DeliverDtmf;
        inBandDetected = OnInBandDetected;
        toneBuffer = [];
        if (options.SendDtmfAsTones)
        {
            toneGenerator = new DtmfToneGenerator(carrierRate);
            toneGapSamples = (int)Math.Round(toneGenerator.Options.Gap.TotalSeconds * carrierRate);

            // Sized for the default 100 ms tone and its gap; a longer tone grows it once.
            toneBuffer = new byte[(ToneSamples(TimeSpan.FromMilliseconds(100)) + toneGapSamples) * sizeof(short)];
        }

        if (options.DetectInBandDtmf)
        {
            // Every supported carrier rate is a multiple of 100 Hz, as the detector needs.
            toneDetector = new DtmfToneDetector(carrierRate);
            dtmfDeduplicator = new DtmfDeduplicator();
        }
    }

    /// <summary>Gets what the carrier said about the call when its stream started.</summary>
    public CarrierCallInfo Info { get; }

    /// <summary>Gets the media counters: media messages received, messages dropped, and no round-trip time.</summary>
    public override AudioCallStatistics Statistics =>
        new(Interlocked.Read(ref mediaMessagesReceived), Interlocked.Read(ref droppedMessages), null);

    /// <summary>Gets the carrier-specific media counters.</summary>
    public CarrierAudioCallStatistics CarrierStatistics
    {
        get
        {
            long underruns = 0;
            long droppedForLatency = 0;
            long concealed = Interlocked.Read(ref concealedSamples);
            if (playout is not null)
            {
                lock (playoutGate)
                {
                    underruns = playout.Underruns;
                    droppedForLatency = playout.DroppedForLatency;
                    concealed += playout.ConcealedSamples;
                }
            }

            return new CarrierAudioCallStatistics(
                Interlocked.Read(ref mediaMessagesReceived),
                outbound.MediaMessagesSent,
                Interlocked.Read(ref droppedMessages),
                TimeSpan.FromTicks(concealed * TimeSpan.TicksPerSecond / carrierRate),
                underruns,
                droppedForLatency,
                outbound.MarksSent,
                outbound.MarksAcknowledged,
                outbound.CarrierBuffered);
        }
    }

    /// <summary>
    /// Gets <see cref="CarrierAudioCallOptions.SendDtmfAsTones"/>: digits are sent as dual tones in the
    /// outbound audio. The value does not change during the call; a digit sent while the call ends
    /// fails with <see cref="AudioCallException"/>.
    /// </summary>
    public override bool CanSendDtmf => options.SendDtmfAsTones;

    /// <summary>
    /// Reads the socket until the carrier's start message and returns the call it describes;
    /// connected and unknown messages before it are skipped.
    /// </summary>
    /// <exception cref="TimeoutException">No start arrived within <paramref name="timeout"/>.</exception>
    /// <exception cref="CarrierProtocolException">The start was malformed, or the stream stopped or closed first.</exception>
    public static async ValueTask<CarrierCallInfo> ReadStartAsync(WebSocket socket, ICarrierProtocol protocol, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        byte[] buffer = new byte[16 * 1024];
        byte[] scratch = new byte[buffer.Length];
        try
        {
            while (true)
            {
                int length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (length == buffer.Length)
                    {
                        throw new CarrierProtocolException("A message before the start is longer than 16 KiB.");
                    }

                    result = await socket.ReceiveAsync(buffer.AsMemory(length), deadline.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new CarrierProtocolException("The carrier closed the stream before it started.");
                    }

                    length += result.Count;
                }
                while (!result.EndOfMessage);

                CarrierCallInfo? start = ReadStart(protocol, buffer.AsSpan(0, length), result.MessageType, scratch);
                if (start is not null)
                {
                    return start;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The carrier sent no start within {timeout.TotalSeconds:0.#} s.");
        }
    }

    /// <summary>
    /// Starts a connected call on a socket whose start message <see cref="ReadStartAsync"/> read.
    /// The call owns the socket from here on.
    /// </summary>
    /// <param name="socket">The carrier's media socket.</param>
    /// <param name="protocol">The protocol that read the start.</param>
    /// <param name="info">The call the start described; its media format must be G.711 (PCMU or PCMA), mono.</param>
    /// <param name="options">The call options.</param>
    /// <param name="control">Ends the call through the carrier's API on hang-up, or null.</param>
    /// <exception cref="ArgumentException">The media format is not mono G.711 at a supported rate.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public static CarrierAudioCall Start(
        WebSocket socket,
        ICarrierProtocol protocol,
        CarrierCallInfo info,
        CarrierAudioCallOptions options,
        ICarrierCallControl? control = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(options);
        EncodedAudioFormat media = info.MediaFormat;
        if (!G711Codec.IsSupportedEncoding(media.Encoding) || media.ChannelCount != 1 ||
            !AudioResampler.IsSupported(media.SampleRate, media.SampleRate, 1))
        {
            throw new ArgumentException("The carrier's media format must be mono PCMU or PCMA at 8000, 16000, 24000, 32000, 44100, or 48000 Hz.", nameof(info));
        }

        options.Validate(media.SampleRate);
        var call = new CarrierAudioCall(socket, protocol, info, options, control);
        call.Begin();
        return call;
    }

    /// <summary>Stops the sender (after an in-band hang-up), ends the call at the carrier, and closes the socket.</summary>
    protected override async ValueTask OnClosingAsync()
    {
        bool ended = stopReceived;
        bool inBand = !ended && control is null;
        bool senderStopped = await outbound.StopAsync(inBand, CloseTimeout).ConfigureAwait(false);
        if (!ended && control is not null)
        {
            using var timeout = new CancellationTokenSource(ControlTimeout, time);
            try
            {
                await control.HangUpAsync(Info, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"Ending carrier call '{Info.CallId}' through the carrier failed: {exception.Message}");
            }
        }

        if (senderStopped && socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(CloseTimeout, time);
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
                await receiveLoop.WaitAsync(CloseTimeout, time).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or TimeoutException or ObjectDisposedException or IOException)
            {
                // The carrier did not finish the close handshake in time; the abort below ends it.
            }
        }

        socket.Abort();
        await receiveLoop.ConfigureAwait(false);
        FinishInBandDtmf();
        await outbound.ReleaseAsync().ConfigureAwait(false);
        if (playoutTimer is not null)
        {
            playoutTimer.Dispose();
            await playoutLoop.ConfigureAwait(false);
        }

        await outbound.DisposeAsync().ConfigureAwait(false);
        socket.Dispose();
    }

    /// <summary>
    /// Renders each digit as a Q.23 tone for <paramref name="toneDuration"/> plus the generator's gap,
    /// at the carrier's rate, and queues it whole behind the outbound audio already written, so audio
    /// written meanwhile goes before or after a digit, never inside it. A digit waits while the queue
    /// lacks room for it. Cancellation stops before the next digit, never inside one, so no tone is
    /// cut short. Calls are serialized, so two senders' digits do not interleave.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before a digit started.</exception>
    /// <exception cref="AudioCallException">The call ended while the digits were being queued; the reason is <see cref="AudioCallFailure.InvalidState"/>.</exception>
    protected override async ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken)
    {
        DtmfToneGenerator generator = toneGenerator ?? throw new NotSupportedException("This call does not send DTMF tones.");
        await dtmfSend.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int samples = ToneSamples(toneDuration) + toneGapSamples;
            if (toneBuffer.Length < samples * sizeof(short))
            {
                toneBuffer = new byte[samples * sizeof(short)];
            }

            for (int i = 0; i < digits.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                generator.Enqueue(digits.Span[i], toneDuration);
                int rendered = generator.Render(MemoryMarshal.Cast<byte, short>(toneBuffer.AsSpan(0, samples * sizeof(short))));
                Debug.Assert(rendered == samples && !generator.IsActive, "The buffer holds the whole digit.");
                var unit = new AudioFrame
                {
                    Data = toneBuffer.AsMemory(0, rendered * sizeof(short)),
                    Format = carrierFormat,
                    SamplesPerChannel = rendered
                };

                // The sink encodes the unit before it returns, so the buffer is reused. No token: a
                // digit once started is queued whole; the call ending ends the wait. Senders are
                // serialized above, as the sink's reused wait requires. The gap ends the digit, so a
                // frame longer than the gap is padded rather than left waiting with the tone's tail.
                while (!outbound.TryWriteUnitOrWait(unit, toneGapSamples, out ValueTask room))
                {
                    await room.ConfigureAwait(false);
                }
            }
        }
        catch (InvalidOperationException)
        {
            generator.Clear();
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call ended while DTMF was being sent.");
        }
        finally
        {
            dtmfSend.Release();
        }
    }

    /// <summary>Gets the samples of a tone at the carrier's rate, as <see cref="DtmfToneGenerator.Enqueue"/> counts them.</summary>
    private int ToneSamples(TimeSpan duration) => Math.Max(1, (int)Math.Round(duration.TotalSeconds * carrierRate));

    private static CarrierCallInfo? ReadStart(ICarrierProtocol protocol, ReadOnlySpan<byte> message, WebSocketMessageType type, Span<byte> scratch)
    {
        CarrierEvent carrierEvent = protocol.Read(message, type, scratch);
        return carrierEvent.Kind switch
        {
            CarrierEventKind.Start => carrierEvent.Start ?? throw new CarrierProtocolException("The start message describes no call."),
            CarrierEventKind.Stop => throw new CarrierProtocolException("The carrier stopped the stream before it started."),
            _ => null
        };
    }

    private void Begin()
    {
        int appRate = options.SampleRate ?? carrierRate;
        CreateAudioEndpoints(carrierFormat with { SampleRate = appRate }, canReceive: true, canSend: true);
        if (appRate != carrierRate && InboundFrameSink is { } inbound)
        {
            resampler = new ResamplingFrameViewSink(inbound, appRate, options.ResamplerQuality);
        }

        AttachOutbound(appRate == carrierRate
            ? outbound
            : new ResamplingAudioSink(outbound, carrierFormat with { SampleRate = appRate }, options.ResamplerQuality, options.FrameDuration, reuseOutputBuffer: true));
        OpenOutbound();
        if (dtmfDeduplicator is not null)
        {
            releaseTimer = time.CreateTimer(static state => ((CarrierAudioCall)state!).OnReleaseDue(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        receiveLoop = Task.Run(ReceiveLoopAsync);
        if (playout is not null)
        {
            playoutTimer = new PeriodicTimer(PlayoutTick, time);
            playoutLoop = Task.Run(() => PlayoutLoopAsync(playoutTimer));
        }

        SetConnected();
    }

    private async Task ReceiveLoopAsync()
    {
        int max = options.MaxMessageBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(16 * 1024, max));
        byte[] scratch = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            int length = 0;
            bool oversized = false;
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length < max)
                    {
                        byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, max));
                        buffer.AsSpan(0, length).CopyTo(grown);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = grown;
                    }
                    else
                    {
                        // Too long: read on and discard the rest of the message.
                        oversized = true;
                        length = 0;
                    }
                }

                // No token: closing the call aborts the socket, which ends the receive.
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                length += result.Count;
                if (!result.EndOfMessage)
                {
                    continue;
                }

                if (oversized || length > max)
                {
                    Interlocked.Increment(ref droppedMessages);
                }
                else if (!Handle(buffer.AsSpan(0, length), result.MessageType, scratch))
                {
                    break;
                }

                oversized = false;
                length = 0;
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException or InvalidOperationException)
        {
            // The socket closed or was aborted.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(scratch);
        }

        // The carrier closed, stopped, or dropped the stream. Not awaited: closing waits for this loop.
        _ = HangUpAsync(AudioCallEnd.RemoteHungUp);
    }

    /// <summary>Handles one message; false when the stream stopped.</summary>
    private bool Handle(ReadOnlySpan<byte> message, WebSocketMessageType type, Span<byte> scratch)
    {
        CarrierEvent carrierEvent;
        try
        {
            carrierEvent = protocol.Read(message, type, scratch);
        }
        catch (CarrierProtocolException)
        {
            Interlocked.Increment(ref droppedMessages);
            return true;
        }

        switch (carrierEvent.Kind)
        {
            case CarrierEventKind.Media:
                HandleMedia(carrierEvent.Payload, carrierEvent.TimestampMs, carrierEvent.Chunk);
                break;
            case CarrierEventKind.Dtmf:
                var dtmf = new DtmfEvent(carrierEvent.Digit, DtmfSource.Carrier, time.GetUtcNow(), null);
                if (dtmfDeduplicator is null)
                {
                    PublishDtmf(dtmf);
                }
                else
                {
                    dtmfDeduplicator.Add(dtmf, dtmf.StartedAt, deliverDtmf);
                    ScheduleRelease();
                }

                break;
            case CarrierEventKind.Mark:
                outbound.Acknowledge(carrierEvent.MarkName);
                break;
            case CarrierEventKind.Stop:
                stopReceived = true;
                return false;
        }

        return true;
    }

    private void HandleMedia(ReadOnlySpan<byte> payload, long? timestampMs, long? chunk)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        // TCP neither loses nor reorders: a chunk that does not advance is a duplicate.
        if (chunk is { } sequence)
        {
            if (lastChunk is { } last && sequence <= last)
            {
                Interlocked.Increment(ref droppedMessages);
                return;
            }

            lastChunk = sequence;
        }

        double durationMs = payload.Length * 1000.0 / carrierRate;
        if (timestampMs is { } timestamp)
        {
            if (hasExpected && options.ConcealTimestampGaps)
            {
                double late = timestamp - expectedTimestampMs;
                if (late < -durationMs / 2)
                {
                    Interlocked.Increment(ref droppedMessages);
                    return;
                }

                if (late > durationMs / 2)
                {
                    ConcealGap(late);
                }
            }

            expectedTimestampMs = timestamp + durationMs;
            hasExpected = true;
        }

        Interlocked.Increment(ref mediaMessagesReceived);
        Span<short> samples = pcm.AsSpan(0, payload.Length);
        G711Codec.Decode(payload, encoding, MemoryMarshal.AsBytes(samples), out _);
        concealer.ApplyGood(samples);

        // Stamped with the arrival time, the clock the carrier's own digits are stamped with.
        toneDetector?.Process(samples, time.GetUtcNow(), inBandDetected);
        AudioFrameFlags flags = discontinuity ? AudioFrameFlags.Discontinuity : AudioFrameFlags.None;
        discontinuity = false;
        Deliver(samples, AudioRecoveryKind.None, flags);
    }

    private void ConcealGap(double gapMs)
    {
        double maxMs = options.MaxConcealedGap.TotalMilliseconds;
        if (gapMs > maxMs)
        {
            discontinuity = true;

            // The stream jumps: a tone in progress ended with it.
            if (toneDetector is not null)
            {
                toneDetector.Flush(inBandDetected);
                toneDetector.Reset();
            }
        }

        long remaining = (long)Math.Round(Math.Min(gapMs, maxMs) * carrierRate / 1000.0);
        Interlocked.Add(ref concealedSamples, remaining);
        while (remaining > 0)
        {
            int length = (int)Math.Min(remaining, frameSamples);
            Span<short> samples = pcm.AsSpan(0, length);
            concealer.Conceal(samples);
            Deliver(samples, AudioRecoveryKind.PacketLossConcealment, AudioFrameFlags.None);
            remaining -= length;
        }
    }

    private void Deliver(ReadOnlySpan<short> samples, AudioRecoveryKind recovery, AudioFrameFlags flags)
    {
        if (playout is not null)
        {
            lock (playoutGate)
            {
                playout.Write(samples);
            }

            return;
        }

        DeliverNow(samples, recovery, flags);
    }

    private void DeliverNow(ReadOnlySpan<short> samples, AudioRecoveryKind recovery, AudioFrameFlags flags)
    {
        var frame = new AudioFrameView(MemoryMarshal.AsBytes(samples), carrierFormat, samples.Length, recoveryKind: recovery, flags: flags);
        if (resampler is not null)
        {
            resampler.TryWrite(frame);
        }
        else
        {
            InboundFrameSink?.TryWrite(frame);
        }
    }

    private void DeliverDtmf(DtmfEvent dtmf) => PublishDtmf(dtmf);

    /// <summary>Takes a digit the detector found, on the receive loop (or the closing path after it).</summary>
    private void OnInBandDetected(DtmfEvent dtmf)
    {
        dtmfDeduplicator!.Add(dtmf, time.GetUtcNow(), deliverDtmf);
        ScheduleRelease();
    }

    private void OnReleaseDue()
    {
        dtmfDeduplicator!.Release(time.GetUtcNow(), deliverDtmf);
        ScheduleRelease();
    }

    /// <summary>Arms the release timer for the oldest held in-band digit; the lock keeps the latest schedule.</summary>
    private void ScheduleRelease()
    {
        lock (releaseGate)
        {
            if (releaseTimer is { } timer && dtmfDeduplicator!.TryGetNextRelease(out DateTimeOffset at))
            {
                TimeSpan due = at - time.GetUtcNow();
                timer.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Delivers the in-band digit in progress and the held ones, once the receive loop has ended.</summary>
    private void FinishInBandDtmf()
    {
        if (dtmfDeduplicator is null)
        {
            return;
        }

        ITimer? timer;
        lock (releaseGate)
        {
            timer = releaseTimer;
            releaseTimer = null;
        }

        timer?.Dispose();
        toneDetector?.Flush(inBandDetected);
        dtmfDeduplicator.Flush(deliverDtmf);
    }

    private async Task PlayoutLoopAsync(PeriodicTimer timer)
    {
        long start = time.GetTimestamp();
        long played = 0;
        long frameTicks = options.FrameDuration.Ticks;
        try
        {
            // No token: disposing the timer ends the wait.
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                long due = time.GetElapsedTime(start).Ticks / frameTicks;
                if (due - played > 10)
                {
                    // The loop was held up: skip ahead rather than burst.
                    played = due - 1;
                }

                for (; played < due; played++)
                {
                    CarrierPlayoutStep step;
                    lock (playoutGate)
                    {
                        step = playout!.Read(playoutFrame);
                    }

                    if (step != CarrierPlayoutStep.Waiting)
                    {
                        DeliverNow(playoutFrame, step == CarrierPlayoutStep.Concealed ? AudioRecoveryKind.PacketLossConcealment : AudioRecoveryKind.None, AudioFrameFlags.None);
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
