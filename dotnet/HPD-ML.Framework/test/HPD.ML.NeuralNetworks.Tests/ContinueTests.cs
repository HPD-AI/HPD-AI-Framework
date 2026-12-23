namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Training that starts from an earlier model.</summary>
public class ContinueTests
{
    private static readonly IDataHandle Photos = Made.Photos(40, 1);
    private static readonly IModel Old = Fits.Photos(new() { Epochs = 1, Seed = 1 }).Fit(Photos);

    private static IReadOnlyDictionary<string, float[]> Weights(IModel model) => ((NetworkParameters)model.Parameters).Weights;

    /// <summary>Nothing is trained, so what comes out is what it started from.</summary>
    private static IModel Start(IModel from)
        => ILearner.NeuralNetwork("Kind", () => new PhotoNet(3), 3, train: (_, _) => { }, features: "Photo").Fit(Photos, null, from);

    public static TheoryData<string> Ways => ["as it was fitted", "loaded from a file", "only its transform"];

    [Theory]
    [MemberData(nameof(Ways))]
    public void ItStartsFromTheWeightsAndStates(string way)
    {
        var from = way switch
        {
            "loaded from a file" => Fits.SaveAndLoad(Old),
            "only its transform" => new Model(Old.Transform, new PipelineParameters([])),
            _ => Old
        };
        var started = Start(from);
        Assert.Contains("even.spread", Weights(started).Keys);
        Assert.Equal(Weights(Old), Weights(started));
        Assert.Equal(Made.Bits(Old.Transform.Apply(Photos)), Made.Bits(started.Transform.Apply(Photos)));
    }

    [Fact]
    public void TheOldModel_DoesNotChange()
    {
        var weights = Weights(Old).ToDictionary(w => w.Key, w => w.Value.ToArray());
        string predicted = Made.Bits(Old.Transform.Apply(Photos));

        var next = Fits.Photos(new() { Epochs = 2, Seed = 1 }).Fit(Photos, null, Old);

        Assert.NotEqual(Weights(Old)["output.weights"], Weights(next)["output.weights"]);
        Assert.Equal(weights, Weights(Old));
        Assert.Equal(predicted, Made.Bits(Old.Transform.Apply(Photos)));
    }

    [Fact]
    public void TheOptimizer_StartsAgain()
    {
        var row = Made.Table(("Features", FieldType.Vector<float>(1), new[] { new[] { 1f } }), ("Amount", FieldType.Scalar<float>(), new[] { 0.5f }));
        ILearner Learner(int epochs) => ILearner.NeuralNetwork("Amount", () => new Linear(),
            options: new() { Epochs = epochs, Optimizer = () => new Momentum(0.1f) });
        float Weight(IModel model) => Weights(model)["weights"][0];

        var first = Learner(1).Fit(row);
        Assert.Equal(0.1f, Weight(first), 1e-5f);                            // the gradient was -1
        Assert.Equal(0.18f, Weight(Learner(1).Fit(row, null, first)), 1e-5f); // now it is -0.8, and there is no old speed
        Assert.Equal(0.27f, Weight(Learner(2).Fit(row)), 1e-5f);             // in one go there is
    }

    [Fact]
    public void AnyOtherModel_IsAnError_ThatNamesTheFirstDifference()
    {
        var amounts = Made.Amounts(10, 1);
        var options = new NetworkOptions { Epochs = 1 };
        var old = ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options).Fit(amounts);
        void Says(string difference, ILearner learner, IDataHandle data, IModel? from = null)
        {
            string message = Assert.Throws<InvalidOperationException>(() => learner.Fit(data, null, from ?? old)).Message;
            Assert.Contains(difference, message);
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

        var few = ILearner.NeuralNetwork("Amount", () => new Forgetful(0.1f), options: options).Fit(amounts);
        Says("the settings after the class name Forgetful have other values", ILearner.NeuralNetwork("Amount", () => new Forgetful(0.2f), options: options), amounts, few);

        Says("it is a ComposedTransform, not a neural network", ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), options: options), amounts,
            new Model(new ComposedTransform([]), old.Parameters));
    }
}

/// <summary>Its setting changes no shape.</summary>
internal sealed partial class Forgetful(float rate) : Module
{
    private readonly Dropout forget = new(rate);
    private readonly Dense output = new(1);

    public override Tensor Forward(Tensor x) => x | forget | output;
}
