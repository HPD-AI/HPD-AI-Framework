namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Attention over a long text is taken apart into blocks of queries. It gives what it gives in one piece.</summary>
public class AttentionBlockTests
{
    private const int Lines = 2, Length = 11, Width = 4;

    private static Values Numbers(int seed, params int[] shape)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, shape.Aggregate(1, (n, s) => n * s)).Select(_ => random.NextSingle() - 0.5f)], shape);
    }

    /// <summary>The result, and the gradients for queries, keys and values.</summary>
    private static (float[][] Given, int Largest) Run(bool causal, bool before, int? atOnce)
    {
        SharesAtOnceHere = atOnce;
        try
        {
            int largest = 0;
            var step = new Step(x =>
            {
                var result = Attend(x[0], x[1], x[2], causal, before ? x[4] : null);
                var loss = Sum(result * x[3]);
                var found = Gradients.Core(loss, new HashSet<Tensor> { x[0], x[1], x[2] });
                Tensor[] outputs = [result, found[x[0]], found[x[1]], found[x[2]]];
                largest = new Graph([.. x], outputs).Steps.Where(s => s.Op == Op.Exp).Max(s => s.Length);
                return outputs;
            }, placement: Placement.OneDevice);
            var queries = before ? Length - 3 : Length;
            var given = step.Run([
                Numbers(1, Lines, queries, Width), Numbers(2, Lines, Length, Width), Numbers(3, Lines, Length, Width),
                Numbers(4, Lines, queries, Width), .. before ? new[] { new Values([3], 1) } : []]);
            return ([.. given.Select(v => v.Data)], largest);
        }
        finally
        {
            SharesAtOnceHere = null;
        }
    }

    /// <summary>
    /// A compiler does one calculation once and keeps its result, so the backward pass must not read what the forward pass
    /// read, and each block waits for the one before it. Without that, all blocks' shares are held at once.
    /// </summary>
    [Fact]
    public void InTheBackwardPass_EveryBlockWaits()
    {
        SharesAtOnceHere = 3 * Lines * Length;
        try
        {
            using var recording = new Recording(training: true);
            var x = new Tensor[] { new(Op.Input, [Lines, Length, Width]), new(Op.Input, [Lines, Length, Width]), new(Op.Input, [Lines, Length, Width]) };
            var loss = Sum(Attend(x[0], x[1], x[2]));
            var found = Gradients.Core(loss, new HashSet<Tensor>(x));
            recording.Complete();
            var graph = new Graph(x, [found[x[0]], found[x[1]], found[x[2]]]);

            // 11 queries, 3 at a time, are 4 blocks.
            Assert.Equal(4, graph.Steps.Count(s => s.Op == Op.Reshape && s.Inputs.Length > 1));
        }
        finally
        {
            SharesAtOnceHere = null;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BlocksGiveWhatOnePieceGives(bool causal, bool before)
    {
        var (whole, _) = Run(causal, before, atOnce: null);
        // Three queries at a time, so that the last block is shorter than the others.
        var (blocks, largest) = Run(causal, before, atOnce: 3 * Lines * Length);

        Assert.Equal(3 * Lines * Length, largest);
        for (int i = 0; i < whole.Length; i++)
            Near.Check(whole[i], blocks[i], 1e-5f, $"output {i}");
    }
}
