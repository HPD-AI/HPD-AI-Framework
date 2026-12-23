namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Columns, rows and networks that do not fit together. Every error says what is wrong and what to do.</summary>
public class InputTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 1, Seed = 1 };

    private static string Fails(ILearner learner, IDataHandle data, IDataHandle? validation = null)
        => Assert.Throws<InvalidOperationException>(() => learner.Fit(data, validation: validation)).Message;

    private static string Fails(string label, FieldType type, Array values, int? classes = null)
        => Fails(
            ILearner.NeuralNetwork(label, () => new Amounts(classes ?? (type.IsVector ? 2 : 1)), classes, Short),
            Made.Table(("Features", FieldType.Scalar<float>(), new float[values.Length]), (label, type, values)));

    private static string Fails(FieldType type, Array features)
        => Fails(
            ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short),
            Made.Table(("Features", type, features), ("Amount", FieldType.Scalar<float>(), new float[features.Length])));

    private static void Says(string message, params string[] parts) => Assert.All(parts, p => Assert.Contains(p, message));

    [Fact]
    public void Labels_ThatCannotBeLearned()
    {
        Says(Fails("L", FieldType.Scalar<string>(), new[] { "a" }), "'L' holds text", "ValueToKey");
        Says(Fails("L", FieldType.Scalar<string>(), new[] { "a" }, 2), "'L' holds String", "ValueToKey");
        Says(Fails("L", FieldType.Scalar<bool>(), new[] { true }, 2), "'L' holds Boolean", "Leave out 'classes'");
        Says(Fails("L", FieldType.Scalar<DateTime>(), new DateTime[1]), "'L' holds DateTime", "Convert");
        Says(Fails("L", new(typeof(float[])), new[] { new float[2] }), "size of 'L' is not declared", "Vector<float>(n)");
        Says(Fails("L", FieldType.Vector<double>(2), new[] { new double[2] }), "'L' holds Double[]", "float[]");
        Says(Fails("L", FieldType.Scalar<int>(), new[] { 0, 1, 2 }, 2), "'L' has class 2 in row 3", "from 0 to 1", "Set 'classes'");
        Says(Fails("L", FieldType.Scalar<int>(), new[] { 0, -1 }, 2), "class -1 in row 2");
        Says(Fails("L", FieldType.Scalar<float>(), new[] { 0, float.NaN }), "label 'L' has NaN in row 2", "Drop rows");
        // The values may be other than the schema says.
        Says(Fails("L", FieldType.Scalar<float>(), new object?[] { 1f, null }), "label 'L' holds null in row 2", "a number");
        Says(Fails("L", FieldType.Scalar<bool>(), new object[] { true, 1f }), "holds a Single in row 2", "a bool");
        Says(Fails("L", FieldType.Vector<float>(2), new[] { new float[2], new float[3] }), "3 numbers in row 2", "2 are declared");
    }

    [Fact]
    public void Features_ThatCannotBeRead()
    {
        Says(Fails(FieldType.Scalar<string>(), new[] { "a" }), "cannot read 'Features', which holds String", "OneHotEncode");
        Says(Fails(FieldType.Vector<double>(1), new[] { new double[1] }), "holds Double[]", "Convert");
        Says(Fails(FieldType.Scalar<float>(), new[] { 0, float.NaN }), "'Features' has NaN in row 2", "MissingValueReplace");
        Says(Fails(FieldType.Vector<float>(2), new[] { new float[2], new[] { 0, float.PositiveInfinity } }), "in row 2", "MissingValueReplace");
        Says(Fails(FieldType.Vector<float>(2), new[] { new float[2], new float[3] }), "3 numbers in row 2", "made for 2");
        Says(Fails(new(typeof(float[])), new[] { new float[2], new float[3] }), "3 numbers in row 2", "made for 2");
        Says(Fails(FieldType.Vector<float>(2), new float[]?[] { new float[2], null }), "'Features' holds null in row 2", "Replace missing values");
        Says(Fails(new(typeof(float?)), new float?[] { 1, null }), "'Features' holds null in row 2", "a number");
    }

    [Fact]
    public void Columns_ThatAreMissing()
    {
        var data = Made.Houses(5, 1);
        Says(Fails(ILearner.NeuralNetwork("Cost", () => new BothNet(), options: Short), data), "no column 'Cost'", "Photo, Facts, Price");
        Says(Fails(ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short), data), "no column 'Features'");
        Says(Fails(ILearner.NeuralNetwork("Price", () => new ChurnNet(2), options: Short, features: ["Photo", "Facts"]), data),
            "takes one column, but was given 2", "Forward(Columns columns)");
        Assert.Contains("Add it to 'features'", Assert.Throws<ArgumentException>(
            () => ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short, features: "Photo").Fit(data)).Message);
        var noFacts = Made.Table(("Photo", FieldType.Vector<float>(1, 12, 12), new[] { new float[144] }), ("Price", FieldType.Scalar<float>(), new float[1]));
        Says(Fails(ILearner.NeuralNetwork("Price", () => new BothNet(), options: Short, features: ["Photo", "Facts"]), data, noFacts), "no column 'Facts'");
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
    }

    [Fact]
    public void Settings_ThatCannotWork()
    {
        ILearner New(NetworkOptions? options = null, int? classes = null, params string[] features)
            => ILearner.NeuralNetwork("L", () => new Linear(), classes, options, features: features);
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { Epochs = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { BatchSize = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { LearningRate = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => New(new() { LearningRate = float.NaN }));
        Assert.Contains("at least two", Assert.Throws<ArgumentException>(() => New(classes: 1)).Message);
        Assert.Contains("twice", Assert.Throws<ArgumentException>(() => New(null, null, "A", "A")).Message);
    }

    [Fact]
    public void Training_ThatBreaksDown()
        => Says(Fails(ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short with { Epochs = 50, Optimizer = () => new Plain(1e10f) }), Made.Amounts(50, 1)),
            "Training broke down", "lower LearningRate");

    [Fact]
    public void NoRowsAtAll()
        => Says(Fails(FieldType.Vector<float>(2), Array.Empty<float[]>()), "The training data has no rows", "Check");

    // ── Words ─────────────────────────────

    private static InMemoryDataHandle Texts(params int[]?[] texts) => Made.Table(
        ("Words", new(typeof(int[])), texts), ("Happy", FieldType.Scalar<bool>(), new bool[texts.Length]));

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
