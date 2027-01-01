namespace HPD.ML.NeuralNetworks.Tests;

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Generation, caches and loading where they are easiest to get wrong.</summary>
public sealed class GenerationEdgeTests : IDisposable
{
    private static readonly string Gold = Path.Combine(AppContext.BaseDirectory, "Gpt2Gold");

    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-generation-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly int[] Prompt = [3, 1, 4, 1, 5, 9, 2, 6, 5, 3, 5];

    /// <summary>Several words are read after others are already remembered, and then one at a time.</summary>
    [Fact]
    public void APromptReadInSeveralChunks_GivesTheScoresOfTheWholeText()
    {
        var network = new SmallWriter();
        float[] text = [.. Prompt.Select(i => (float)i)];
        var whole = new Step(x => [network.Forward(x[0])]).Run(new Values(text, 1, text.Length))[0].Data.ToArray();
        var reads = new Step(x => [network.Forward(x[0])], training: false);
        var given = new List<float>();
        foreach (var (at, length) in new[] { (0, 4), (4, 4), (8, 1), (9, 2) })
            given.AddRange(reads.Run(new Values(text[at..(at + length)], 1, length))[0].Data);
        for (int i = 0; i < whole.Length; i++)
            Assert.Equal(whole[i], given[i], 1e-4f);
    }

    /// <summary>A search over several texts goes on with the memory of one row in several.</summary>
    [Fact]
    public void ReorderedCaches_WithARowTakenTwiceAndOneLeftOut_GoOnAsReadFresh()
    {
        var network = new SmallWriter();
        var reads = new Step(x => [network.Forward(x[0])], training: false);
        reads.Run(new Values([1, 2, 3, 4, 5, 6, 7, 8, 9], 3, 3));
        reads.ReorderCaches(1, 1, 2);
        float[] after = reads.Run(new Values([10, 11, 0], 3, 1))[0].Data.ToArray();
        reads.ReorderCaches(2, 0, 0);
        float[] later = reads.Run(new Values([1, 2, 3], 3, 1))[0].Data.ToArray();

        float[] Fresh(params float[] texts)
        {
            int length = texts.Length / 3;
            var all = new Step(x => [network.Forward(x[0])], training: false).Run(new Values(texts, 3, length))[0].Data;
            return [.. Enumerable.Range(0, 3).SelectMany(row => all.Skip((row * length + length - 1) * 12).Take(12))];
        }

        var first = Fresh(4, 5, 6, 10, 4, 5, 6, 11, 7, 8, 9, 0);
        var second = Fresh(7, 8, 9, 0, 1, 4, 5, 6, 10, 2, 4, 5, 6, 10, 3);
        for (int i = 0; i < 36; i++)
        {
            Assert.Equal(first[i], after[i], 1e-4f);
            Assert.Equal(second[i], later[i], 1e-4f);
        }
    }

    private sealed class Stops(int at, bool notANumber) : ITokenFilter
    {
        private int _seen;
        public bool Armed = true;

        public void Apply(Span<float> scores, in TokenContext context)
        {
            if (!Armed || ++_seen != at)
                return;
            if (notANumber)
                scores[0] = float.NaN;
            else
                throw new IOException("Says the test.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGenerator_AfterARunThatFailedMidway_WritesAsAFreshOne(bool notANumber)
    {
        var network = new SmallWriter();
        var options = new GenerationOptions { MaxNewTokens = 8, PromptChunk = 4 };
        var expected = new Generator(network, options).Run([3, 1, 4, 1, 5]).ToArray();
        var generator = new Generator(network, options);
        var stops = new Stops(3, notANumber);
        generator.Filters.Add(stops);
        Action run = () => generator.Run([2, 7, 1, 8]).Count();
        if (notANumber)
            Assert.Throws<InvalidOperationException>(run);
        else
            Assert.Throws<IOException>(run);
        stops.Armed = false;
        Assert.Equal(expected, generator.Run([3, 1, 4, 1, 5]));
    }

    [Fact]
    public void OneGenerator_UsedByManyThreads_WritesTheSameWords()
    {
        var network = new SmallWriter();
        var generator = new Generator(network, new() { MaxNewTokens = 8, PromptChunk = 4 });
        int[][] prompts = [.. Enumerable.Range(1, 6).Select(length => Prompt[..length])];
        var alone = prompts.Select(p => string.Join(' ', generator.Run(p))).ToArray();
        Parallel.For(0, 60, i => Assert.Equal(alone[i % 6], string.Join(' ', generator.Run(prompts[i % 6]))));
    }

    /// <summary>A network that remembers, asked about many rows at once by a model: each row is read as if it were the first.</summary>
    [Fact]
    public void AModelThatRemembers_PredictsManyRowsAsEachAlone()
    {
        var random = new Random(1);
        float[][] features = [.. Enumerable.Range(0, 21).Select(_ => Enumerable.Range(0, 4).Select(_ => (float)random.Next(12)).ToArray())];
        InMemoryDataHandle Rows(IEnumerable<float[]> of) => new(
            new Schema([new Column("Features", FieldType.Vector<float>(4)), new Column("Amount", FieldType.Scalar<float>())], default),
            new Dictionary<string, Array> { ["Features"] = of.ToArray(), ["Amount"] = of.Select(f => f[0]).ToArray() });
        var model = ILearner.NeuralNetwork("Amount", () => new RememberingAmount(), options: new() { Epochs = 1, Seed = 1, BatchSize = 8 })
            .Fit(Rows(features));
        float[] alone = [.. features.SelectMany(f => Made.Scores(model.Transform.Apply(Rows([f]))))];
        var together = Made.Scores(model.Transform.Apply(Rows(features)));
        Parallel.For(0, 8, _ =>
        {
            var again = Made.Scores(model.Transform.Apply(Rows(features)));
            Assert.Equal(together, again);
        });
        for (int i = 0; i < alone.Length; i++)
            Assert.Equal(alone[i], together[i], 1e-5f);
    }

    [Theory]
    [InlineData(WeightFormat.Int8, 0.05f)]
    [InlineData(WeightFormat.Int4, 0.6f)]
    public void Gpt2_InASmallForm_GivesScoresNearThoseInFloats(WeightFormat format, float near)
    {
        float[] ids = [5, 1, 9, 33, 2, 60, 7, 7];
        float[] Scores(WeightFormat of)
        {
            var network = Gpt2.FromFolder(Gold, of);
            return new Step(x => [network.Forward(x[0])], training: false).Run(new Values(ids, 1, ids.Length))[0].Data.ToArray();
        }

        var floats = Scores(WeightFormat.Float);
        var small = Scores(format);
        float spread = floats.Max() - floats.Min();
        Assert.All(floats.Zip(small), p => Assert.InRange(MathF.Abs(p.First - p.Second), 0, near * spread / 4));
    }

    // The tensors of a file, rewritten under other names, with more of them.
    private string Rewritten(Func<string, string> rename, params (string Name, int[] Shape, float[] Numbers)[] more)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(Gold, "model.safetensors"));
        int header = (int)BinaryPrimitives.ReadInt64LittleEndian(file);
        var names = JsonNode.Parse(file.AsSpan(8, header))!.AsObject();
        var renamed = new JsonObject();
        foreach (var (name, tensor) in names)
            if (name != "__metadata__")
                renamed[rename(name)] = tensor!.DeepClone();
        var data = new List<byte>(file.AsSpan(8 + header).ToArray());
        foreach (var (name, shape, numbers) in more)
        {
            int start = data.Count;
            foreach (float number in numbers)
                data.AddRange(BitConverter.GetBytes(number));
            renamed[name] = new JsonObject
            {
                ["dtype"] = "F32", ["shape"] = new JsonArray([.. shape.Select(s => (JsonNode)s)]),
                ["data_offsets"] = new JsonArray(start, data.Count)
            };
        }
        byte[] text = Encoding.UTF8.GetBytes(renamed.ToJsonString()), length = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, text.Length);
        string folder = Directory.CreateTempSubdirectory("hpd-gpt2-").FullName;
        File.Copy(Path.Combine(Gold, "config.json"), Path.Combine(folder, "config.json"));
        File.WriteAllBytes(Path.Combine(folder, "model.safetensors"), [.. length, .. text, .. data]);
        return folder;
    }

    private static float[] Scored(string folder)
    {
        var network = Gpt2.FromFolder(folder);
        return new Step(x => [network.Forward(x[0])], training: false).Run(new Values([5, 1, 9], 1, 3))[0].Data.ToArray();
    }

    [Fact]
    public void Gpt2_IsReadWithoutThePrefix_AndWithWhatOlderFilesHold()
    {
        string folder = Rewritten(
            name => name.Replace("transformer.", ""), ("h.0.attn.bias", [1], [1]), ("h.0.attn.masked_bias", [1], [1]));
        Assert.Equal(Scored(Gold), Scored(folder));
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>The word table is also the output. A file with another output of its own is not that network.</summary>
    [Fact]
    public void Gpt2_WithAnOutputOfItsOwn_IsRefused_AndTheSameOneAgainIsNot()
    {
        var table = SafeTensorsFile.Open(Path.Combine(Gold, "model.safetensors")).Read("transformer.wte.weight");
        string same = Rewritten(name => name, ("lm_head.weight", [64, 16], table));
        Assert.Equal(Scored(Gold), Scored(same));
        string other = Rewritten(name => name, ("lm_head.weight", [64, 16], [.. table.Select(n => n + 1)]));
        Assert.Contains("lm_head", Assert.Throws<InvalidDataException>(() => Gpt2.FromFolder(other)).Message);
        Directory.Delete(same, recursive: true);
        Directory.Delete(other, recursive: true);
    }

    [Theory]
    [InlineData(1e-39f)]
    [InlineData(1e-38f)]
    [InlineData(float.Epsilon)]
    public void AVerySmallTemperature_TakesTheLikeliestWords(float temperature)
    {
        var network = new SmallWriter();
        var greedy = new Generator(network, new() { MaxNewTokens = 8 }).Run([3, 1, 4]).ToArray();
        Assert.Equal(greedy, new Generator(network, new() { MaxNewTokens = 8, Temperature = temperature, Seed = 1 }).Run([3, 1, 4]));
    }
}

public sealed partial class RememberingAmount : Module
{
    private readonly Embedding words = new(12, 8);
    private readonly MultiHeadAttention attention = new(heads: 2, causal: true, remember: 8);
    private readonly Dense last = new(1);

    protected override Tensor Compute(Tensor x) => last.Forward(Tensor.Reshape(attention.Forward(words.Forward(x)), x.Shape[0], 32));
}
