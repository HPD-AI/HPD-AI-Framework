namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Transforms;

/// <summary>Columns, rows and networks that do not fit together. Every error says what is wrong and what to do.</summary>
public class InputTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 1, Seed = 1 };

    private static string Fails(ILearner learner, IDataHandle data, IDataHandle? validation = null)
        => Assert.Throws<InvalidOperationException>(() => learner.Fit(data, validation: validation)).Message;

    private static string Fails(string label, DataType type, Array values, int? classes = null)
        => Fails(
            ILearner.NeuralNetwork(label, () => new Amounts(classes ?? (Feature.IsList(type) ? 2 : 1)), classes, Short),
            Made.Table(("Features", DataType.Float32, new float[values.Length]), (label, type, values)));

    private static string Fails(DataType type, Array features)
        => Fails(
            ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short),
            Made.Table(("Features", type, features), ("Amount", DataType.Float32, new float[features.Length])));

    private static void Says(string message, params string[] parts) => Assert.All(parts, p => Assert.Contains(p, message));

    [Fact]
    public void Labels_ThatCannotBeLearned()
    {
        Says(Fails("L", DataType.Text, new[] { "a" }), "'L' holds text", "ValueToKey");
        Says(Fails("L", DataType.Text, new[] { "a" }, 2), "'L' holds Text", "ValueToKey");
        Says(Fails("L", DataType.Bool, new[] { true }, 2), "'L' holds Bool", "Leave out 'classes'");
        Says(Fails("L", DataType.From(typeof(DateTime)), new DateTime[1]), "'L' holds Timestamp", "Convert");
        Says(Fails("L", DataType.List(DataType.Float32), new[] { new float[2] }), "size of 'L' is not declared", "Vector(DataType.Float32, n)");
        Says(Fails("L", DataType.Vector(DataType.Float64, 2), new[] { new double[2] }), "'L' holds Vector(Float64, 2)", "vector of Float32");
        Says(Fails("L", DataType.Int32, new[] { 0, 1, 2 }, 2), "'L' has class 2 in row 3", "from 0 to 1", "Set 'classes'");
        Says(Fails("L", DataType.Int32, new[] { 0, -1 }, 2), "class -1 in row 2");
        Says(Fails("L", DataType.Float32, new[] { 0, 1.5f }, 2), "'L' is 1.5 in row 2", "a class is a whole number from 0");
        Says(Fails("L", DataType.Float32, new[] { 0, float.NaN }, 2), "'L' is NaN in row 2", "a class is a whole number from 0");
        Says(Fails("L", DataType.Float32, new[] { 0, float.NaN }), "label 'L' has NaN in row 2", "Drop rows");
        Says(Fails("L", DataType.Float32, new float?[] { 1f, null }), "label 'L' holds null in row 2", "a number");
    }

    [Fact]
    public void Labels_OfValidationData_ThatAreOfAnotherKind()
    {
        static IDataHandle Rows(DataType label, Array labels) => Made.Table(
            ("Features", DataType.Float32, new float[labels.Length]), ("L", label, labels));
        ILearner Learner(int outputs) => ILearner.NeuralNetwork("L", () => new Amounts(outputs), options: Short);

        Says(Fails(Learner(1), Rows(DataType.Bool, new[] { true }), Rows(DataType.Float32, new[] { 1f })),
            "holds Float32 in row 1 of the validation data", "a bool");
        Says(Fails(Learner(2), Rows(DataType.Vector(DataType.Float32, 2), new[] { new float[2] }),
            Rows(DataType.List(DataType.Float32), new[] { new float[2], new float[3] })), "3 numbers in row 2", "2 are declared");
    }

    [Fact]
    public void Features_ThatCannotBeRead()
    {
        Says(Fails(DataType.Text, new[] { "a" }), "cannot read 'Features', which holds Text", "OneHotEncode");
        Says(Fails(DataType.Vector(DataType.Int64, 1), new[] { new long[1] }), "holds Vector(Int64, 1)", "Convert");
        Says(Fails(DataType.Float32, new[] { 0, float.NaN }), "'Features' has NaN in row 2", "ReplaceMissing", "DropMissing");
        Says(Fails(DataType.Vector(DataType.Float64, 2), new[] { new double[2], new[] { 0, 1e300 } }), "in row 2", "ReplaceMissing");
        Says(Fails(DataType.Vector(DataType.Float32, 2), new[] { new float[2], new[] { 0, float.PositiveInfinity } }), "in row 2", "ReplaceMissing");
        Says(Fails(DataType.List(DataType.Float32), new[] { new float[2], new float[3] }), "3 numbers in row 2", "made for 2");
        Says(Fails(DataType.Vector(DataType.Float32, 2), new float[]?[] { new float[2], null }), "'Features' holds null in row 2", "ReplaceMissing");
        Says(Fails(DataType.Float32, new float?[] { 1, null }), "'Features' holds null in row 2", "a number");
        Says(Fails(DataType.Vector(DataType.Float32, 2), new[] { new float?[] { 1, 2 }, [1, null] }), "'Features' holds null in row 2");
        Says(Fails(DataType.List(DataType.Float32), new[] { new float?[] { 1, 2 }, [null, 2] }), "'Features' holds null in row 2");
    }

    [Fact]
    public void RowsInSeveralBatches_AreTrainedOnLikeRowsInOne()
    {
        var several = Made.Amounts(5000, 1);
        using var one = Core.Table.From(several.Schema, [several.Gather([.. Enumerable.Range(0, 5000).Select(i => (long)i)])]);
        Assert.Equal((2, 1), (several.Batches.Count, one.Batches.Count));
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short with { BatchSize = 64 });
        var rows = Made.Amounts(20, 2);

        Assert.Equal(Made.Bits(learner.Fit(one).Apply(rows)), Made.Bits(learner.Fit(several).Apply(rows)));
    }

    [Fact]
    public void ReplaceMissing_OnTheSingleColumns_Works()
    {
        var data = Made.Table(
            ("A", DataType.Float32, new[] { 1, float.NaN, 3 }), ("B", DataType.Float32, new[] { 1f, 2, 3 }),
            ("Amount", DataType.Float32, new[] { 1f, 2, 3 }));
        var network = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short);
        Says(Fails(ITransform.Concatenate("Features", "A", "B") | network, data), "'Features' has NaN in row 2 of the training data");
        (ILearner.ReplaceMissing("A") | ITransform.Concatenate("Features", "A", "B") | network).Fit(data);
    }

    [Fact]
    public void DoubleLists_AreReadLikeFloats()
    {
        float[][] numbers = [[1, 2], [3, 5], [4, 1]];
        float[] amounts = [1, 2, 3];
        IDataHandle Data(DataType type, Array features) => Made.Table(("Features", type, features), ("Amount", DataType.Float32, amounts));
        var floats = Data(DataType.Vector(DataType.Float32, 2), numbers);
        double[][] wide = [.. numbers.Select(n => Array.ConvertAll(n, x => (double)x))];
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short);

        string expected = Made.Bits(learner.Fit(floats).Apply(floats));
        foreach (var type in new[] { DataType.Vector(DataType.Float64, 2), DataType.List(DataType.Float64) })
            Assert.Equal(expected, Made.Bits(learner.Fit(Data(type, wide)).Apply(Data(type, wide))));
        Assert.Equal(expected, Made.Bits(learner.Fit(Data(DataType.List(DataType.Float32), numbers)).Apply(floats)));
    }

    [Theory]
    [InlineData("Score", "a number")]
    [InlineData("Score", "a bool")]
    [InlineData("Probability", "a bool")]
    [InlineData("PredictedLabel", "a bool")]
    [InlineData("PredictedLabel", "a class")]
    [InlineData("Probability", null)] // a model for amounts adds no such column
    public void ALabelNamedLikeAnOutput_IsRefusedBeforeTraining(string name, string? holds)
    {
        var data = Made.Table(
            ("Features", DataType.Float32, new float[1]),
            holds switch
            {
                "a bool" => (name, DataType.Bool, new bool[1]),
                "a class" => (name, DataType.Int32, (Array)new int[1]),
                _ => (name, DataType.Float32, new float[1])
            });
        var learner = ILearner.NeuralNetwork(name, () => new Linear(), classes: holds == "a class" ? 2 : null, options: Short);
        if (holds is null)
            learner.GetOutputSchema(data.Schema);
        else
            Says(Assert.Throws<InvalidOperationException>(() => learner.GetOutputSchema(data.Schema)).Message, $"named '{name}'", "Rename the column first");
    }

    [Fact]
    public void ErrorsInValidationRows_SaySo()
    {
        IDataHandle Rows(float feature, float amount) => Made.Table(
            ("Features", DataType.Float32, new[] { 0, feature }), ("Amount", DataType.Float32, new[] { 0, amount }));
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short);
        Says(Fails(learner, Rows(1, 1), Rows(float.NaN, 1)), "'Features' has NaN in row 2 of the validation data");
        Says(Fails(learner, Rows(1, 1), Rows(1, float.NaN)), "'Amount' has NaN in row 2 of the validation data");
    }

    [Fact]
    public void Columns_ThatAreMissing()
    {
        var data = Made.Houses(5, 1);
        Says(Fails(ILearner.NeuralNetwork("Cost", () => new BothNet(), options: Short), data), "no column 'Cost'", "Photo, Facts, Price");
        Says(Fails(ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short), data), "no column 'Features'");
        Says(Fails(ILearner.NeuralNetwork("Price", () => new ChurnNet(2), options: Short, features: ["Photo", "Facts"]), data),
            "takes one column, but was given 2", "Compute(Columns columns)");
        Assert.Contains("Add it to 'features'", Assert.Throws<ArgumentException>(
            () => ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short, features: "Photo").Fit(data)).Message);
        var noFacts = Made.Table(("Photo", DataType.Vector(DataType.Float32, 1, 12, 12), new[] { new float[144] }), ("Price", DataType.Float32, new float[1]));
        Says(Fails(ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short, features: ["Photo", "Facts"]), data, noFacts), "no column 'Facts'");

        var model = ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short, features: ["Photo", "Facts"]).Fit(data);
        Says(Assert.Throws<InvalidOperationException>(() => model.Apply(noFacts)).Message, "no column 'Facts'", "Photo, Price");
    }

    [Fact]
    public void Networks_ThatGiveTheWrongShape()
    {
        var photos = Made.Photos(5, 1);
        Says(Fails(ILearner.NeuralNetwork("Kind", () => new PhotoNet(3), options: Short, features: "Photo"), photos), "add 'classes: 3'", "Dense(1)");
        Says(Fails(ILearner.NeuralNetwork("Kind", () => new PhotoNet(4), 3, Short, features: "Photo"), photos), "must give [1, 3], but it gives [1, 4]", "Dense(3)");
        Says(Fails(ILearner.NeuralNetwork("Kind", () => new Linear(), 3, Short, features: "Photo"), photos), "Flatten");
    }

    [Fact]
    public void Networks_WithMistakesInside()
    {
        var amounts = Made.Amounts(3, 1);
        ILearner Mistake(string what) => ILearner.NeuralNetwork("Amount", () => new Mistaken(what), options: Short);
        Says(Fails(Mistake("a layer created in Forward"), amounts), "[3, 1] that would not be saved", "in a field");
        Says(Fails(Mistake("a layer in a local variable"), amounts), "[3, 1] that would not be saved", "in a field");
        Says(Fails(Mistake("random numbers in a loop"), amounts), "Random cannot be used inside While");
        Says(Fails(Mistake("a state in a loop"), amounts), "State.Set cannot be used inside While");
        Assert.Contains("null", Fails(ILearner.NeuralNetwork<Linear>("Amount", () => null!, options: Short), amounts));
        Says(Fails(ILearner.NeuralNetwork("Amount", () => new NeverUpdates(), options: Short), amounts), "TrainStep of NeverUpdates changes no weight", "trainer.Update");
        Says(Fails(ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short with { Optimizer = () => null! }), amounts), "Optimizer function", "gave null");
        foreach (int size in new[] { 0, -1 })
            Says(Assert.Throws<ArgumentException>(() => ILearner.NeuralNetwork("Amount", () => new ChurnNet(size), options: Short).Fit(amounts)).Message,
                $"[3, {size}]", "at least 1", "Dense(0)");
    }

    [Fact]
    public void Settings_ThatCannotWork()
    {
        ILearner New(NetworkOptions? options = null, int? classes = null, params string[] features)
            => ILearner.NeuralNetwork("L", () => new Linear(), classes, options, features: features);
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { Epochs = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { BatchSize = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { Rate = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { Rate = float.NaN }));
        Assert.Throws<ArgumentNullException>(() => ILearner.NeuralNetwork(null!, () => new Linear()));
        Assert.Throws<ArgumentNullException>(() => ILearner.NeuralNetwork<Linear>("L", null!));
        Assert.Contains("at least two", Assert.Throws<ArgumentException>(() => New(classes: 1)).Message);
        Assert.Contains("twice", Assert.Throws<ArgumentException>(() => New(null, null, "A", "A")).Message);
    }

    [Fact]
    public void Training_ThatBreaksDown()
    {
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short with { Epochs = 50, Optimizer = () => new Plain(1e10f) });
        var events = Fits.Follow(learner);
        // The first updates make the weights huge, and from then on no gradient is finite: none of those updates is applied.
        Says(Fails(learner, Made.Amounts(50, 1)), "Training stopped at step", "10 updates in a row", "lower the Rate");
        Assert.Equal(10, events.Count(e => e.MetricName == "SkippedStep"));
    }

    [Fact]
    public void YourOwnLoop_ThatBreaksDown()
        => Says(
            Fails(ILearner.NeuralNetwork("Amount", () => new Linear(), train: (network, _) => new Step(_ =>
            {
                new Plain(float.NaN).Update(Gradients.Of(Tensor.Sum(network.Forward(Tensor.Constant([1, 1, 1], 1, 3)))));
                return [];
            }).Run()), Made.Amounts(5, 1)),
            "Training broke down: 'weights' holds numbers that are not finite", "Clip");

    [Fact]
    public void NoRowsAtAll()
        => Says(Fails(DataType.Vector(DataType.Float32, 2), Array.Empty<float[]>()), "The training data has no rows", "Check");

    // ── Words ─────────────────────────────

    private static Table Texts(params int[]?[] texts) => Made.Table(
        ("Words", DataType.List(DataType.Int32), texts), ("Happy", DataType.Bool, new bool[texts.Length]));

    [Theory]
    [InlineData(12)]
    [InlineData(-1)]
    public void WordNumbers_OutsideTheTable_AreFoundBeforeTheEngineRuns(int word)
    {
        var good = Texts([1, 2], [3]);
        var bad = Texts([1, 2], [3, word]);
        string[] parts = ["'Words'", $"number {word} in row 2", "table of 12 lines", "Embedding"];
        Says(Fails(Fits.Reviews(Short), bad), parts);
        Says(Fails(Fits.Reviews(Short), good, bad), parts);

        var model = Fits.Reviews(Short).Fit(good);
        Says(Assert.Throws<InvalidOperationException>(() => Made.Scores(model.Apply(Texts([word])))).Message, "'Words'", $"number {word} in row 1");
        Says(Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Words", new[] { 1, word }))).Message, "'Words'", $"number {word}");
    }

    [Fact]
    public void EmptyTexts_AreTexts_AndMissingOnesAreNot()
    {
        var model = Fits.Reviews(Short).Fit(Texts([], [1, 2], []));
        Assert.All(Made.Scores(model.Apply(Texts([], [1]))), s => Assert.True(float.IsFinite(s)));

        Says(Fails(Fits.Reviews(Short), Texts([1], null)), "'Words' holds null in row 2");
        Says(Assert.Throws<InvalidOperationException>(() => Made.Scores(model.Apply(Texts([1], null)))).Message, "'Words' holds null in row 2");
    }

    [Fact]
    public void ATextLongerThanATableOfPlaces_SaysSo()
    {
        int[] text = [.. Enumerable.Repeat(1, 65)]; // ReviewNet has 64 places
        string message = Assert.Throws<ArgumentException>(() => Fits.Reviews(Short).Fit(Texts(text))).Message;
        Says(message, "line 64 of a table that has only 64", "power of two");
    }
}
