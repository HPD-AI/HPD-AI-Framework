namespace HPD.ML.NeuralNetworks.Tests;

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

/// <summary>Published weights: the file format, and GPT-2 against the numbers Hugging Face gives.</summary>
public sealed class LoadingTests : IDisposable
{
    private static readonly string Gold = Path.Combine(AppContext.BaseDirectory, "Gpt2Gold");

    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-weights").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed record Expected(int[] ids, float[] scores, int[] greedy);

    private static Expected Answers => JsonSerializer.Deserialize<Expected>(File.ReadAllText(Path.Combine(Gold, "expected.json")))!;

    [Fact]
    public void Gpt2_GivesTheScoresOfTransformers_AlsoWordByWord()
    {
        var expected = Answers;
        var network = Gpt2.FromFolder(Gold);
        var step = new Step(x => [network.Forward(x[0])], training: false);
        float[] ids = [.. expected.ids.Select(i => (float)i)];

        var whole = step.Run(new Values(ids, 1, ids.Length))[0].Data.ToArray();
        for (int i = 0; i < whole.Length; i++)
            Assert.Equal(expected.scores[i], whole[i], 2e-5f);

        step.ClearCaches();
        for (int at = 0; at < ids.Length; at++)
        {
            var one = step.Run(new Values([ids[at]], 1, 1))[0].Data.ToArray();
            for (int i = 0; i < one.Length; i++)
                Assert.Equal(expected.scores[at * one.Length + i], one[i], 2e-5f);
        }

        // Going on with the most likely word, as transformers does.
        var last = step.Run(new Values([ids[^1]], 1, 1));
        step.ClearCaches();
        var all = step.Run(new Values(ids, 1, ids.Length))[0].Data.ToArray();
        float[] scores = all[^64..];
        foreach (int word in expected.greedy)
        {
            Assert.Equal(word, Array.IndexOf(scores, scores.Max()));
            scores = [.. step.Run(new Values([word], 1, 1))[0].Data];
        }
    }

    [Theory]
    [InlineData(WeightFormat.Int8)]
    [InlineData(WeightFormat.Int4)]
    public void Gpt2_MadeSmallAsItIsRead_IsTheSameAsShrunkAfterwards(WeightFormat format)
    {
        float[] ids = [.. Answers.ids.Select(i => (float)i)];
        float[] Scores(Gpt2 network)
            => new Step(x => [network.Forward(x[0])], training: false).Run(new Values(ids, 1, ids.Length))[0].Data;

        var afterwards = Gpt2.FromFolder(Gold);
        afterwards.Shrink(format);
        var read = Gpt2.FromFolder(Gold, format);

        Assert.Equal(Scores(afterwards), Scores(read));
        Assert.All(read.Numbers().Where(n => n.Name == "table"), n => Assert.Null(n.Stored.Data));
    }

    private string Write(string header, byte[] data)
    {
        string path = Path.Combine(_folder, "w.safetensors");
        byte[] text = Encoding.UTF8.GetBytes(header), length = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, text.Length);
        File.WriteAllBytes(path, [.. length, .. text, .. data]);
        return path;
    }

    [Fact]
    public void ItReads32And16Bits()
    {
        var file = SafeTensorsFile.Open(Write(
            """{"__metadata__":{"format":"pt"},"a":{"dtype":"F32","shape":[2],"data_offsets":[0,8]},"b":{"dtype":"F16","shape":[1],"data_offsets":[8,10]},"c":{"dtype":"BF16","shape":[1],"data_offsets":[10,12]},"d":{"dtype":"I64","shape":[1],"data_offsets":[12,20]}}""",
            [0, 0, 128, 63, 0, 0, 0, 192, 0, 60, 128, 63, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Equal([1, -2], file.Read("a"));
        Assert.Equal([1], file.Read("b"));
        Assert.Equal([1], file.Read("c"));
        Assert.Contains("I64", Assert.Throws<InvalidDataException>(() => file.Read("d")).Message);
    }

    [Theory]
    [InlineData("""{"a":{"dtype":"F32","shape":[2],"data_offsets":[0,800]}}""", "outside the file")]
    [InlineData("""{"a":{"dtype":"F32","shape":[9],"data_offsets":[0,8]}}""", "as many numbers")]
    [InlineData("""{"a":{"dtype":"F32"}}""", "header cannot be read")]
    [InlineData("""{"a":""", "header cannot be read")]
    public void ADamagedFile_IsAnError(string header, string why)
        => Assert.Contains(why, Assert.Throws<InvalidDataException>(() => SafeTensorsFile.Open(Write(header, new byte[8]))).Message);

    [Fact]
    public void ATensorWithNoPlace_IsAnError()
    {
        var file = SafeTensorsFile.Open(Write(
            """{"scale":{"dtype":"F32","shape":[2],"data_offsets":[0,8]},"shift":{"dtype":"F32","shape":[2],"data_offsets":[8,16]},"extra":{"dtype":"F32","shape":[1],"data_offsets":[16,20]}}""",
            new byte[20]));
        Assert.Contains("extra", Assert.Throws<InvalidDataException>(() => new LayerNorm().Load(file, name => new(name))).Message);
        new LayerNorm().Load(file, name => new(name), name => name == "extra");
    }
}
