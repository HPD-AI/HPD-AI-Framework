namespace HPD.ML.NeuralNetworks.Tests;

/// <summary>A prompt is read in full chunks and then in pieces whose lengths are powers of two.</summary>
public class PromptPiecesTests
{
    /// <summary>The built-in engine, which notes how many numbers go into each run.</summary>
    private sealed class Noted : IEngine
    {
        private readonly CpuEngine _engine = new();
        public readonly List<int> Runs = [];

        public int Devices => 1;
        public IHeldValue Hold(ElementType type, int length) => _engine.Hold(type, length);
        public ICompiled Compile(Plan plan) => new Compiled(_engine.Compile(plan), Runs);

        private sealed class Compiled(ICompiled compiled, List<int> runs) : ICompiled
        {
            public Graph Graph => compiled.Graph;
            public IPrepared Prepare(Weights frozen) => new Prepared(compiled.Prepare(frozen), runs);
        }

        private sealed class Prepared(IPrepared prepared, List<int> runs) : IPrepared
        {
            public Graph Graph => prepared.Graph;
            public IReadOnlyList<(Tensor Node, string Kernel)> Kernels => prepared.Kernels;
            public Held Hold() => prepared.Hold();
            public void Dispose() => prepared.Dispose();

            public void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs)
            {
                runs.Add(inputs[0].Length);
                prepared.Run(inputs, held, outputs);
            }
        }
    }

    [Theory]
    [InlineData(32, 1, new[] { 1 })]
    [InlineData(32, 16, new[] { 16 })]
    [InlineData(32, 31, new[] { 16, 8, 4, 2, 1 })]
    [InlineData(32, 32, new[] { 32 })]
    [InlineData(32, 45, new[] { 32, 8, 4, 1 })]
    [InlineData(32, 70, new[] { 32, 32, 4, 2 })]
    [InlineData(24, 45, new[] { 24, 16, 4, 1 })]
    [InlineData(1, 3, new[] { 1, 1, 1 })]
    public void APrompt_IsReadInAsManyRunsAsItsPieces(int chunk, int prompt, int[] pieces)
    {
        var noted = new Noted();
        using var used = Engine.Use(noted);
        var generator = new Generator(new Counting(), new() { MaxNewTokens = 3, PromptChunk = chunk, Answers = 2, Temperature = 1, Seed = 1 });
        generator.Complete([.. Enumerable.Range(0, prompt)]);
        // Two rows. Then one run for each new word after the first, which the last run of the prompt gives.
        Assert.Equal([.. pieces.Select(p => 2 * p), 2, 2], noted.Runs);
    }

    [Fact]
    public void EveryLengthOfPrompt_WritesTheWordsThatReadingItOneWordAtATimeDoes()
    {
        var network = new SmallWriter();
        foreach (int length in Enumerable.Range(1, 15))
        {
            int[] prompt = [.. Enumerable.Range(0, length).Select(i => (i * 5 + 3) % 12)];
            var options = new GenerationOptions { MaxNewTokens = 17 - length, Temperature = 0 };
            var one = new Generator(network, options with { PromptChunk = 1 }).Run(prompt).ToArray();
            foreach (int chunk in new[] { 3, 8, 32 })
                Assert.Equal(one, new Generator(network, options with { PromptChunk = chunk }).Run(prompt));
            var sampled = options with { Temperature = 2, Seed = 5 };
            Assert.Equal(
                new Generator(network, sampled with { PromptChunk = 1 }).Run(prompt).ToArray(),
                new Generator(network, sampled).Run(prompt));
        }
    }

    // SmallWriter remembers 16 positions.
    [Theory]
    [InlineData(32, 17)]
    [InlineData(32, 40)]
    [InlineData(64, 100)]
    public void AFirstPieceLongerThanTheNetworkRemembers_NamesThePrompt_AndTheGeneratorGoesOn(int chunk, int length)
    {
        var network = new SmallWriter();
        var generator = new Generator(network, new() { MaxNewTokens = 4, PromptChunk = chunk });
        var expected = generator.Run([3, 1, 4]).ToArray();
        var error = Assert.Throws<ArgumentException>(() => generator.Run([.. Enumerable.Repeat(1, length)]).Count());
        Assert.Contains($"A prompt of {length} words is longer than the 16 positions", error.Message);
        Assert.Equal(expected, generator.Run([3, 1, 4]));
    }

    [Fact]
    public void TheReport_IsThatOfTheLongestPiece_OrOfOneWord()
    {
        var network = new SmallWriter();
        var generator = new Generator(network, new() { PromptChunk = 32 });
        Assert.Equal(generator.Report(8).PeakBytes, generator.Report(15).PeakBytes);
        Assert.True(generator.Report(8).PeakBytes > generator.Report(1).PeakBytes);
    }
}
