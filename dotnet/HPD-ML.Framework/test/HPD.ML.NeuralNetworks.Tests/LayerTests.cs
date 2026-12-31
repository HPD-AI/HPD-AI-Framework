namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What each layer gives in training and in prediction.</summary>
public class LayerTests
{
    private static float[] Run(Module layer, Values x, bool training, int seed = 0)
        => new Step(v => [layer.Forward(v[0])], training, seed).Run(x)[0].Data;

    private static void Near(float[] expected, float[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.All(expected.Zip(actual), p => Assert.Equal(p.First, p.Second, 1e-3f));
    }

    [Fact]
    public void Dropout_DropsInTraining_AndKeepsTheAverage()
    {
        var ones = new Values([.. Enumerable.Repeat(1f, 10_000)], 100, 100);
        var trained = Run(new Dropout(0.2f), ones, training: true);
        Assert.Equal([0, 1.25f], trained.Distinct().Order());
        Assert.Equal(0.2, trained.Average(v => v == 0 ? 1.0 : 0), 0.02);

        Assert.Equal(ones.Data, Run(new Dropout(0.2f), ones, training: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Dropout(1));
    }

    [Fact]
    public void BatchNorm_UsesTheBatchInTraining_AndRunningAveragesAfterwards()
    {
        var layer = new BatchNorm();
        var x = new Values([1, 10, 3, 30], 2, 2); // averages 2 and 20, spreads 1 and 100

        Near([-1, -1, 1, 1], Run(layer, x, training: true));
        // The averages moved a tenth of the way: 0.2 and 2, and spreads 1 and 10.9.
        Near([0.8f, 8 / 3.3015f, 2.8f, 28 / 3.3015f], Run(layer, x, training: false));
        // Predicting did not move them.
        Near([0.8f, 8 / 3.3015f, 2.8f, 28 / 3.3015f], Run(layer, x, training: false));
        // A row gives the same without the others.
        Near([0.8f, 8 / 3.3015f], Run(layer, new([1, 10], 1, 2), training: false));
    }

    [Fact]
    public void BatchNorm_LearnsNothingFromASingleNumberPerChannel()
    {
        var layer = new BatchNorm();
        var x = new Values([1, 10, 3, 30], 2, 2);
        Run(layer, x, training: true);
        var before = Run(layer, x, training: false);
        Run(layer, new([500, 500], 1, 2), training: true);
        Assert.Equal(before, Run(layer, x, training: false));
        // One photo has many numbers per channel, so it counts.
        var photos = new BatchNorm();
        Run(photos, new([1, 2, 3, 4], 1, 1, 2, 2), training: true);
        Values photo = new([1, 2, 3, 4], 1, 1, 2, 2);
        Assert.NotEqual(Run(new BatchNorm(), photo, training: false), Run(photos, photo, training: false));
    }

    [Fact]
    public void BatchNorm_OfPhotos_TakesAllPlacesOfAChannelTogether()
        => Near(
            [-1.3416f, -0.4472f, 0.4472f, 1.3416f, 0, 0, 0, 0],
            Run(new BatchNorm(), new([1, 2, 3, 4, 5, 5, 5, 5], 1, 2, 2, 2), training: true));

    [Fact]
    public void BatchNorm_OfOneRow_IsFinite()
        => Assert.Equal([0, 0], Run(new BatchNorm(), new([5, -5], 1, 2), training: true));

    [Fact]
    public void LayerNorm_EvensOutEveryRowAlone()
        => Near([-1, 1, -1, 1], Run(new LayerNorm(), new([1, 3, 10, 30], 2, 2), training: true));

    [Fact]
    public void Conv2D_KeepsTheSize_UnlessStrideIsLarger()
    {
        var photo = new Values(new float[2 * 3 * 6 * 5], 2, 3, 6, 5);
        Values Shape(Module layer) => new Step(x => [layer.Forward(x[0])]).Run(photo)[0];
        Assert.Equal([2, 4, 6, 5], Shape(new Conv2D(4)).Shape);
        Assert.Equal([2, 4, 6, 5], Shape(new Conv2D(4, size: 5)).Shape);
        Assert.Equal([2, 4, 3, 3], Shape(new Conv2D(4, stride: 2)).Shape);
    }

    [Fact]
    public void Conv2D_InGroupsAndSpreadOut_KeepsTheSize_AndIsSavedAndLoaded()
    {
        var photo = new Values([.. Enumerable.Range(0, 2 * 4 * 6 * 5).Select(i => i % 7 * 0.25f - 0.5f)], 2, 4, 6, 5);
        Values Gives(Module layer) => new Step(x => [layer.Forward(x[0])], training: false).Run(photo)[0];
        Assert.Equal([2, 6, 6, 5], Gives(new Conv2D(6, dilation: 2, groups: 2)).Shape);
        Assert.Equal([2, 4, 3, 3], Gives(new Conv2D(4, stride: 2, groups: 4)).Shape);
        foreach (var (layer, message) in new[] { (new Conv2D(4, groups: 3), "divide"), (new Conv2D(3, groups: 2), "divide"), (new Conv2D(4, groups: 0), "at least 1"), (new Conv2D(4, dilation: 0), "at least 1") })
            Assert.Contains(message, Assert.ThrowsAny<Exception>(() => Gives(layer)).ToString());

        var network = new SpreadNet(groups: 4, dilation: 3);
        var before = Gives(network).Data;
        string path = Path.GetTempFileName();
        try
        {
            network.Save(path);
            var loaded = Module.Load<SpreadNet>(path);
            Assert.Equal(before, Gives(loaded).Data);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Along one axis, a convolution is one of images of height 1, rows x channels x 1 x length. Padding goes on both
    /// axes, so here it is added beside the images instead. All of it in front, no place sees what comes later.
    /// </summary>
    [Fact]
    public void Conv_OfImagesOfHeight1_IsOneAlongOneAxis()
    {
        var x = new Values([1, 2, 3, 4, 5], 1, 1, 1, 5);
        float[] Of(int before, int after) => new Step(v =>
            [Conv(Pad(v[0], 3, before, after), Fill(1, 1, 1, 1, 3), dilation: 2)]).Run(x)[0].Data;
        Assert.Equal([4, 6, 9, 6, 8], Of(2, 2)); // the same length
        Assert.Equal([1, 2, 4, 6, 9], Of(4, 0));  // only what came before
    }

    [Fact]
    public void Losses_AreWhatTheyShouldBe()
    {
        float[] Of(Func<Tensor, Tensor, Tensor> loss, Values predicted, Values target)
            => new Step(x => [loss(x[0], x[1])]).Run(predicted, target)[0].Data;

        Near([(MathF.Log(1 + MathF.Exp(-2)) + MathF.Log(1 + MathF.Exp(-1))) / 2], Of(Losses.YesNo, new([2, -1], 2, 1), new([1, 0], 2, 1)));
        Near([(MathF.Log(2) + MathF.Log(4)) / 2],
            Of(Losses.Classes, new([0, 0, -1e9f, MathF.Log(3), 0, -1e9f], 2, 3), new([0, 1], 2)));
        Near([(MathF.Log(2) + MathF.Log(4)) / 2],
            Of(Losses.Probabilities, new([0, 0, -1e9f, MathF.Log(3), 0, -1e9f], 2, 3), new([1, 0, 0, 0, 1, 0], 2, 3)));
        Near([(4 + 1) / 2f], Of(Losses.Amount, new([3, 1], 2, 1), new([1, 2], 2, 1)));
        // Far from right, but neither infinite nor NaN.
        Near([500], Of(Losses.YesNo, new([-1000, 1000], 2, 1), new([1, 1], 2, 1)));
    }

    [Fact]
    public void Embedding_GivesALineOfItsTable()
    {
        var layer = new Embedding(3, 2);
        float[] lines = Run(layer, new([0, 1, 2], 1, 3), training: false);
        Assert.Equal([.. lines[4..], .. lines[..2]], Run(layer, new([2, 0], 2, 1), training: false));
    }
}

/// <summary>A layer whose groups and dilation are settings of the network.</summary>
public partial class SpreadNet(int groups, int dilation) : Module
{
    readonly Conv2D look = new(8, dilation: dilation, groups: groups);
    readonly Conv2D each = new(8, stride: 2, groups: 8);

    protected override Tensor Compute(Tensor x) => x | look | Tensor.Relu | each;
}
