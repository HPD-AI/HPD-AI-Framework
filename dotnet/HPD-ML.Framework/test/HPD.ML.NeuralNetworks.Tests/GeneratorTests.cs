namespace HPD.ML.NeuralNetworks.Tests;

/// <summary>Writing with a network: stopping, sampling, several answers and what cannot be done.</summary>
public class GeneratorTests
{
    /// <summary>What a search over several texts does: each row goes on with the memory of another.</summary>
    [Fact]
    public void ReorderedCaches_GoOnWithTheTextOfTheRowTheyTook()
    {
        var network = new SmallWriter();
        float[][] texts = [[1, 2, 3], [4, 5, 6], [7, 8, 9]];
        int[] from = [2, 2, 0];
        float[] next = [10, 11, 0];
        var whole = new Step(x => [network.Forward(x[0])]);
        float[] expected = whole.Run(new Values([.. from.SelectMany((row, i) => texts[row].Append(next[i]))], 3, 4))[0].Data;

        var reads = new Step(x => [network.Forward(x[0])], training: false);
        reads.ReorderCaches(0, 0, 0); // nothing is remembered yet, so there is nothing to move
        reads.Run(new Values([.. texts.SelectMany(t => t)], 3, 3));
        reads.ReorderCaches(from);
        float[] scores = reads.Run(new Values(next, 3, 1))[0].Data;
        for (int row = 0; row < 3; row++)
            for (int word = 0; word < 12; word++)
                Assert.Equal(expected[(row * 4 + 3) * 12 + word], scores[row * 12 + word], 1e-4f);
        Assert.Throws<ArgumentException>(() => reads.ReorderCaches(0, 1));
        Assert.Throws<ArgumentException>(() => reads.ReorderCaches(0, 1, 3));
    }

    // SmallWriter has 12 words and remembers 16 positions. The same weights in every test: seed 0 of the first Step.
    private static readonly int[] Prompt = [3, 1, 4, 1, 5, 9];

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(32)]
    public void Greedy_TakesTheWordsThatReadingTheWholeTextGives(int chunk)
    {
        var network = new SmallWriter();
        var written = new Generator(network, new() { MaxNewTokens = 8, PromptChunk = chunk }).Run(Prompt).ToArray();
        Assert.Equal(8, written.Length);

        // Training mode reads the whole text at once and remembers nothing.
        var whole = new Step(x => [network.Forward(x[0])]);
        float[] text = [.. Prompt.Concat(written).Select(i => (float)i)];
        var scores = whole.Run(new Values(text[..^1], 1, text.Length - 1))[0].Data;
        for (int at = 0; at < written.Length; at++)
        {
            var line = scores.AsSpan((Prompt.Length - 1 + at) * 12, 12).ToArray();
            Assert.Equal(line.Max(), line[written[at]], 1e-4f);
        }
    }

    [Fact]
    public void TheNetworkIsRecordedOnceForEachLengthOfAPiece_AlsoOnLaterRuns()
    {
        var network = new Counting();
        var generator = new Generator(network, new() { MaxNewTokens = 5, PromptChunk = 4 });
        generator.Run([0, 0, 0, 0, 0, 0, 0, 0, 0, 1]).Count();
        generator.Run([0, 0, 0, 0, 1]).Count();
        // Pieces of 4, 2 and 1 words: the words left over of a prompt are no longer read one at a time.
        Assert.Equal(3, network.Recorded);
    }

    [Fact]
    public void TheSameSeed_GivesTheSameAnswer_AndAnotherSeedAnother()
    {
        var options = new GenerationOptions { Temperature = 5, Seed = 7, MaxNewTokens = 10 };
        var network = new SmallWriter();
        var generator = new Generator(network, options);
        var first = generator.Run(Prompt).ToArray();
        Assert.Equal(first, generator.Run(Prompt));
        Assert.Equal(first, new Generator(network, options).Run(Prompt));
        Assert.NotEqual(first, new Generator(network, options with { Seed = 8 }).Run(Prompt));
    }

    [Fact]
    public void Sampling_FollowsTheProbabilities()
    {
        // The next word is x+1 with the highest score 0; x and x+2 score -1; so about 0.52, 0.19 and 0.19.
        var generator = new Generator(new Counting(), new() { Temperature = 1, Answers = 2000, MaxNewTokens = 1 });
        var words = generator.Complete([10]).Select(a => a.Tokens[0]).ToArray();
        double total = Enumerable.Range(0, 100).Sum(w => Math.Exp(-(double)(w - 11) * (w - 11)));
        Assert.InRange(words.Count(w => w == 11) / 2000.0, 1 / total - 0.04, 1 / total + 0.04);
        Assert.InRange(words.Count(w => w == 12) / 2000.0, Math.Exp(-1) / total - 0.03, Math.Exp(-1) / total + 0.03);
    }

    [Fact]
    public void SeveralAnswers_GoEachItsOwnWay_AndEndEachOnItsOwn()
    {
        var generator = new Generator(new Counting(),
            new() { Temperature = 1.5f, Answers = 8, MaxNewTokens = 12, EndTokens = [20] });
        var answers = generator.Complete([15]);
        Assert.Equal(8, answers.Count);
        Assert.True(answers.Select(a => string.Join(' ', a.Tokens)).Distinct().Count() > 1);
        Assert.Contains(answers, a => a.Stopped == StopReason.EndToken);
        foreach (var answer in answers)
        {
            Assert.Equal(answer.Stopped == StopReason.EndToken, answer.Tokens[^1] == 20);
            Assert.DoesNotContain(20, answer.Tokens.SkipLast(1));
            Assert.True(answer.Stopped == StopReason.EndToken || answer.Tokens.Count == 12);
        }

        var streamed = generator.RunAll([15]).ToArray();
        for (int i = 0; i < 8; i++)
            Assert.Equal(answers[i].Tokens, streamed.Where(t => t.Answer == i).Select(t => t.Id));
        Assert.Throws<InvalidOperationException>(() => generator.Run([15]));
    }

    [Fact]
    public void ItStops_AtAnEndToken_AtALength_AndAtATime()
    {
        GeneratedAnswer Write(GenerationOptions options) => new Generator(new Counting(), options).Complete([1, 2, 3])[0];

        var end = Write(new() { EndTokens = [6, 50] });
        Assert.Equal([4, 5, 6], end.Tokens);
        Assert.Equal(StopReason.EndToken, end.Stopped);

        // Too early to end: 6 is ruled out, and the first of the next likeliest is taken.
        Assert.Equal([4, 5, 5, 5], Write(new() { EndTokens = [6], MinNewTokens = 4, MaxNewTokens = 4 }).Tokens);

        var most = Write(new() { MaxNewTokens = 2 });
        Assert.Equal([4, 5], most.Tokens);
        Assert.Equal(StopReason.Length, most.Stopped);
        Assert.Equal([4, 5, 6, 7], Write(new() { MaxTotalTokens = 7 }).Tokens);
        Assert.Equal([4, 5, 9], Write(new() { MaxNewTokens = 3, ForcedLastToken = 9 }).Tokens);
        Assert.Equal([30, 31], Write(new() { MaxNewTokens = 2, ForcedFirstToken = 30 }).Tokens);

        var time = Write(new() { MaxTime = TimeSpan.FromTicks(1) });
        Assert.Equal([4], time.Tokens);
        Assert.Equal(StopReason.Time, time.Stopped);
    }

    [Fact]
    public void Cancelling_Throws()
    {
        var generator = new Generator(new Counting(), new() { MaxNewTokens = 50 });
        using var cancel = new CancellationTokenSource();
        var got = new List<int>();
        Assert.Throws<OperationCanceledException>(() =>
        {
            foreach (int id in generator.Run([1], cancel.Token))
            {
                got.Add(id);
                if (got.Count == 3)
                    cancel.Cancel();
            }
        });
        Assert.Equal([2, 3, 4], got);
        Assert.Equal(50, generator.Run([1]).Count());
    }

    [Fact]
    public void RunsOfOneGenerator_MayBeReadTogether()
    {
        var generator = new Generator(new SmallWriter(), new() { MaxNewTokens = 6 });
        var alone = generator.Run(Prompt).ToArray();
        var other = generator.Run([2, 7]).ToArray();
        var both = generator.Run(Prompt).Zip(generator.Run([2, 7])).ToArray();
        Assert.Equal(alone, both.Select(p => p.First));
        Assert.Equal(other, both.Select(p => p.Second));
    }

    [Fact]
    public void YourOwnFilter_IsUsed()
    {
        var generator = new Generator(new Counting(), new() { MaxNewTokens = 3 });
        generator.Filters.Add(new Even());
        // After 2 the likeliest is 3, so the even words beside it are equal, and the first is taken.
        Assert.Equal([2, 2, 2], generator.Run([1]));
    }

    [Fact]
    public void WhereTheNetworkIsFull_ItStops_AndALongerPromptThrows()
    {
        var network = new SmallWriter();
        var full = new Generator(network).Complete(Prompt)[0];
        // 16 positions are read: 6 of the prompt and 10 new words. An 11th word is picked, but never read.
        Assert.Equal(11, full.Tokens.Count);
        Assert.Equal(StopReason.NetworkFull, full.Stopped);
        Assert.Equal(StopReason.Length, new Generator(network, new() { MaxNewTokens = 11 }).Complete(Prompt)[0].Stopped);
        Assert.Single(new Generator(network).Run([.. Enumerable.Repeat(1, 16)]));

        foreach (int chunk in new[] { 1, 4, 32 })
        {
            var generator = new Generator(network, new() { PromptChunk = chunk });
            var error = Assert.Throws<ArgumentException>(() => generator.Run([.. Enumerable.Repeat(1, 17)]).Count());
            Assert.Contains("remember", error.Message);
        }
        var least = new Generator(network, new() { MinNewTokens = 12, EndTokens = [0] });
        Assert.Contains("MinNewTokens", Assert.Throws<ArgumentException>(() => least.Run(Prompt).Count()).Message);
    }

    [Fact]
    public void WhatCannotBeDone_Throws()
    {
        var network = new Counting();
        Assert.Throws<ArgumentException>(() => new Generator(network).Run([]));
        Assert.Throws<ArgumentException>(() => new Generator(network).Run([-1]));
        Assert.Throws<ArgumentException>(() => new Generator(network, new() { MaxTotalTokens = 3 }).Run([1, 2, 3]));
        Assert.Throws<ArgumentException>(() => new Generator(network, new() { SuppressTokens = [100] }).Run([1]).Count());
        Assert.Throws<InvalidOperationException>(() => new Generator(network, new() { ForcedLastToken = 1 }).Run([1]).Count());
        Assert.Contains("ruled out", Assert.Throws<InvalidOperationException>(
            () => new Generator(network, new() { SuppressTokens = [.. Enumerable.Range(0, 100)] }).Run([1]).Count()).Message);
        Assert.Contains("remembers nothing",
            Assert.Throws<InvalidOperationException>(() => new Generator(new ForgetfulWriter()).Run([1]).Count()).Message);
    }

    private sealed class Even : ITokenFilter
    {
        public void Apply(Span<float> scores, in TokenContext context)
        {
            for (int i = 1; i < scores.Length; i += 2)
                scores[i] = float.NegativeInfinity;
        }
    }
}

// The likeliest next word of x is x+1: 100 words, and the score of each is minus its distance from x+1, squared.
public partial class Counting : Module
{
    public int Recorded { get; private set; }

    protected override Tensor Compute(Tensor x)
    {
        Recorded++;
        var far = Tensor.Reshape(Tensor.Range(100), 1, 1, 100) - Tensor.Reshape(x, x.Shape[0], x.Shape[1], 1) - 1f;
        return -(far * far);
    }
}

public partial class ForgetfulWriter : Module
{
    private readonly Embedding meaning = new(12, 8);
    private readonly MultiHeadAttention attention = new(heads: 2, causal: true);
    private readonly Dense output = new(12);

    protected override Tensor Compute(Tensor x) => x | meaning | attention | output;
}
