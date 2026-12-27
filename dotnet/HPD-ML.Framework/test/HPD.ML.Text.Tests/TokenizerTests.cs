namespace HPD.ML.Text.Tests;

using System.Text.Json;

/// <summary>Whole texts, from the files to the numbers, against tiktoken's.</summary>
public class TokenizerTests
{
    private static readonly string Gold = Path.Combine(AppContext.BaseDirectory, "BpeGold");

    private sealed record Expected(string[] texts, Dictionary<string, int[][]> numbers);

    private static Expected Answers => JsonSerializer.Deserialize<Expected>(File.ReadAllText(Path.Combine(Gold, "texts.json")))!;

    private static string At(string name) => Path.Combine(Gold, name);

    private static Split Rule(string name) => Enum.Parse<Split>(name, ignoreCase: true);

    [Theory]
    [InlineData("gpt2")]
    [InlineData("cl100k")]
    [InlineData("o200k")]
    [InlineData("llama3")]
    public void WholeTexts_GetTiktokensNumbers_FromEveryFile_AndComeBack(string rule)
    {
        var expected = Answers;
        List<Tokenizer> all = [Tokenizer.Tiktoken(At(rule + ".tiktoken"), Rule(rule)), Tokenizer.HuggingFace(At(rule + ".tokenizer.json"))];
        if (rule == "gpt2")
            all.AddRange([Tokenizer.Gpt2(At("vocab.json"), At("merges.txt")), Tokenizer.HuggingFace(At("gpt2.v2.tokenizer.json"))]);

        foreach (var tokens in all)
            for (int i = 0; i < expected.texts.Length; i++)
            {
                string text = expected.texts[i];
                int[] ids = tokens.Encode(text);
                Assert.Equal(expected.numbers[rule][i], ids);
                Assert.Equal(text, tokens.Decode(ids));
            }
    }

    [Fact]
    public void AFileThatLeavesOutItsType_IsRead_AsGpt2sPublishedOneIs()
    {
        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(At("gpt2.tokenizer.json")))!;
        Assert.True(file["model"]!.AsObject().Remove("type"));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, file.ToJsonString());
            Assert.Equal(Answers.numbers["gpt2"][2], Tokenizer.HuggingFace(path).Encode(Answers.texts[2]));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AWriter_GivesACharacterOnlyWhenItIsWhole()
    {
        var tokens = Tokenizer.Tiktoken(At("cl100k.tiktoken"), Split.Cl100k, new Dictionary<string, int> { ["<|end|>"] = 100_000 });
        const string text = "a \U0001F600 中";
        var writer = tokens.Writer();
        var parts = tokens.Encode(text).Select(writer.Add).ToList();
        Assert.Equal(text, string.Concat(parts) + writer.Finish());
        Assert.All(parts, part => Assert.DoesNotContain('\uFFFD', part));

        Assert.Equal(100_001, tokens.Count);
        Assert.Equal("<|end|>", tokens.Decode([tokens.Marker("<|end|>")]));
        Assert.DoesNotContain(100_000, tokens.Encode("<|end|>"));
        Assert.Contains("There are: <|end|>", Assert.Throws<ArgumentException>(() => tokens.Marker("<|no|>")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => tokens.Decode([99_999]));
    }
}
