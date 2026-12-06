#nullable enable

using HPD.Audio.TurnDetection;

namespace HPD.Audio.TurnDetection.Tests;

public sealed class EndOfTurnContractTests
{
    [Fact]
    public void The_audio_format_is_the_last_8_seconds_at_16_kHz()
    {
        Assert.Equal(16_000, EndOfTurnAudio.SampleRate);
        Assert.Equal(128_000, EndOfTurnAudio.MaximumSamples);
        Assert.Equal(TimeSpan.FromSeconds(8), EndOfTurnAudio.MaximumDuration);
    }

    [Fact]
    public void Results_are_not_eager_unless_said_and_compare_by_value()
    {
        var result = new EndOfTurnResult(0.8);

        Assert.False(result.Eager);
        Assert.Equal(new EndOfTurnResult(0.8, Eager: false), result);
        Assert.NotEqual(new EndOfTurnResult(0.8, Eager: true), result);
    }

    [Fact]
    public async Task Each_detector_reads_only_the_fields_it_understands()
    {
        var request = new EndOfTurnRequest
        {
            Audio = new float[16_000],
            Transcript = "I'd like to book a table for",
            LastAssistantText = "How can I help?",
            Language = "en",
        };

        IEndOfTurnDetector text = new TrailingWordDetector();
        EndOfTurnResult result = await text.DetectAsync(request, CancellationToken.None);
        Assert.Equal(0.1, result.Probability);

        EndOfTurnResult audioOnly = await text.DetectAsync(new EndOfTurnRequest { Audio = new float[16_000] }, CancellationToken.None);
        Assert.Equal(0.5, audioOnly.Probability);
    }

    // A text detector: a transcript ending in a preposition is unlikely to be finished.
    private sealed class TrailingWordDetector : IEndOfTurnDetector
    {
        public ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct)
        {
            if (request.Transcript is null)
            {
                return ValueTask.FromResult(new EndOfTurnResult(0.5));
            }

            string last = request.Transcript.Split(' ')[^1];
            return ValueTask.FromResult(new EndOfTurnResult(last is "for" or "to" or "and" ? 0.1 : 0.9));
        }
    }
}
