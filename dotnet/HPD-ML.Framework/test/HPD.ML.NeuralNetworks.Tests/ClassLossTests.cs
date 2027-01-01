namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>The class loss takes the numbers of the right classes, and makes no 1s and 0s of them.</summary>
public class ClassLossTests
{
    private static readonly float[] Scores = [.. Enumerable.Range(0, 2 * 3 * 5).Select(i => i * 7 % 11 * 0.3f - 1)];
    private static readonly float[] Right = [4, 0, -1, 2, 2, -1];

    // The same from 1s and 0s: the loss of all places with an answer, and its gradient, written out.
    private static (float Loss, float[] Gradient) Expected(float[] scores, float[] right, int classes)
    {
        int answered = right.Count(r => r >= 0);
        double loss = 0;
        var gradient = new float[scores.Length];
        for (int place = 0; place < right.Length; place++)
        {
            if (right[place] < 0)
                continue;
            var line = scores.Skip(place * classes).Take(classes).Select(s => (double)s).ToArray();
            double sum = line.Sum(Math.Exp);
            loss += Math.Log(sum) - line[(int)right[place]];
            for (int c = 0; c < classes; c++)
                gradient[place * classes + c] = (float)((Math.Exp(line[c]) / sum - (c == (int)right[place] ? 1 : 0)) / answered);
        }
        return ((float)(loss / Math.Max(1, answered)), gradient);
    }

    private static Values[] Run(float[] scores, float[] right, int[] shape)
        => new Step(x =>
        {
            var loss = Losses.Classes(x[0], x[1]);
            return [loss, Gradients.Of(loss, x[0])];
        }).Run(new Values(scores, shape), new Values(right, shape[..^1]));

    [Fact]
    public void ItIsTheCrossEntropy_AveragedOverThePlacesWithAnAnswer_AndSoIsItsGradient()
    {
        var (loss, gradient) = Expected(Scores, Right, 5);
        var got = Run(Scores, Right, [2, 3, 5]);
        Assert.Equal(loss, (float)got[0], 1e-5f);
        Assert.Equal([1, 1, 1], got[0].Shape);
        for (int i = 0; i < gradient.Length; i++)
            Assert.Equal(gradient[i], got[1].Data[i], 1e-6f);
    }

    [Fact]
    public void APlaceWithoutAnAnswer_CountsForNothing_AndGetsNoGradient()
    {
        var all = Run(Scores, Right, [2, 3, 5]);
        float[] changed = [.. Scores];
        for (int c = 0; c < 5; c++)
            changed[2 * 5 + c] = 100 * c;
        var other = Run(changed, Right, [2, 3, 5]);
        Assert.Equal((float)all[0], (float)other[0]);
        Assert.Equal(all[1].Data, other[1].Data);
        Assert.All(all[1].Data.Skip(2 * 5).Take(5), g => Assert.Equal(0, g));
    }

    [Fact]
    public void WithNoAnswerAtAll_TheLossIs0()
    {
        var got = Run(Scores, [-1, -1, -1, -1, -1, -1], [2, 3, 5]);
        Assert.Equal(0, (float)got[0]);
        Assert.All(got[1].Data, g => Assert.Equal(0, g));
    }

    [Theory]
    [InlineData(5f)]
    [InlineData(-2f)]
    [InlineData(1.5f)]
    [InlineData(float.NaN)]
    public void ANumberThatIsNoClass_FailsTheRun_AndChangesNothing(float wrong)
    {
        var layer = new Dense(5);
        var step = new Step(x =>
        {
            var loss = Losses.Classes(layer.Forward(x[0]), x[1]);
            new Adam(0.1f).Update(Gradients.Of(loss));
            return [loss];
        });
        var x = new Values([1, 2, 3, 4], 2, 2);
        step.Run(x, new Values([0, 1], 2));
        float[] before = [.. layer.Numbers().SelectMany(n => n.Stored.Data!)];
        Assert.Contains("is not a whole number from 0 to 4",
            Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(x, new Values([0, wrong], 2))).Message);
        Assert.Equal(before, layer.Numbers().SelectMany(n => n.Stored.Data!));
    }

    [Fact]
    public void ClassNumbersAreExact_UpTo16777216()
    {
        Assert.Contains("a float cannot tell apart", Assert.Throws<ArgumentException>(() => new Step(x =>
            [Losses.Classes(Expand(x[0], [1, (1 << 24) + 1]), x[1])]).Run(new Values([0], 1, 1), new Values([0], 1))).Message);
    }

    [Fact]
    public void NothingAsLargeAsTheScoresTimesTheClasses_IsMadeBesideTheGradient()
    {
        // 64 lines of 4096 scores: 1s and 0s for them would be as large as the scores again, and held to the backward pass.
        const int rows = 64, classes = 4096;
        using var recording = new Recording(training: true);
        var scores = new Tensor(Op.Input, [rows, classes]);
        var right = new Tensor(Op.Input, [rows]);
        var loss = Losses.Classes(scores, right);
        var gradient = Gradients.Of(loss, scores);
        var large = new Graph([scores, right], [loss, gradient]).Steps.Where(s => s.Length >= rows * classes && s.Op != Op.Input);
        Assert.Equal([Op.ClassLossBack], large.Select(s => s.Op));
    }

    [Fact]
    public void TheLearner_GivesTheNumberOfTheRightClassOfEveryRow()
    {
        var shapes = new List<string>();
        var rows = Made.Photos(30, 1);
        ILearner.NeuralNetwork("Kind", () => new SmallClasses(), classes: 3, features: "Photo", train: (net, table) =>
        {
            var adam = new Adam();
            var learn = new Step(x =>
            {
                var loss = Losses.Classes(x[0] | net, x[1]);
                adam.Update(Gradients.Of(loss));
                return [loss];
            });
            foreach (var epoch in table.Epochs(1))
                foreach (var batch in epoch.Batches(8))
                {
                    shapes.Add(batch.Target.ToString());
                    Assert.All(batch.Target.Data, c => Assert.Contains(c, new float[] { 0, 1, 2 }));
                    learn.Run(batch["Photo"], batch.Target);
                }
        }).Fit(rows);
        Assert.Equal(["[8]", "[8]", "[8]", "[6]"], shapes);
    }
}

public partial class SmallClasses : Module
{
    private readonly Dense output = new(3);

    protected override Tensor Compute(Tensor x) => output.Forward(Flatten(x));
}
