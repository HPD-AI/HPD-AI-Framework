using System.Buffers;
using System.Runtime.CompilerServices;
using HPD.Audio.Primitives;
using HPD.Audio.TurnDetection;
using HPD.Audio.VoiceActivity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Turns;

/// <summary>
/// Turn evidence from the caller's audio (tracker items 2 and 3): a voice activity detector and the acoustic endpointer
/// (<see cref="VoiceActivityMonitor"/>), and an optional end-of-turn detector such as Smart Turn, run once per pause.
/// </summary>
/// <remarks>
/// <para>Evidence, in audio order, with positions on the pump's clock:</para>
/// <list type="bullet">
/// <item><see cref="TurnEvidence.SpeechStarted"/> when speech starts a turn or resumes inside one;</item>
/// <item><see cref="TurnEvidence.Speaking"/> while the caller speaks, about every <see cref="SilenceInterval"/> of audio,
/// so barge-in can measure speech still going on;</item>
/// <item><see cref="TurnEvidence.SpeechStopped"/> at the position the silence began;</item>
/// <item><see cref="TurnEvidence.Silence"/> while the caller is paused, about every <see cref="SilenceInterval"/> of audio,
/// so the reducer's clock follows the audio;</item>
/// <item><see cref="TurnEvidence.EndOfTurnScore"/> when the pause reaches the endpointer's end-of-turn check (200 ms, or
/// <see cref="VoiceTurnSettings.CompleteSilence"/> when shorter), from the turn's audio, at most the last 8 s.</item>
/// </list>
/// <para>
/// The endpointer's own silence timeout is set to <see cref="VoiceTurnSettings.IncompleteSilence"/>; the reducer, not the
/// endpointer, decides when the turn ends. The end-of-turn detector runs on the reading task; Smart Turn takes tens of
/// milliseconds, which the consumer's buffer absorbs.
/// </para>
/// </remarks>
internal sealed class VoiceActivityTurnEvidence : ITurnEvidenceSource
{
    /// <summary>How often, in audio, a pause is reported with <see cref="TurnEvidence.Silence"/>.</summary>
    public static readonly TimeSpan SilenceInterval = TimeSpan.FromMilliseconds(100);

    // Audio before the turn's first speech given to the end-of-turn detector, as Pipecat's Smart Turn keeps.
    private static readonly TimeSpan PreSpeech = TimeSpan.FromMilliseconds(500);

    private readonly VoiceActivityMonitor _monitor;
    private readonly IEndOfTurnDetector? _endOfTurn;
    private readonly IDisposable? _ownedEndOfTurn;
    private readonly ILogger _logger;
    private bool _disposed;

    /// <param name="detector">Scores 16 kHz frames for speech; the source owns and disposes it.</param>
    /// <param name="endOfTurn">Judges a paused turn, or null for none.</param>
    /// <param name="turn">The turn settings the endpointer follows.</param>
    /// <param name="ownsEndOfTurn">Whether disposing the source disposes <paramref name="endOfTurn"/>.</param>
    /// <param name="logger">Where detector failures are logged.</param>
    public VoiceActivityTurnEvidence(
        IVoiceActivityDetector detector,
        IEndOfTurnDetector? endOfTurn,
        VoiceTurnSettings turn,
        bool ownsEndOfTurn = false,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(turn);
        _monitor = new VoiceActivityMonitor(detector, EndpointingFor(turn), EndOfTurnAudio.MaximumDuration + PreSpeech);
        _endOfTurn = endOfTurn;
        _ownedEndOfTurn = ownsEndOfTurn ? endOfTurn as IDisposable : null;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The endpointer settings for <paramref name="turn"/>: the defaults, with the silences kept in order.</summary>
    internal static VoiceActivityEndpointingOptions EndpointingFor(VoiceTurnSettings turn)
    {
        var defaults = new VoiceActivityEndpointingOptions();
        var minimumSilence = Min(defaults.MinimumSilenceDuration, turn.CompleteSilence);
        var check = Max(minimumSilence, Min(defaults.EndOfTurnCheckDelay, turn.CompleteSilence));
        var timeout = Max(check, turn.IncompleteSilence);
        return defaults with
        {
            MinimumSilenceDuration = minimumSilence,
            EndOfTurnCheckDelay = check,
            SilenceTimeout = timeout,
            MaximumSilence = Max(defaults.MaximumSilence, timeout)
        };
    }

    public async IAsyncEnumerable<TurnEvidence> ReadAsync(
        Pipe.ChannelReader<InboundAudioFrame> audio,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var events = new List<VoiceActivityEvent>();
        var evidence = new List<TurnEvidence>();
        var recent = _endOfTurn is null ? null : ArrayPool<float>.Shared.Rent((int)((EndOfTurnAudio.MaximumDuration + PreSpeech).Ticks * VoiceActivityMonitor.SampleRate / TimeSpan.TicksPerSecond));
        TimeSpan? lastSilence = null;
        TimeSpan? lastSpeaking = null;
        var clock = new PumpClock();
        try
        {
            await foreach (var frame in audio.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                events.Clear();
                evidence.Clear();
                // The monitor counts the samples it was given; frames this consumer lost make the pump's clock run
                // ahead of it, so positions are moved onto the pump's clock (frame.Position) before they leave.
                clock.Align(_monitor.Endpointer.Position, frame.Position);
                _monitor.Write(
                    new AudioFrame { Data = frame.Pcm, Format = frame.Format, SamplesPerChannel = frame.SamplesPerChannel },
                    events);

                foreach (var item in events)
                {
                    switch (item.Kind)
                    {
                        case VoiceActivityEventKind.SpeechStarted:
                        case VoiceActivityEventKind.SpeechResumed:
                            lastSilence = null;
                            lastSpeaking = item.Position;
                            evidence.Add(new TurnEvidence.SpeechStarted(clock.ToPump(item.Position)));
                            break;
                        case VoiceActivityEventKind.SpeechStopped:
                            evidence.Add(new TurnEvidence.SpeechStopped(clock.ToPump(item.Position)));
                            break;
                        case VoiceActivityEventKind.EndOfTurnCheck when recent is not null:
                            if (await ScoreAsync(recent, clock.ToPump(item.Position), cancellationToken)
                                    .ConfigureAwait(false) is { } score)
                                evidence.Add(score);
                            break;
                    }
                }

                // A pause is reported as it lengthens, from the end of the frame that reached it; speech the same way.
                var endpointer = _monitor.Endpointer;
                // Only while speech is heard: a short silence inside speech may become a stop at its start.
                if (endpointer.State == VoiceActivityEndpointingState.Speaking && endpointer.SilenceStart is null &&
                    lastSpeaking is { } spoke && endpointer.Position - spoke >= SilenceInterval)
                {
                    lastSpeaking = endpointer.Position;
                    evidence.Add(new TurnEvidence.Speaking(clock.ToPump(endpointer.Position)));
                }

                if (endpointer.State == VoiceActivityEndpointingState.Paused && endpointer.SilenceStart is { } silenceStart &&
                    (events.Count > 0 || lastSilence is null || endpointer.Position - lastSilence.Value >= SilenceInterval))
                {
                    lastSilence = endpointer.Position;
                    evidence.Add(new TurnEvidence.Silence(
                        clock.ToPump(endpointer.Position), clock.ToPump(endpointer.Position) - clock.ToPump(silenceStart)));
                }

                foreach (var item in evidence)
                    yield return item;
            }
        }
        finally
        {
            if (recent is not null)
                ArrayPool<float>.Shared.Return(recent);
        }
    }

    // Asks the end-of-turn detector about the paused turn: its audio from just before its first speech, up to 8 s.
    private async ValueTask<TurnEvidence?> ScoreAsync(
        float[] recent,
        TimeSpan pumpPosition,
        CancellationToken cancellationToken)
    {
        var endpointer = _monitor.Endpointer;
        var turnAudio = endpointer.TurnStart is { } start ? endpointer.Position - start + PreSpeech : EndOfTurnAudio.MaximumDuration;
        var wanted = (int)Math.Min(
            EndOfTurnAudio.MaximumSamples,
            turnAudio.Ticks * VoiceActivityMonitor.SampleRate / TimeSpan.TicksPerSecond);
        var count = _monitor.CopyRecentAudio(recent.AsSpan(0, wanted));
        try
        {
            var result = await _endOfTurn!.DetectAsync(
                new EndOfTurnRequest { Audio = recent.AsMemory(0, count) }, cancellationToken).ConfigureAwait(false);
            return new TurnEvidence.EndOfTurnScore(pumpPosition, Math.Clamp(result.Probability, 0, 1));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Without a score the reducer waits the longer silence.
            _logger.LogWarning(exception, "The end-of-turn detector failed; the turn ends on silence.");
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _monitor.Dispose();
            _ownedEndOfTurn?.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>
    /// Maps the monitor's clock (the samples it was given) to the pump's (<see cref="InboundAudioFrame.Position"/>):
    /// each lost stretch of audio adds an offset from the monitor position where it happened on.
    /// </summary>
    internal sealed class PumpClock
    {
        // Monitor position where an offset starts, and the offset, oldest first. A position before the first gap needs
        // no offset.
        private readonly List<(TimeSpan From, TimeSpan Offset)> _segments = [];
        private const int MaxSegments = 256;

        /// <summary>The frame starting at <paramref name="pump"/> on the pump's clock is written at <paramref name="monitor"/>.</summary>
        public void Align(TimeSpan monitor, TimeSpan pump)
        {
            var offset = pump - monitor;
            var current = _segments.Count == 0 ? TimeSpan.Zero : _segments[^1].Offset;
            if (offset == current)
                return;
            if (_segments.Count > 0 && _segments[^1].From == monitor)
                _segments[^1] = (monitor, offset);
            else
                _segments.Add((monitor, offset));
            if (_segments.Count > MaxSegments)
                _segments.RemoveAt(0);
        }

        /// <summary>The pump position of the monitor position <paramref name="monitor"/>.</summary>
        public TimeSpan ToPump(TimeSpan monitor)
        {
            for (var index = _segments.Count - 1; index >= 0; index--)
            {
                if (monitor >= _segments[index].From)
                    return monitor + _segments[index].Offset;
            }
            return monitor;
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
