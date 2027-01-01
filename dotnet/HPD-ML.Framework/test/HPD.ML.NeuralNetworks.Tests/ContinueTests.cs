namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Training that starts from an earlier model.</summary>
public class ContinueTests
{
    private static readonly IDataHandle Photos = Made.Photos(40, 1);
    private static readonly IModel Old = Fits.Photos(new() { Epochs = 1, Seed = 1 }).Fit(Photos);

    private static IReadOnlyDictionary<string, IReadOnlyList<float>> Weights(IModel model) => ((NetworkParameters)model.Parameters).Weights;

    /// <summary>Nothing is trained, so what comes out is what it started from.</summary>
    private static IModel Start(IModel from)
        => ILearner.NeuralNetwork("Kind", () => new PhotoNet(3), 3, train: (_, _) => { }, features: "Photo").Fit(Photos, from: from);

    public static TheoryData<string> Ways => ["as it was fitted", "loaded from a file", "only its transform"];

    [Theory]
    [MemberData(nameof(Ways))]
    public void ItStartsFromTheWeightsAndStates(string way)
    {
        var from = way switch
        {
            "loaded from a file" => Fits.SaveAndLoad(Old),
            "only its transform" => new Model(Old.Transform, new PipelineParameters([]), Contract: null),
            _ => Old
        };
        var started = Start(from);
        Assert.Contains("even.spread", Weights(started).Keys);
        Assert.Equal(Weights(Old), Weights(started));
        Assert.Equal(Made.Bits(Old.Apply(Photos)), Made.Bits(started.Apply(Photos)));
    }

    [Fact]
    public void TheOldModel_DoesNotChange()
    {
        var weights = Weights(Old).ToDictionary(w => w.Key, w => (IReadOnlyList<float>)[.. w.Value]);
        string predicted = Made.Bits(Old.Apply(Photos));

        var next = Fits.Photos(new() { Epochs = 2, Seed = 1 }).Fit(Photos, from: Old);

        Assert.NotEqual(Weights(Old)["output.weights"], Weights(next)["output.weights"]);
        Assert.Equal(weights, Weights(Old));
        Assert.Equal(predicted, Made.Bits(Old.Apply(Photos)));
    }

    [Fact]
    public void TheOptimizer_StartsAgain()
    {
        // The average is 0 and the spread 1, so nothing is scaled.
        var rows = Made.Table(
            ("Features", FieldType.Vector<float>(1), new[] { new[] { 1f }, new[] { -1f } }), ("Amount", FieldType.Scalar<float>(), new[] { 1f, -1f }));
        ILearner Learner(int epochs) => ILearner.NeuralNetwork("Amount", () => new Linear(),
            options: new() { Epochs = epochs, Optimizer = () => new Momentum(0.1f) });
        float Weight(IModel model) => Weights(model)["weights"][0];

        var first = Learner(1).Fit(rows);
        Assert.Equal(0.2f, Weight(first), 1e-5f);                             // the gradient was -2
        Assert.Equal(0.36f, Weight(Learner(1).Fit(rows, from: first)), 1e-5f); // now it is -1.6, and there is no old speed
        Assert.Equal(0.54f, Weight(Learner(2).Fit(rows)), 1e-5f);             // in one go there is
    }

    // ── In a pipeline ─────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APipeline_ContinuesItsNetwork_OnTheSameScaling(bool loaded)
    {
        // The new customers are older, so a new scaling would give the network other numbers for the same age.
        var (old, check) = (Made.Customers(80, 1), Made.Customers(40, 2));
        var recent = Made.Table(
            ("Age", FieldType.Scalar<float>(), Made.Read<float>(old, "Age").Select(a => a + 40).ToArray()),
            ("City", FieldType.Scalar<string>(), Made.Read<string>(old, "City")),
            ("Left", FieldType.Scalar<bool>(), Made.Read<bool>(old, "Left")));
        ILearner Learner(Action<ChurnNet, TrainingData>? train = null) => Fits.Customers(
            ILearner.NeuralNetwork("Left", () => new ChurnNet(8), options: new() { Epochs = 3, Seed = 1 }, train: train));

        var first = Learner().Fit(old);
        string before = Made.Bits(first.Apply(check));
        var from = loaded ? Fits.SaveAndLoad(first) : first;

        // Without any training it is the same model.
        Assert.Equal(before, Made.Bits(Learner((_, _) => { }).Fit(recent, from: from).Apply(check)));

        var next = Learner().Fit(recent, validation: check, from: from);
        Assert.NotEqual(before, Made.Bits(next.Apply(check)));
        Assert.Equal(before, Made.Bits(from.Apply(check)));
        Assert.Equal(Made.Bits(next.Apply(check)), Made.Bits(Fits.SaveAndLoad(next).Apply(check)));
    }

    [Fact]
    public void APipeline_WithAnotherNetwork_IsTold()
    {
        var data = Made.Customers(10, 1);
        ILearner Learner(int size) => Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(size), options: new() { Epochs = 1 }));
        Assert.Contains("'hidden.weights' of", Assert.Throws<InvalidOperationException>(
            () => Learner(9).Fit(data, from: Learner(8).Fit(data))).Message);
    }

    // ── Other models ─────────────────────────────

    [Fact]
    public void AnyOtherModel_IsAnError_ThatNamesTheFirstDifference()
    {
        var amounts = Made.Amounts(10, 1);
        var options = new NetworkOptions { Epochs = 1 };
        var old = ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options).Fit(amounts);
        void Says(string difference, ILearner learner, IDataHandle data, IModel? from = null)
        {
            string message = Assert.Throws<InvalidOperationException>(() => learner.Fit(data, from: from ?? old)).Message;
            Assert.Contains(difference, message);
            Assert.Contains("the model given as 'from:'", message);
            Assert.Contains("Use the same network", message);
        }

        Says("its network is CustomerNet.ChurnNet, and this one is", ILearner.NeuralNetwork("Amount", () => new Linear(), options: options), amounts);
        Says("'hidden.weights' of [3, 8], and now it is 'hidden.weights' of [3, 9]",
            ILearner.NeuralNetwork("Amount", () => new ChurnNet(9), options: options), amounts);

        var wider = Made.Table(("Features", FieldType.Vector<float>(2), new[] { new[] { 1f, 2f } }), ("Amount", FieldType.Scalar<float>(), new[] { 1f }));
        Says("feature 1 was 'Features' with [3], and now it is 'Features' with [2]", ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options), wider);
        Says("feature 1 was 'Features' with [3], and now it is 'Amount' with [1]",
            ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options, features: "Amount"), amounts);

        var yesNo = Made.Table(("Features", FieldType.Vector<float>(3), new[] { new float[3] }), ("Amount", FieldType.Scalar<bool>(), new[] { true }));
        Says("its label was 1 amount(s), and now it is yes/no", ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options), yesNo);

        Says("its label was one of 3 classes, and now it is one of 4 classes",
            ILearner.NeuralNetwork("Kind", () => new PhotoNet(4), 4, options, features: "Photo"), Photos, Old);

        var few = ILearner.NeuralNetwork("Amount", () => new Forgetful(0.1f), options: options).Fit(amounts);
        Says("the settings after the class name Forgetful have other values", ILearner.NeuralNetwork("Amount", () => new Forgetful(0.2f), options: options), amounts, few);

        Says("it is a ComposedTransform, not a neural network", ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options), amounts,
            new Model(new ComposedTransform([]), old.Parameters, Contract: null));
    }
}

/// <summary>Its setting changes no shape.</summary>
internal sealed partial class Forgetful(float rate) : Module
{
    private readonly Dropout forget = new(rate);
    private readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => x | forget | output;
}
