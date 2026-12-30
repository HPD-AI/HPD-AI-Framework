namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// The built-in engine lays out a weight that stays as it is from one run to the next. That must not change a single bit,
/// and it must be done again when the weight changes.
/// </summary>
public class KeptLayoutTests
{
    private static Values Rows(int rows, int width, int seed)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, rows * width).Select(_ => random.NextSingle() * 2 - 1)], rows, width);
    }

    // Few rows and many, and columns that fill the laid out panels and columns that do not.
    [Theory]
    [InlineData(1, 70, 32)]
    [InlineData(1, 70, 768)]
    [InlineData(3, 300, 100)]
    [InlineData(1, 5, 1001)]
    [InlineData(9, 70, 100)]
    public void LaterRuns_GiveTheBitsOfTheFirst_AlsoAfterTheWeightChanges(int rows, int width, int columns)
    {
        var layer = new Dense(columns);
        var predict = new Step(x => [layer.Forward(x[0])], training: false);
        var x = Rows(rows, width, 1);

        void SameEveryTime()
        {
            // The first run of a new step has nothing laid out.
            var first = new Step(v => [layer.Forward(v[0])], training: false).Run(x)[0].Data;
            for (int run = 0; run < 3; run++)
                Assert.Equal(first, predict.Run(x)[0].Data);
        }

        SameEveryTime();
        var before = predict.Run(x)[0].Data;
        var rule = new Adam(0.1f);
        new Step(v =>
        {
            var loss = Sum(layer.Forward(v[0]));
            rule.Update(Gradients.Of(loss, layer));
            return [loss];
        }).Run(x);
        Assert.NotEqual(before, predict.Run(x)[0].Data);
        SameEveryTime();
    }
}
