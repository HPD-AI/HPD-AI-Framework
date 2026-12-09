#nullable enable

using HPD.Audio.VoiceActivity;

namespace HPD.Audio.VoiceActivity.Tests;

/// <summary>Acoustic endpointing scenarios on 20 ms frames with the default settings unless stated.</summary>
public sealed class VoiceActivityEndpointerTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public void Speech_starts_a_turn_after_the_minimum_and_reports_where_it_began()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0f, 5);
        Feed(endpointer, events, 0.9f, 4);
        Assert.Empty(events);
        Feed(endpointer, events, 0.9f, 1);

        Assert.Equal([Event(VoiceActivityEventKind.SpeechStarted, 100)], events);
        Assert.Equal(VoiceActivityEndpointingState.Speaking, endpointer.State);
        Assert.Equal(Ms(100), endpointer.TurnStart);
    }

    [Fact]
    public void Speech_shorter_than_the_minimum_starts_nothing()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 4);
        Feed(endpointer, events, 0f, 100);

        Assert.Empty(events);
        Assert.Equal(VoiceActivityEndpointingState.Idle, endpointer.State);
    }

    [Fact]
    public void A_pause_raises_stopped_then_check_then_timeout_on_the_stream_clock()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 60);

        Assert.Equal(
            [
                Event(VoiceActivityEventKind.SpeechStarted, 0),
                Event(VoiceActivityEventKind.SpeechStopped, 200),
                Event(VoiceActivityEventKind.EndOfTurnCheck, 400),
                Event(VoiceActivityEventKind.SilenceTimeout, 1000),
            ],
            events);
        Assert.Equal(VoiceActivityEndpointingState.Idle, endpointer.State);
        Assert.Null(endpointer.TurnStart);
    }

    [Fact]
    public void Speech_resuming_inside_the_pause_cancels_its_timers()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 15);
        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0.9f, 40);

        Assert.Equal(
            [
                Event(VoiceActivityEventKind.SpeechStarted, 0),
                Event(VoiceActivityEventKind.SpeechStopped, 200),
                Event(VoiceActivityEventKind.EndOfTurnCheck, 400),
                Event(VoiceActivityEventKind.SpeechResumed, 500),
            ],
            events);
        Assert.Equal(VoiceActivityEndpointingState.Speaking, endpointer.State);
        Assert.Null(endpointer.SilenceStart);
    }

    [Fact]
    public void A_gap_shorter_than_the_minimum_silence_is_not_a_pause()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 4);
        Feed(endpointer, events, 0.9f, 60);

        Assert.Equal([Event(VoiceActivityEventKind.SpeechStarted, 0)], events);
    }

    [Fact]
    public void Scores_between_the_thresholds_keep_speech_going_but_do_not_start_it()
    {
        var events = new List<VoiceActivityEvent>();
        var idle = new VoiceActivityEndpointer();
        Feed(idle, events, 0.4f, 50);
        Assert.Empty(events);

        var speaking = new VoiceActivityEndpointer();
        Feed(speaking, events, 0.9f, 10);
        Feed(speaking, events, 0.4f, 100);
        Assert.Equal([Event(VoiceActivityEventKind.SpeechStarted, 0)], events);
        Assert.Equal(VoiceActivityEndpointingState.Speaking, speaking.State);
    }

    [Fact]
    public void SetSilenceTimeout_waits_longer_up_to_the_hard_horizon_and_is_bounded()
    {
        var endpointer = new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions { MaximumSilenceTimeoutChanges = 1 });
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 10);
        Assert.Equal(VoiceActivityEventKind.EndOfTurnCheck, events[^1].Kind);

        Assert.Throws<ArgumentOutOfRangeException>(() => endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(3.5)));
        Assert.True(endpointer.SetSilenceTimeout(TimeSpan.FromMilliseconds(1500)));
        Assert.False(endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(2)));
        Feed(endpointer, events, 0f, 100);

        Assert.Equal(Event(VoiceActivityEventKind.SilenceTimeout, 1700), events[^1]);
        Assert.DoesNotContain(events, e => e.Kind == VoiceActivityEventKind.SilenceTimeout && e.Position == Ms(1000));
    }

    [Fact]
    public void A_shorter_timeout_already_passed_fires_at_the_next_frame()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 10);
        Assert.True(endpointer.SetSilenceTimeout(TimeSpan.FromMilliseconds(100)));
        events.Clear();
        Feed(endpointer, events, 0f, 1);

        Assert.Equal([Event(VoiceActivityEventKind.SilenceTimeout, 300)], events);
    }

    [Fact]
    public void SetSilenceTimeout_without_a_pause_changes_nothing()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Assert.False(endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(1)));
        Feed(endpointer, events, 0.9f, 10);
        Assert.False(endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void EndTurn_after_a_check_cancels_the_timeout()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 10);
        Assert.True(endpointer.EndTurn());
        events.Clear();
        Feed(endpointer, events, 0f, 100);

        Assert.Empty(events);
        Assert.Equal(VoiceActivityEndpointingState.Idle, endpointer.State);
        Assert.False(endpointer.EndTurn());
    }

    [Fact]
    public void Reset_makes_the_turn_timers_stale_and_keeps_the_clock()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 5);
        endpointer.Reset();
        events.Clear();
        Feed(endpointer, events, 0f, 100);
        Feed(endpointer, events, 0.9f, 5);

        Assert.Equal([Event(VoiceActivityEventKind.SpeechStarted, 2300)], events);
    }

    [Fact]
    public void The_maximum_turn_deadline_ends_a_turn_that_never_pauses()
    {
        var endpointer = new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions { MaximumTurnDuration = TimeSpan.FromSeconds(1) });
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 60);

        Assert.Equal(
            [
                Event(VoiceActivityEventKind.SpeechStarted, 0),
                Event(VoiceActivityEventKind.MaximumTurnReached, 1000),
                Event(VoiceActivityEventKind.SpeechStarted, 1000),
            ],
            events);
    }

    [Fact]
    public void The_check_and_minimum_silence_may_coincide_and_stay_in_order()
    {
        var endpointer = new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions
        {
            MinimumSilenceDuration = TimeSpan.FromMilliseconds(200),
            EndOfTurnCheckDelay = TimeSpan.FromMilliseconds(200),
        });
        var events = new List<VoiceActivityEvent>();

        Feed(endpointer, events, 0.9f, 10);
        Feed(endpointer, events, 0f, 10);

        Assert.Equal(
            [
                Event(VoiceActivityEventKind.SpeechStarted, 0),
                Event(VoiceActivityEventKind.SpeechStopped, 200),
                Event(VoiceActivityEventKind.EndOfTurnCheck, 400),
            ],
            events);
    }

    [Fact]
    public void Invalid_input_and_settings_are_refused()
    {
        var endpointer = new VoiceActivityEndpointer();
        var events = new List<VoiceActivityEvent>();

        Assert.Throws<ArgumentOutOfRangeException>(() => endpointer.Process(float.NaN, Frame, events));
        Assert.Throws<ArgumentOutOfRangeException>(() => endpointer.Process(1.5f, Frame, events));
        Assert.Throws<ArgumentOutOfRangeException>(() => endpointer.Process(0.5f, TimeSpan.Zero, events));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions { DeactivationThreshold = 0.6f }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions { SilenceTimeout = TimeSpan.FromSeconds(5) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivityEndpointer(new VoiceActivityEndpointingOptions { EndOfTurnCheckDelay = TimeSpan.FromMilliseconds(50) }));
    }

    private static void Feed(VoiceActivityEndpointer endpointer, List<VoiceActivityEvent> events, float probability, int frames)
    {
        for (int index = 0; index < frames; index++)
        {
            endpointer.Process(probability, Frame, events);
        }
    }

    private static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    private static VoiceActivityEvent Event(VoiceActivityEventKind kind, int milliseconds) => new(kind, Ms(milliseconds));
}
