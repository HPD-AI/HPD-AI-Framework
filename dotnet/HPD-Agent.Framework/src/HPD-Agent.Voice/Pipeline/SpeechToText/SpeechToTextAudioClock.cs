namespace HPD.Agent.Voice.Pipeline.SpeechToText;

/// <summary>
/// Maps the STT provider's audio clock (the samples the leg wrote, from zero) to the call's inbound audio clock
/// (<see cref="InboundAudioFrame.Position"/>). They differ where the STT consumer's buffer dropped frames: the provider
/// hears the audio before and after the gap back to back. Thread-safe: the leg's writer advances it while its reader maps.
/// </summary>
internal sealed class SpeechToTextAudioClock
{
    private const int SegmentsKept = 256;

    private readonly object _gate = new();
    private readonly int _sampleRate;
    // Each segment: where in the provider's audio a run of contiguous call audio starts, and where that is in the call.
    private readonly List<(long Samples, TimeSpan Call)> _segments = [];
    private long _written;
    private TimeSpan _end;
    private bool _padded;

    public SpeechToTextAudioClock(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _sampleRate = sampleRate;
    }

    /// <summary>Samples written to the provider so far.</summary>
    public long Written
    {
        get { lock (_gate) return _written; }
    }

    /// <summary>Where in the call the audio written so far ends; zero before the first frame.</summary>
    public TimeSpan End
    {
        get { lock (_gate) return _end; }
    }

    /// <summary>The provider's audio written so far, as a duration.</summary>
    public TimeSpan WrittenDuration
    {
        get { lock (_gate) return Duration(_written); }
    }

    /// <summary>Records a frame written to the provider.</summary>
    /// <param name="position">Where the frame starts in the call.</param>
    /// <param name="samples">Samples (per channel) in the frame.</param>
    public void Advance(TimeSpan position, int samples)
    {
        lock (_gate)
        {
            // A frame that does not start where the last ended (to the sample), or follows padding, begins a new segment.
            if (_segments.Count == 0 || _padded ||
                Math.Abs((position - _end).Ticks) >= TimeSpan.TicksPerSecond / _sampleRate)
            {
                _padded = false;
                if (_segments.Count == SegmentsKept)
                    _segments.RemoveAt(0);
                _segments.Add((_written, position));
            }
            _written += samples;
            _end = position + Duration(samples);
        }
    }

    /// <summary>
    /// Records silence the provider got that is not call audio (a commit padded to a minimum length): the provider's
    /// clock moves on, the call's does not. A provider time inside it maps to where the call audio before it ended.
    /// </summary>
    /// <param name="samples">Samples (per channel) of silence.</param>
    public void Pad(long samples)
    {
        if (samples <= 0)
            return;
        lock (_gate)
        {
            if (_segments.Count == SegmentsKept)
                _segments.RemoveAt(0);
            // The padding is a segment of its own that stays at the call position where it was added.
            _segments.Add((_written, _end));
            _paddingSegments.Add(_written);
            if (_paddingSegments.Count > SegmentsKept)
                _paddingSegments.RemoveAt(0);
            _written += samples;
            _padded = true;
        }
    }

    // Where in the provider's audio each padding segment starts.
    private readonly List<long> _paddingSegments = [];

    /// <summary>
    /// The call position of <paramref name="providerTime"/>, a time on the provider's clock (for example a word's end),
    /// or null when it lies outside the audio written (so it cannot be on the provider's clock).
    /// </summary>
    public TimeSpan? ToCall(TimeSpan providerTime)
    {
        lock (_gate)
        {
            if (providerTime < TimeSpan.Zero || _segments.Count == 0 || providerTime > Duration(_written))
                return null;
            var samples = (long)Math.Round(providerTime.TotalSeconds * _sampleRate);
            for (var index = _segments.Count - 1; index >= 0; index--)
            {
                var (start, call) = _segments[index];
                if (samples >= start)
                    return _paddingSegments.Contains(start) ? call : call + Duration(samples - start);
            }
            // Older than the segments kept: measure from the oldest kept.
            return _segments[0].Call - Duration(_segments[0].Samples - samples);
        }
    }

    private TimeSpan Duration(long samples) => TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / _sampleRate);
}
