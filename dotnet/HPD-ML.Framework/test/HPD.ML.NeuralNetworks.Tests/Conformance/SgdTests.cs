namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Sgd on every engine gives the numbers that it gives on the built-in one.</summary>
public class SgdEngineTests
{
    [Theory]
    [InlineData(0f, false, false, false)]
    [InlineData(0.9f, false, false, false)]
    [InlineData(0.9f, true, true, false)]
    [InlineData(0.9f, true, false, true)]
    public void Training_GivesTheNumbersOfTheBuiltInEngine(float momentum, bool nesterov, bool usedRows, bool inParts)
    {
        float[] Train(IEngine engine)
        {
            using var used = Engine.Use(engine);
            var words = new Embedding(20, 6);
            var dense = new Dense(3);
            var sgd = new Sgd(Rate.Cosine(0.1f, warmupSteps: 2, steps: 8), momentum, decay: 0.1f, nesterov) { OnlyUsedRows = usedRows };
            Tensor Network(Tensor ids) => dense.Forward(Reshape(words.Forward(ids), ids.Shape[0], 18));
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0]) - x[1];
                    var loss = Mean(difference * difference);
                    sgd.Update(Gradients.Of(loss), clipTotal: 1, apply: inParts ? x[2] : null, rows: 4);
                    return [loss];
                },
                seed: 3);
            var look = new Step(x => [Network(x[0])], training: false);
            var random = new Random(4);
            var all = new List<float>();
            for (int run = 0; run < 6; run++)
            {
                var ids = new Values([.. Enumerable.Range(0, 12).Select(_ => (float)random.Next(20))], 4, 3);
                var target = new Values(Made.Numbers(random, 12), 4, 3);
                all.Add(learn.Run(ids, target, run % 2 == 1 ? 1f : 0f)[0]);
                all.AddRange(look.Run(ids)[0].Data);
            }
            return [.. all];
        }

        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
            Near.Check(Train(new CpuEngine()), Train(under.Make()), 1e-4f, under.Name);
    }
}
