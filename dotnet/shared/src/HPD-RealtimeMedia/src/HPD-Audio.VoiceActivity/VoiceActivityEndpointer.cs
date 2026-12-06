#nullable enable

namespace HPD.Audio.VoiceActivity;

/// <summary>
/// Settings for <see cref="VoiceActivityEndpointer"/>. The defaults suit a voice agent with an
/// end-of-turn detector run once silence passes 200 ms, and a silence-only fallback at 800 ms.
/// </summary>
public sealed record VoiceActivityEndpointingOptions
{
    /// <summary>Gets the score at or above which a frame starts counting as speech. The default is 0.5.</summary>
    public float ActivationThreshold { get; init; } = 0.5f;

    /// <summary>
    /// Gets the score below which a frame of ongoing speech counts as silence. It is at most
    /// <see cref="ActivationThreshold"/>, which gives the decision hysteresis. The default is 0.35.
    /// </summary>
    public float DeactivationThreshold { get; init; } = 0.35f;

    /// <summary>Gets how long speech must last before it starts (or resumes) a turn. The default is 100 ms.</summary>
    public TimeSpan MinimumSpeechDuration { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets how long silence must last before speech counts as stopped. The default is 100 ms.</summary>
    public TimeSpan MinimumSilenceDuration { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets the silence after which <see cref="VoiceActivityEventKind.EndOfTurnCheck"/> is raised, the
    /// moment to ask an end-of-turn detector. The default is 200 ms.
    /// </summary>
    public TimeSpan EndOfTurnCheckDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Gets the silence after which <see cref="VoiceActivityEventKind.SilenceTimeout"/> ends the turn
    /// on silence alone. <see cref="VoiceActivityEndpointer.SetSilenceTimeout"/> changes it for the
    /// current pause. The default is 800 ms.
    /// </summary>
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// Gets the hard limit on a pause: <see cref="VoiceActivityEndpointer.SetSilenceTimeout"/> cannot
    /// wait longer. The default is 3 seconds.
    /// </summary>
    public TimeSpan MaximumSilence { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets how often <see cref="VoiceActivityEndpointer.SetSilenceTimeout"/> may change one pause's timeout. The default is 4.</summary>
    public int MaximumSilenceTimeoutChanges { get; init; } = 4;

    /// <summary>
    /// Gets the longest a turn may run from its first speech before
    /// <see cref="VoiceActivityEventKind.MaximumTurnReached"/> ends it, or null for no limit (the default).
    /// </summary>
    public TimeSpan? MaximumTurnDuration { get; init; }
}

/// <summary>What a <see cref="VoiceActivityEvent"/> reports.</summary>
public enum VoiceActivityEventKind
{
    /// <summary>Speech lasted <see cref="VoiceActivityEndpointingOptions.MinimumSpeechDuration"/> outside a turn: a turn starts. The position is where the speech began.</summary>
    SpeechStarted = 1,

    /// <summary>Silence lasted <see cref="VoiceActivityEndpointingOptions.MinimumSilenceDuration"/>: speech stopped. The position is where the silence began.</summary>
    SpeechStopped = 2,

    /// <summary>Speech lasted <see cref="VoiceActivityEndpointingOptions.MinimumSpeechDuration"/> after it stopped, inside the same turn. The position is where the speech began.</summary>
    SpeechResumed = 3,

    /// <summary>Silence lasted <see cref="VoiceActivityEndpointingOptions.EndOfTurnCheckDelay"/>: ask an end-of-turn detector now.</summary>
    EndOfTurnCheck = 4,

    /// <summary>Silence reached the pause's timeout: the turn ended on silence alone.</summary>
    SilenceTimeout = 5,

    /// <summary>The turn reached <see cref="VoiceActivityEndpointingOptions.MaximumTurnDuration"/> and ended.</summary>
    MaximumTurnReached = 6,
}

/// <summary>Where <see cref="VoiceActivityEndpointer"/> is in a turn.</summary>
public enum VoiceActivityEndpointingState
{
    /// <summary>No turn: waiting for speech.</summary>
    Idle = 1,

    /// <summary>In a turn, with speech ongoing (including a silence shorter than the minimum).</summary>
    Speaking = 2,

    /// <summary>In a turn, after speech stopped: waiting for it to resume or for the turn to end.</summary>
    Paused = 3,
}

/// <summary>A speech or silence event at a position in the audio stream.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Position">Where in the stream it happened, from the first frame processed.</param>
public readonly record struct VoiceActivityEvent(VoiceActivityEventKind Kind, TimeSpan Position);

/// <summary>
/// Acoustic endpointing: turns per-frame speech scores into turn, speech and silence events with
/// silence timers and deadlines.
/// </summary>
/// <remarks>
/// <para>
/// Feed one score per frame with <see cref="Process"/>. Time is the audio stream's own position (the
/// sum of the frame durations), never the wall clock, so the same audio always gives the same events.
/// Timers fire at the end of the first frame that reaches them, and every timer ends exactly once: a
/// silence timer whose pause is broken by speech is cancelled, and a fire and a cancel never both act.
/// </para>
/// <para>
/// A turn starts with <see cref="VoiceActivityEventKind.SpeechStarted"/>. When silence follows,
/// <see cref="VoiceActivityEventKind.SpeechStopped"/>, then
/// <see cref="VoiceActivityEventKind.EndOfTurnCheck"/>, then
/// <see cref="VoiceActivityEventKind.SilenceTimeout"/> are raised as the silence lengthens, unless
/// speech resumes. With an end-of-turn detector, run it on
/// <see cref="VoiceActivityEventKind.EndOfTurnCheck"/>, then call <see cref="EndTurn"/> to end the turn
/// or <see cref="SetSilenceTimeout"/> to wait longer (up to
/// <see cref="VoiceActivityEndpointingOptions.MaximumSilence"/>). Without one, the turn ends on
/// <see cref="VoiceActivityEventKind.SilenceTimeout"/>. An instance is not thread-safe.
/// </para>
/// </remarks>
public sealed class VoiceActivityEndpointer
{
    private readonly VoiceActivityEndpointingOptions options;
    private readonly EndpointTimerSet timers = new(maximumActive: 4);
    private readonly List<EndpointTimer> fired = [];
    private EndpointTimer? silenceTimeout;
    private TimeSpan? speechRunStart;

    /// <summary>Initializes a new instance of the <see cref="VoiceActivityEndpointer"/> class.</summary>
    /// <param name="options">The settings, or null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range, or the silence durations are out of order.</exception>
    public VoiceActivityEndpointer(VoiceActivityEndpointingOptions? options = null)
    {
        this.options = options ?? new VoiceActivityEndpointingOptions();
        Validate(this.options);
    }

    /// <summary>Gets the settings.</summary>
    public VoiceActivityEndpointingOptions Options => options;

    /// <summary>Gets where the endpointer is in a turn.</summary>
    public VoiceActivityEndpointingState State { get; private set; } = VoiceActivityEndpointingState.Idle;

    /// <summary>Gets the stream position after the last frame processed.</summary>
    public TimeSpan Position { get; private set; }

    /// <summary>Gets where the current turn's first speech began, or null outside a turn.</summary>
    public TimeSpan? TurnStart { get; private set; }

    /// <summary>Gets where the current silence inside a turn began, or null when there is none.</summary>
    public TimeSpan? SilenceStart { get; private set; }

    /// <summary>Processes the score of the next frame and adds the events it causes, in order.</summary>
    /// <param name="speechProbability">The frame's speech probability, in [0, 1].</param>
    /// <param name="frameDuration">The frame's duration; positive.</param>
    /// <param name="events">Receives the events, oldest first.</param>
    public void Process(float speechProbability, TimeSpan frameDuration, ICollection<VoiceActivityEvent> events)
    {
        if (!(speechProbability is >= 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(speechProbability), speechProbability, "A speech probability is from 0 to 1.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(frameDuration, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(events);

        TimeSpan frameStart = Position;
        Position += frameDuration;
        if (State == VoiceActivityEndpointingState.Speaking)
        {
            if (speechProbability >= options.DeactivationThreshold)
            {
                if (SilenceStart is not null)
                {
                    CancelSilenceTimers();
                }
            }
            else if (SilenceStart is null)
            {
                ArmSilenceTimers(frameStart);
            }
        }
        else if (speechProbability >= options.ActivationThreshold)
        {
            speechRunStart ??= frameStart;
            if (Position - speechRunStart.Value >= options.MinimumSpeechDuration)
            {
                ConfirmSpeech(speechRunStart.Value, events);
            }
        }
        else
        {
            speechRunStart = null;
        }

        FireTimers(events);
    }

    /// <summary>
    /// Changes how long the current pause may last before <see cref="VoiceActivityEventKind.SilenceTimeout"/>,
    /// counted from where the silence began; for example longer after a detector judged the turn
    /// incomplete. A timeout already passed fires at the next frame.
    /// </summary>
    /// <param name="silence">The silence to wait for, at most <see cref="VoiceActivityEndpointingOptions.MaximumSilence"/>.</param>
    /// <returns>
    /// False, changing nothing, when there is no pause to time or it has been changed
    /// <see cref="VoiceActivityEndpointingOptions.MaximumSilenceTimeoutChanges"/> times.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="silence"/> is negative or above <see cref="VoiceActivityEndpointingOptions.MaximumSilence"/>.</exception>
    public bool SetSilenceTimeout(TimeSpan silence)
    {
        if (silence < TimeSpan.Zero || silence > options.MaximumSilence)
        {
            throw new ArgumentOutOfRangeException(nameof(silence), silence, $"The silence timeout is from zero to MaximumSilence ({options.MaximumSilence}).");
        }

        if (SilenceStart is not { } start || silenceTimeout is null)
        {
            return false;
        }

        if (!timers.TryRearm(silenceTimeout, start + silence, Position, out EndpointTimer? next))
        {
            return false;
        }

        silenceTimeout = next;
        return true;
    }

    /// <summary>Ends the current turn, for example when an end-of-turn detector judged it complete, and cancels its timers.</summary>
    /// <returns>False when there was no turn.</returns>
    public bool EndTurn()
    {
        bool hadTurn = State != VoiceActivityEndpointingState.Idle;
        foreach (EndpointTimer timer in timers.Active.ToArray())
        {
            timers.Cancel(timer, Position);
        }

        ClearTurn();
        speechRunStart = null;
        return hadTurn;
    }

    /// <summary>
    /// Abandons the current turn after a break in the audio: its timers go stale and never fire. The
    /// stream position continues.
    /// </summary>
    public void Reset()
    {
        timers.Invalidate(Position);
        ClearTurn();
        speechRunStart = null;
    }

    private void ConfirmSpeech(TimeSpan start, ICollection<VoiceActivityEvent> events)
    {
        speechRunStart = null;
        if (State == VoiceActivityEndpointingState.Paused)
        {
            CancelSilenceTimers();
            State = VoiceActivityEndpointingState.Speaking;
            events.Add(new VoiceActivityEvent(VoiceActivityEventKind.SpeechResumed, start));
            return;
        }

        State = VoiceActivityEndpointingState.Speaking;
        TurnStart = start;
        if (options.MaximumTurnDuration is { } maximum)
        {
            timers.TryArm(EndpointTimerKind.MaximumTurn, start + maximum, start + maximum, 0, out _);
        }

        events.Add(new VoiceActivityEvent(VoiceActivityEventKind.SpeechStarted, start));
    }

    private void ArmSilenceTimers(TimeSpan start)
    {
        SilenceStart = start;
        TimeSpan horizon = start + options.MaximumSilence;
        timers.TryArm(EndpointTimerKind.SpeechStopped, start + options.MinimumSilenceDuration, horizon, 0, out _);
        timers.TryArm(EndpointTimerKind.EndOfTurnCheck, start + options.EndOfTurnCheckDelay, horizon, 0, out _);
        timers.TryArm(EndpointTimerKind.SilenceTimeout, start + options.SilenceTimeout, horizon, options.MaximumSilenceTimeoutChanges, out silenceTimeout);
    }

    private void CancelSilenceTimers()
    {
        foreach (EndpointTimer timer in timers.Active.ToArray())
        {
            if (timer.Kind != EndpointTimerKind.MaximumTurn)
            {
                timers.Cancel(timer, Position);
            }
        }

        SilenceStart = null;
        silenceTimeout = null;
    }

    private void FireTimers(ICollection<VoiceActivityEvent> events)
    {
        fired.Clear();
        timers.FireDue(Position, fired);
        foreach (EndpointTimer timer in fired)
        {
            if (State == VoiceActivityEndpointingState.Idle)
            {
                // An earlier timer in this frame ended the turn; the rest have nothing to act on.
                break;
            }

            switch (timer.Kind)
            {
                case EndpointTimerKind.SpeechStopped:
                    State = VoiceActivityEndpointingState.Paused;
                    events.Add(new VoiceActivityEvent(VoiceActivityEventKind.SpeechStopped, SilenceStart!.Value));
                    break;
                case EndpointTimerKind.EndOfTurnCheck:
                    events.Add(new VoiceActivityEvent(VoiceActivityEventKind.EndOfTurnCheck, timer.Due));
                    break;
                case EndpointTimerKind.SilenceTimeout:
                    events.Add(new VoiceActivityEvent(VoiceActivityEventKind.SilenceTimeout, timer.Due));
                    EndTurn();
                    break;
                case EndpointTimerKind.MaximumTurn:
                    events.Add(new VoiceActivityEvent(VoiceActivityEventKind.MaximumTurnReached, timer.Due));
                    EndTurn();
                    break;
            }
        }

        fired.Clear();
    }

    private void ClearTurn()
    {
        State = VoiceActivityEndpointingState.Idle;
        TurnStart = null;
        SilenceStart = null;
        silenceTimeout = null;
    }

    private static void Validate(VoiceActivityEndpointingOptions options)
    {
        if (!(options.ActivationThreshold is > 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ActivationThreshold, "ActivationThreshold must be above 0 and at most 1.");
        }

        if (!(options.DeactivationThreshold >= 0 && options.DeactivationThreshold <= options.ActivationThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.DeactivationThreshold, "DeactivationThreshold must be from 0 to ActivationThreshold.");
        }

        if (options.MinimumSpeechDuration < TimeSpan.Zero || options.MinimumSilenceDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MinimumSpeechDuration and MinimumSilenceDuration cannot be negative.");
        }

        if (!(options.MinimumSilenceDuration <= options.EndOfTurnCheckDelay &&
              options.EndOfTurnCheckDelay <= options.SilenceTimeout &&
              options.SilenceTimeout <= options.MaximumSilence))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The silences must be ordered: MinimumSilenceDuration <= EndOfTurnCheckDelay <= SilenceTimeout <= MaximumSilence.");
        }

        if (options.MaximumSilenceTimeoutChanges < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaximumSilenceTimeoutChanges, "MaximumSilenceTimeoutChanges cannot be negative.");
        }

        if (options.MaximumTurnDuration is { } maximum && maximum <= options.MinimumSpeechDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(options), maximum, "MaximumTurnDuration must be longer than MinimumSpeechDuration.");
        }
    }
}
