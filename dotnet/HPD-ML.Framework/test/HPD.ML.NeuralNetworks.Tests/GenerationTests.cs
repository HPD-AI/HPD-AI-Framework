namespace HPD.ML.NeuralNetworks.Tests;

/// <summary>A text fed bit by bit, as when writing it, against the same text at once.</summary>
public class GenerationTests
{
    private static readonly float[] Text = [.. Enumerable.Range(0, 2 * 6 * 8).Select(i => MathF.Sin(i * 0.7f))];

    // These positions of both rows.
    private static Values Part(int from, int count)
        => new([.. Enumerable.Range(0, 2).SelectMany(row => Text.Skip((row * 6 + from) * 8).Take(count * 8))], 2, count, 8);

    [Fact]
    public void BitByBit_GivesWhatTheWholeTextGives()
    {
        var layer = new MultiHeadAttention(heads: 2, causal: true, remember: 16);
        // Training mode reads the whole text and remembers nothing. It is what every other way must give.
        var whole = new Step(x => [layer.Forward(x[0])]).Run(Part(0, 6))[0].Data;

        var step = new Step(x => [layer.Forward(x[0])], training: false);
        foreach (var round in new[] { 1, 2 })
        {
            // The start at once, then one position at a time.
            var bits = new[] { (0, 3), (3, 1), (4, 1), (5, 1) };
            foreach (var (from, count) in bits)
            {
                var given = step.Run(Part(from, count))[0].Data;
                for (int row = 0; row < 2; row++)
                for (int i = 0; i < count * 8; i++)
                    Assert.Equal(whole[(row * 6 + from) * 8 + i], given[row * count * 8 + i], 1e-5f);
            }
            step.ClearCaches();
        }
    }

    [Fact]
    public void ASmallLanguageModel_WordByWord_GivesWhatItGivesForTheWholeText()
    {
        var model = new SmallWriter();
        Values text = new([3, 1, 4, 1, 5, 9], 1, 6);
        var whole = new Step(x => [model.Forward(x[0])]).Run(text)[0].Data;

        var step = new Step(x => [model.Forward(x[0])], training: false);
        for (int at = 0; at < 6; at++)
        {
            var given = step.Run(new Values([text.Data[at]], 1, 1))[0].Data;
            for (int i = 0; i < 12; i++)
                Assert.Equal(whole[at * 12 + i], given[i], 1e-5f);
        }
    }

    [Fact]
    public void ItSaysWhenItIsFull_AndOnlyACausalOneRemembers()
    {
        var layer = new MultiHeadAttention(heads: 2, causal: true, remember: 4);
        var step = new Step(x => [layer.Forward(x[0])], training: false);
        step.Run(Part(0, 3));
        step.Run(Part(3, 1));
        Assert.Contains("do not fit", Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(Part(4, 1))).Message);
        Assert.Throws<ArgumentException>(() => new Step(x => [layer.Forward(x[0])], training: false).Run(Part(0, 6)));

        var both = new MultiHeadAttention(heads: 2, remember: 4);
        Assert.Throws<InvalidOperationException>(() => new Step(x => [both.Forward(x[0])], training: false).Run(Part(0, 3)));
    }
}

public partial class SmallWriter : Module
{
    private readonly Embedding meaning = new(12, 8);
    private readonly Positions places = new(16);
    private readonly MultiHeadAttention attention = new(heads: 2, causal: true, remember: 16);
    private readonly Dense output = new(12);

    protected override Tensor Compute(Tensor x)
    {
        var y = x | meaning | places;
        return y + (y | attention) | output;
    }
}
