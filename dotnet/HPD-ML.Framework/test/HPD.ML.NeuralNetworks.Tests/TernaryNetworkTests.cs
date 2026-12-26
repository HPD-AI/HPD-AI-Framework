namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Ternary inside, float at the ends.</summary>
public sealed partial class TernaryNet(int width) : Module
{
    private readonly Dense first = new(width), last = new(1);
    private readonly LayerNorm evenFirst = new(), evenSecond = new();
    private readonly TernaryDense middle = new(width), another = new(width);

    public override Tensor Forward(Tensor x)
    {
        var h = x | first | evenFirst | Relu | middle | evenSecond | Relu;
        return h | another | Relu | last;
    }
}

/// <summary>A network with ternary weights, from training to a loaded model.</summary>
public class TernaryNetworkTests
{
    private static ILearner Learner(int epochs = 20)
        => ILearner.NeuralNetwork("Amount", () => new TernaryNet(64), options: new() { Epochs = epochs, Seed = 1 });

    private static NetworkTransform Transform(IModel model) => (NetworkTransform)model.Transform;

    private static double Error(IModel model, IDataHandle data)
        => Made.Read<float>(data, "Amount").Zip(Made.Scores(model.Apply(data))).Average(p => (p.First - p.Second) * (double)(p.First - p.Second));

    [Fact]
    public void ItLearns_AndItsModelHoldsTwoBitsForEachTernaryWeight()
    {
        var data = Made.Amounts(512, 1);
        var model = Learner().Fit(data);
        Assert.True(Error(model, Made.Amounts(200, 2)) < 0.15, $"{Error(model, Made.Amounts(200, 2))}");

        var weights = ((NetworkParameters)model.Parameters).Weights;
        var ternary = Assert.IsType<TernaryNumbers>(weights["middle.weights"]);
        Assert.Equal(64 * 64, ternary.Count);
        Assert.Equal(64 * 64 / 4, ternary.Weight.Values.Length);
        Assert.Equal(3, ternary.Distinct().Count());
        Assert.IsNotType<TernaryNumbers>(weights["first.weights"]);
        // The network keeps no floats of them.
        Assert.All(Transform(model).Network.Numbers().Where(n => n.Name is "middle.weights" or "another.weights"), n => Assert.Null(n.Stored.Value));
    }

    [Fact]
    public void ASavedModel_PredictsTheSameBits_AndIsSmaller()
    {
        var data = Made.Amounts(100, 1);
        var model = Learner(2).Fit(data);
        var expected = Made.Bits(model.Apply(data));
        string path = Path.GetTempFileName();
        try
        {
            model.Save(path);
            var loaded = IModel.Load(path);
            Assert.Equal(expected, Made.Bits(loaded.Apply(data)));
            var ternary = Assert.IsType<TernaryNumbers>(((NetworkParameters)loaded.Parameters).Weights["middle.weights"]);
            Assert.Equal((IEnumerable<float>)((NetworkParameters)model.Parameters).Weights["middle.weights"], ternary);
            // 2 x 4096 ternary weights and a few hundred floats; all in float would be above 30,000 bytes.
            Assert.True(new FileInfo(path).Length < 10_000, $"{new FileInfo(path).Length} bytes");
            // And again from the loaded one.
            loaded.Save(path);
            Assert.Equal(expected, Made.Bits(IModel.Load(path).Apply(data)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TrainingCanContinue_FromASavedModel()
    {
        var data = Made.Amounts(256, 1);
        var model = Learner(3).Fit(data);
        var loaded = Fits.SaveAndLoad(model);
        Assert.Equal(Made.Bits(Learner(1).Fit(data, from: model).Apply(data)), Made.Bits(Learner(1).Fit(data, from: loaded).Apply(data)));
    }

    /// <summary>What training computes in floats, the kernels compute from the packed weight, to the same bits.</summary>
    [Theory]
    [InlineData(1, 5, 3)]
    [InlineData(7, 129, 40)]
    [InlineData(33, 300, 17)]
    public void TrainingSeesTheBits_ThatTheModelPredicts(int rows, int inner, int columns)
    {
        var random = new Random(inner);
        float[] x = [.. Made.Numbers(random, rows * inner)], hidden = [.. Made.Numbers(random, inner * columns)];
        var weight = new Weight(format: WeightFormat.Ternary);
        float[] Product(Module module)
        {
            var step = new Step(inputs => [module.Forward(inputs[0])], training: false);
            return step.Run(new Values(x, rows, inner))[0].Data;
        }

        var layer = new TernaryDense(columns);
        var trained = Product(layer);
        var numbers = layer.Numbers().ToDictionary(n => n.Name, n => n.Stored);

        Tensor input = new(Op.Input, [rows, inner]), ternary = new(Op.Weight, [inner, columns]) { Type = ElementType.Ternary };
        var frozen = new Weights();
        frozen.Add(ternary, Ternary.Pack(numbers["weights"].Data!, inner));
        var program = new CpuEngine().Compile(new([input], [ByteMatMul(input, ternary)], [ternary])).Prepare(frozen);
        // The bias is 0 before any training.
        Near(program.Run([x])[0], trained);

        static void Near(float[] expected, float[] actual) => Conformance.Near.Check(expected, actual, 0, "trained and packed");
    }

    /// <summary>The gradients go through both roundings as if they were not there.</summary>
    [Fact]
    public void TheGradients_PassTheRoundings()
    {
        var weight = new Weight(format: WeightFormat.Ternary);
        float[] found = [];
        var step = new Step(inputs =>
        {
            var y = weight.Multiply(inputs[0], 2);
            var loss = Sum(y);
            return [Gradients.Of(loss, inputs[0]), Gradients.Of(loss).ByWeight.Values.Single()];
        });
        var results = step.Run(new Values([1, -127, 3, 0.5f, 0.25f, 0.125f], 2, 3));
        float[] hidden = weight.Data!;
        float scale = hidden.Average(MathF.Abs);
        float[] t = [.. hidden.Select(h => MathF.Round(Math.Clamp(h / scale, -1, 1)))];
        // To x: the sum of a row of the weight times the scale. To the weight: the rounded rows added up.
        for (int i = 0; i < 6; i++)
            Assert.Equal((t[i % 3 * 2] + t[i % 3 * 2 + 1]) * scale, results[0].Data[i], 1e-5f);
        float[] bytes = [1, -127, 3, 127, MathF.Round(0.25f / (0.5f / 127)), MathF.Round(0.125f / (0.5f / 127))];
        float[] steps = [1, 0.5f / 127];
        for (int k = 0; k < 3; k++)
            Assert.Equal(bytes[k] * steps[0] + bytes[3 + k] * steps[1], results[1].Data[k * 2], 1e-4f);
    }

    [Fact]
    public void ATernaryWeight_IsOnlyUsedWithMultiply()
    {
        var weight = new Weight(format: WeightFormat.Ternary);
        var step = new Step(inputs => [MatMul(inputs[0], weight.Of(2, 2))]);
        Assert.Contains("only used with Multiply", Assert.Throws<InvalidOperationException>(() => step.Run(new Values([1, 2], 1, 2))).Message);
    }

    [Fact]
    public void ANetworkSavedByItself_KeepsTheFloats()
    {
        var layer = new TernaryDense(3);
        var step = new Step(inputs => [inputs[0] | layer]);
        var x = new Values([1, 2, 3, 4], 2, 2);
        var expected = step.Run(x)[0].Data;
        string path = Path.GetTempFileName();
        try
        {
            layer.Save(path);
            var loaded = Module.Load<TernaryDense>(path);
            Assert.Equal(expected, new Step(inputs => [inputs[0] | loaded]).Run(x)[0].Data);
            Assert.Equal(layer.Numbers()[0].Stored.Data!, loaded.Numbers()[0].Stored.Data!);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
