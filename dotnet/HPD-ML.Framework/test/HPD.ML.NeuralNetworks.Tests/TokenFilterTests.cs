namespace HPD.ML.NeuralNetworks.Tests;

/// <summary>
/// Each filter on fixed numbers. Unless said otherwise, what is expected was computed with the same numbers by Hugging
/// Face transformers 5.27.1 (the classes of logits_process.py) or by mlx-lm (sample_utils.py).
/// </summary>
public class TokenFilterTests
{
    private static readonly float[] Scored = [2, -1, 0.5f, 3, 1.5f, -2.5f, 0, 2.5f, -0.5f, 1, -3, 0.75f];
    private static readonly int[] Text = [3, 7, 1, 3, 7, 2, 3]; // the prompt is the first 4

    private static float[] Apply(ITokenFilter filter, float[]? scores = null, int[]? text = null, int prompt = 4, int? most = null)
    {
        float[] copy = [.. scores ?? Scored];
        filter.Apply(copy, new TokenContext(text ?? Text, prompt, most));
        return copy;
    }

    // The words that are not ruled out.
    private static int[] Kept(float[] scores) => [.. scores.Index().Where(s => s.Item > float.NegativeInfinity).Select(s => s.Index)];

    private static void Same(float[] expected, float[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            if (float.IsFinite(expected[i]))
                Assert.Equal(expected[i], actual[i], 1e-5f);
            else
                Assert.Equal(expected[i], actual[i]);
    }

    // The scores with some of them changed.
    private static float[] With(params (int Word, float Score)[] changes)
    {
        float[] scores = [.. Scored];
        foreach (var (word, score) in changes)
            scores[word] = score;
        return scores;
    }

    [Fact]
    public void Temperature() => Same(
        [2.85714f, -1.42857f, 0.714286f, 4.28571f, 2.14286f, -3.57143f, 0, 3.57143f, -0.714286f, 1.42857f, -4.28571f, 1.07143f],
        Apply(new TemperatureFilter(0.7f)));

    [Fact]
    public void TopK()
    {
        Assert.Equal([0, 3, 7], Kept(Apply(new TopKFilter(3))));
        Assert.Equal(12, Kept(Apply(new TopKFilter(100))).Length);
        Assert.Equal([0, 1], Kept(Apply(new TopKFilter(1), [2, 2, 1])));
    }

    [Fact]
    public void TopP()
    {
        Assert.Equal([0, 3, 4, 7], Kept(Apply(new TopPFilter(0.8f))));
        Assert.Equal([0, 3, 7], Kept(Apply(new TopPFilter(0.3f, minTokensToKeep: 3))));
        Assert.Equal([3], Kept(Apply(new TopPFilter(0.01f))));
        Assert.Equal(12, Kept(Apply(new TopPFilter(1))).Length);
    }

    [Fact]
    public void MinP()
    {
        Assert.Equal([0, 3, 4, 7], Kept(Apply(new MinPFilter(0.2f))));
        Assert.Equal([0, 3, 7], Kept(Apply(new MinPFilter(0.5f, minTokensToKeep: 3))));
        Assert.Equal(12, Kept(Apply(new MinPFilter(0))).Length);
    }

    [Fact]
    public void TopH() => Assert.Equal([0, 3, 7], Kept(Apply(new TopHFilter(0.6f))));

    [Fact]
    public void Typical()
    {
        Assert.Equal([0, 3, 4, 7], Kept(Apply(new TypicalFilter(0.5f))));
        Assert.Equal([0, 7], Kept(Apply(new TypicalFilter(0.2f, minTokensToKeep: 2))));
    }

    [Fact]
    public void EpsilonAndEta()
    {
        Assert.Equal([0, 3, 4, 7, 9], Kept(Apply(new EpsilonCutoffFilter(0.05f))));
        Assert.Equal([0, 3, 4, 7, 9, 11], Kept(Apply(new EtaCutoffFilter(0.05f))));
        Assert.Equal([3], Kept(Apply(new EpsilonCutoffFilter(0.99f))));
    }

    [Fact]
    public void Xtc()
    {
        // With probability 1 it is always done. mlx-lm keeps the same words.
        Assert.Equal([1, 2, 5, 6, 7, 8, 9, 10, 11], Kept(Apply(new XtcFilter(1, 0.05f, ignored: [7]))));
        Assert.Equal([0, 1, 2, 4, 5, 6, 8, 9, 10, 11], Kept(Apply(new XtcFilter(1, 0.1f))));
        Assert.Equal(12, Kept(Apply(new XtcFilter(0, 0.05f))).Length);
    }

    [Fact]
    public void RepeatPenalty()
    {
        // Words 1, 2, 3 and 7: once each, however often they came.
        Same(With((1, -1.3f), (2, 0.384615f), (3, 2.30769f), (7, 1.92308f)), Apply(new RepeatPenaltyFilter(1.3f)));
        Same(With((2, 0.384615f), (3, 2.30769f), (7, 1.92308f)), Apply(new RepeatPenaltyFilter(1.3f, window: 3)));
    }

    [Fact]
    public void PresenceAndFrequencyPenalty()
    {
        Same(With((1, -1.4f), (2, 0.1f), (3, 2.6f), (7, 2.1f)), Apply(new PresencePenaltyFilter(0.4f)));
        Same(With((1, -1.4f), (2, 0.1f), (3, 1.8f), (7, 1.7f)), Apply(new FrequencyPenaltyFilter(0.4f)));
        Same(With((2, 0.1f), (3, 2.6f), (7, 2.1f)), Apply(new FrequencyPenaltyFilter(0.4f, window: 3)));
    }

    [Fact]
    public void NoRepeatNGram()
    {
        const float o = float.NegativeInfinity;
        Same(With((7, o)), Apply(new NoRepeatNGramFilter(2)));
        Same(With((1, o), (2, o), (3, o), (7, o)), Apply(new NoRepeatNGramFilter(1)));
        Same(Scored, Apply(new NoRepeatNGramFilter(8)));
    }

    [Fact]
    public void SequenceBoostAndBan()
    {
        Same(With((4, 3), (5, -0.5f)), Apply(new SequenceBoostFilter(
            [new([4], 1.5f), new([2, 3, 5], 2), new([7, 0], -1), new([1, 9], 4)])));
        Same(With((4, float.NegativeInfinity), (5, float.NegativeInfinity)),
            Apply(new BannedSequencesFilter([[4], [2, 3, 5], [7, 0]])));
        Assert.Throws<ArgumentException>(() => Apply(new BannedSequencesFilter([[12]])));
        Assert.Throws<ArgumentException>(() => new BannedSequencesFilter([[]]));
    }

    [Fact]
    public void GrowingLengthPenalty()
    {
        // 3 new words, 2 of them beyond the free 1: the size of the score times 1.5² - 1 is added.
        var filter = new GrowingLengthPenaltyFilter(new(1, 1.5f), [5, 7]);
        Same(With((5, 0.625f), (7, 5.625f)), Apply(filter));
        Same(Scored, Apply(filter, prompt: 6));
    }

    [Fact]
    public void Suppressing_AndForcing()
    {
        const float o = float.NegativeInfinity;
        Same(With((3, o), (4, o)), Apply(new SuppressTokensFilter([3, 4])));
        Same(With((3, o)), Apply(new SuppressAtStartFilter([3]), prompt: 7));
        Same(Scored, Apply(new SuppressAtStartFilter([3])));
        Same(With((3, o)), Apply(new MinNewTokensFilter(4, [3])));
        Same(Scored, Apply(new MinNewTokensFilter(3, [3])));
        Assert.Equal([5], Kept(Apply(new ForcedFirstTokenFilter(5), prompt: 7)));
        Assert.Equal(12, Kept(Apply(new ForcedFirstTokenFilter(5))).Length);
        Assert.Equal([5], Kept(Apply(new ForcedLastTokenFilter(5), most: 4)));
        Assert.Equal(12, Kept(Apply(new ForcedLastTokenFilter(5), most: 5)).Length);
    }

    [Fact]
    public void RemoveNotFinite()
        => Assert.Equal([0, 1e30f, -1e30f, 2], Apply(new RemoveNotFiniteFilter(),
            [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2]));

    [Fact]
    public void TheSettingsMakeTheFilters_InOrder_AndOnlyWhenSamplingTheCuts()
    {
        var greedy = new GenerationOptions { RepeatPenalty = 1.1f, SuppressTokens = [1] };
        Assert.Equal([typeof(RepeatPenaltyFilter), typeof(SuppressTokensFilter)], greedy.MakeFilters().Select(f => f.GetType()));

        var sampled = greedy with
        {
            Temperature = 0.5f, TopH = 0.5f, TopK = 5, TopP = 0.9f, MinP = 0.1f, TypicalP = 0.9f,
            EpsilonCutoff = 0.1f, EtaCutoff = 0.1f, XtcProbability = 0.5f
        };
        Assert.Equal(
            [
                typeof(RepeatPenaltyFilter), typeof(SuppressTokensFilter), typeof(TemperatureFilter), typeof(TopHFilter),
                typeof(TopKFilter), typeof(TopPFilter), typeof(MinPFilter), typeof(TypicalFilter),
                typeof(EpsilonCutoffFilter), typeof(EtaCutoffFilter), typeof(XtcFilter)
            ],
            sampled.MakeFilters().Select(f => f.GetType()));
    }

    [Fact]
    public void SettingsThatMakeNoSense_Throw()
    {
        GenerationOptions[] wrong =
        [
            new() { TopK = 5 }, new() { TopP = 0.9f }, new() { Seed = 1 }, new() { Answers = 2 }, new() { XtcProbability = 0.5f },
            new() { Temperature = -1 }, new() { Temperature = 1, TopK = 0 }, new() { Temperature = 1, TopP = 1.5f },
            new() { Temperature = 1, XtcThreshold = 0.1f }, new() { Temperature = 1, MinTokensToKeep = 2 },
            new() { Temperature = 1, TopK = 1, MinTokensToKeep = 2 }, new() { PenaltyWindow = 5 }, new() { RepeatPenalty = 0 },
            new() { NoRepeatNGramSize = 0 }, new() { MaxNewTokens = 0 }, new() { MaxNewTokens = 2, MaxTotalTokens = 9 },
            new() { MinNewTokens = 1 }, new() { MinNewTokens = 3, MaxNewTokens = 2, EndTokens = [0] },
            new() { MaxTime = TimeSpan.Zero }, new() { LengthPenalty = new(1, 2) }, new() { PromptChunk = 0 },
            new() { ForcedFirstToken = 1, SuppressTokens = [1] }, new() { ForcedLastToken = 1, BannedSequences = [[1]] },
            new() { EndTokens = [-1] }, new() { ForcedFirstToken = 1, ForcedLastToken = 2, MaxNewTokens = 1 }
        ];
        foreach (var options in wrong)
            Assert.ThrowsAny<ArgumentException>(() => options.MakeFilters());
    }
}
