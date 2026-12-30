namespace HPD.ML.Text.Tests;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// The numbers in BpeGold/cases.json are those of Hugging Face and tiktoken, written there by BpeGold/make.py.
public class BpeModelTests
{
    private static byte[] Gold(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BpeGold", name));

    private static int[] Encode(BpeModel model, byte[] piece)
    {
        var ids = new List<int> { -7 }; // what is there already is kept
        model.Encode(piece, ids);
        Assert.Equal(-7, ids[0]);
        return [.. ids.Skip(1)];
    }

    private static void SameAsTheirs(BpeModel model, string rule)
    {
        using var cases = JsonDocument.Parse(Gold("cases.json"));
        var gold = cases.RootElement.GetProperty(rule);
        var pieces = gold.GetProperty("pieces").EnumerateArray()
            .Select(entry => (Piece: Encoding.UTF8.GetBytes(entry[0].GetString()!), Ids: entry[1]))
            .Concat(gold.GetProperty("bytes").EnumerateArray()
                .Select(entry => (Piece: entry[0].GetBytesFromBase64(), Ids: entry[1])))
            .ToList();
        Assert.True(pieces.Count > 100);
        Assert.Contains(pieces, entry => entry.Piece.Length >= 100);

        // Twice, so that the second time the short pieces come from the cache.
        for (var round = 0; round < 2; round++)
            foreach (var (piece, expected) in pieces)
            {
                var ids = Encode(model, piece);
                Assert.Equal(expected.EnumerateArray().Select(id => id.GetInt32()), ids);
                Assert.Equal(piece, ids.SelectMany(id => model.Bytes(id).ToArray()));
            }
    }

    private static Dictionary<string, int> TheirMarkers(string rule)
    {
        using var cases = JsonDocument.Parse(Gold("cases.json"));
        return cases.RootElement.GetProperty(rule).GetProperty("markers").EnumerateObject()
            .ToDictionary(marker => marker.Name, marker => marker.Value.GetInt32());
    }

    [Theory]
    [InlineData("gpt2")]
    [InlineData("cl100k")]
    [InlineData("o200k")]
    [InlineData("llama3")]
    public void ATiktokenFile_GivesTheirNumbers(string rule)
        => SameAsTheirs(BpeModel.FromTiktoken(Gold($"{rule}.tiktoken")), rule);

    [Theory]
    [InlineData("gpt2", "gpt2.tokenizer.json", Split.Gpt2)]
    [InlineData("gpt2", "gpt2.v2.tokenizer.json", Split.Gpt2)] // as tokenizers 1.0 writes it
    [InlineData("cl100k", "cl100k.tokenizer.json", Split.Cl100k)]
    [InlineData("o200k", "o200k.tokenizer.json", Split.O200k)]
    [InlineData("llama3", "llama3.tokenizer.json", Split.Llama3)]
    public void ATokenizerJson_GivesTheirNumbers(string rule, string file, Split split)
    {
        var (model, found, markers) = BpeModel.FromHuggingFace(Gold(file));
        Assert.Equal(split, found);
        Assert.Equal(TheirMarkers(rule), markers);
        Assert.All(markers.Values, number => Assert.True(model.Bytes(number).IsEmpty));
        SameAsTheirs(model, rule);
    }

    [Fact]
    public void Gpt2sTwoFiles_GiveTheirNumbers_AndTheMarkers()
    {
        var (model, markers) = BpeModel.FromGpt2(Gold("vocab.json"), Gold("merges.txt"));
        Assert.Equal(TheirMarkers("gpt2"), markers);
        Assert.All(markers.Values, number => Assert.True(model.Bytes(number).IsEmpty));
        SameAsTheirs(model, "gpt2");

        // The same with the ends of lines of Windows.
        var windows = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Gold("merges.txt")).Replace("\n", "\r\n"));
        SameAsTheirs(BpeModel.FromGpt2(Gold("vocab.json"), windows).Model, "gpt2");
    }

    [Fact]
    public void ASavedModel_IsTheSame()
    {
        var model = BpeModel.FromHuggingFace(Gold("gpt2.tokenizer.json")).Model;
        var saved = Saved(model);
        var loaded = BpeModel.Load(new BinaryReader(new MemoryStream(saved)));
        Assert.Equal(model.Count, loaded.Count);
        Assert.Equal(saved, Saved(loaded));
        SameAsTheirs(loaded, "gpt2");
    }

    private static byte[] Saved(BpeModel model)
    {
        var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
            model.Save(writer);
        return stream.ToArray();
    }

    [Fact]
    public void DamagedData_IsRefused_WithoutMuchMemory()
    {
        var saved = Saved(BpeModel.FromTiktoken(Tiktoken("a", "b", "ab")));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var length = 0; length < saved.Length; length++)
            Refused(saved[..length]);
        Refused([9, .. saved[1..]]); // another format
        Refused([1, 0xff, 0xff, 0xff, 0xff, 0x07]); // two thousand million pieces
        Refused([1, 0x80, 0x80, 0x80, 0x02]); // four million pieces, and none there
        Refused([1, 1, 0, 0x80, 0x80, 0x04]); // one very long piece, not there
        Refused([1, 0, 1, 0, 0, 0]); // a merge of pieces that do not exist
        Refused([1, 2, 0, 1, (byte)'a', 0, 1, (byte)'b', 0]); // a number twice
        Refused([1, 1, 0, 1, (byte)'a', 1, 0, 0, 0]); // a merge that does not give the two joined
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 2_000_000);

        // Any byte changed: refused, or read as some other tokenizer, but nothing else.
        for (var i = 0; i < saved.Length; i++)
            foreach (var value in (byte[])[0, 1, 0x7f, 0x80, 0xff])
            {
                byte[] damaged = [.. saved];
                damaged[i] = value;
                try
                {
                    BpeModel.Load(new BinaryReader(new MemoryStream(damaged)));
                }
                catch (InvalidDataException)
                {
                }
            }

        static void Refused(byte[] data)
            => Assert.Throws<InvalidDataException>(() => BpeModel.Load(new BinaryReader(new MemoryStream(data))));
    }

    private static byte[] Tiktoken(params string[] pieces)
        => Encoding.ASCII.GetBytes(string.Concat(
            pieces.Select((piece, i) => $"{Convert.ToBase64String(Encoding.UTF8.GetBytes(piece))} {i}\n")));

    [Fact]
    public void TheEarliestMergeFirst_AndAmongEqualsTheLeftmost()
    {
        var model = BpeModel.FromTiktoken(Tiktoken("a", "b", "aa", "ab"));
        Assert.Equal([2, 0], Encode(model, "aaa"u8.ToArray()));
        Assert.Equal([2, 1], Encode(model, "aab"u8.ToArray()));
        Assert.Equal([.. Enumerable.Repeat(2, 100), 0], Encode(model, Encoding.ASCII.GetBytes(new string('a', 201))));
        Assert.Empty(Encode(model, []));
        Assert.Equal(4, model.Count);
        Assert.True(model.Bytes(-1).IsEmpty);
        Assert.True(model.Bytes(4).IsEmpty);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(150)]
    public void AByteWithoutAPiece_Throws(int length)
    {
        var model = BpeModel.FromTiktoken(Tiktoken("a"));
        var piece = Encoding.ASCII.GetBytes(new string('a', length - 1) + "z");
        Assert.Contains("0x7A", Assert.Throws<ArgumentException>(() => Encode(model, piece)).Message);
    }

    [Fact]
    public void ManyThreads_ManyMorePiecesThanTheCacheHolds()
    {
        var model = BpeModel.FromTiktoken(Tiktoken("0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "12", "123"));
        Parallel.For(0, 300_000, i =>
        {
            var piece = Encoding.ASCII.GetBytes((i % 100_000).ToString());
            Assert.Equal(piece, Encode(model, piece).SelectMany(id => model.Bytes(id).ToArray()));
        });
        Assert.Equal([11, 4], Encode(model, "1234"u8.ToArray()));
    }

    [Theory]
    [InlineData("YQ== 0\nYg== 1\nYWJh 2\n", "not made of two")] // aba needs ab or ba first
    [InlineData("YQ== 0\nYWI= 1\nYg== 2\n", "not made of two")] // b comes after what needs it
    [InlineData("YQ== 0\nYg== 0\n", "two pieces")]
    [InlineData("YQ== 0\nYQ== 1\n", "same bytes")]
    [InlineData("YQ== x\n", "Line 1")]
    [InlineData("?? 0\n", "base64")]
    [InlineData("YQ== 2000000000\n", "Line 1")]
    [InlineData("", "no pieces")]
    public void ABadTiktokenFile_IsRefused(string file, string says)
        => Assert.Contains(says, Assert.Throws<ArgumentException>(
            () => BpeModel.FromTiktoken(Encoding.ASCII.GetBytes(file))).Message);

    [Theory]
    [InlineData("""{"a":0}""", "a b\n", "not in the vocabulary")]
    [InlineData("""{"a":0,"b":1}""", "a b\n", "not in the vocabulary")]
    [InlineData("""{"a":0,"b":1}""", "a b c\n", "two pieces")]
    [InlineData("""{"a":0,"b":0}""", "", "two pieces")]
    [InlineData("""{"a":0,"a":1}""", "", "twice")]
    [InlineData("""{"a b":0}""", "", "stands for no byte")]
    [InlineData("""{"a":"b"}""", "", "vocab.json")]
    [InlineData("[", "", "vocab.json")]
    public void BadGpt2Files_AreRefused(string vocabulary, string merges, string says)
        => Assert.Contains(says, Assert.Throws<ArgumentException>(
            () => BpeModel.FromGpt2(Encoding.UTF8.GetBytes(vocabulary), Encoding.UTF8.GetBytes(merges))).Message);

    [Fact]
    public void APieceWrittenLikeAMarker_ThatMergesGive_IsText()
    {
        var (model, markers) = BpeModel.FromGpt2(
            """{"<":0,"|":1,">":2,"a":3,"<|":4,"a|":5,"a|>":6,"<|a|>":7,"<|b|>":8}"""u8.ToArray(),
            "< |\na |\na| >\n<| a|>\n"u8.ToArray());
        Assert.Equal(["<|b|>"], markers.Keys);
        Assert.Equal([7], Encode(model, "<|a|>"u8.ToArray()));
    }

    public static TheoryData<string, string, string> Changes => new()
    {
        { "normalizer", """{"type":"NFC"}""", "normalizer" },
        { "truncation", """{"max_length":5}""", "truncation" },
        { "padding", "{}", "padding" },
        { "version", "\"3.0\"", "version" },
        { "new_thing", "1", "new_thing" },
        { "post_processor", """{"type":"Other"}""", "post_processor" },
        { "model.type", "\"WordPiece\"", "type BPE" },
        { "model.unk_token", "\"x\"", "" }, // never used: there is a piece for every byte
        { "model.continuing_subword_prefix", "\"##\"", "continuing_subword_prefix" },
        { "model.end_of_word_suffix", "\"</w>\"", "end_of_word_suffix" },
        { "model.continuing_subword_prefix", "\"\"", "" },
        { "model.dropout", "0.1", "dropout" },
        { "model.byte_fallback", "true", "byte_fallback" },
        { "model.ignore_merges", "true", "ignore_merges" },
        { "model.other", "true", "other" },
        { "pre_tokenizer", """{"type":"Whitespace"}""", "Whitespace" },
        { "pre_tokenizer.add_prefix_space", "true", "add_prefix_space" },
        { "pre_tokenizer.use_regex", "false", "use_regex" },
        { "added_tokens.0.special", "false", "not special" },
        { "added_tokens.0.lstrip", "true", "lstrip" },
        { "added_tokens.0.rstrip", "true", "rstrip" },
        { "added_tokens.0.single_word", "true", "single_word" },
        { "added_tokens.0.id", "5", "number" },
        { "post_processor", """{"type":"Sequence","processors":[{"type":"ByteLevel"},{"type":"TemplateProcessing"}]}""", "" }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void WhatWouldChangeTheNumbers_IsRefused(string path, string value, string says)
        => Changed("gpt2.tokenizer.json", path, value, says);

    [Theory]
    [InlineData("pre_tokenizer.pretokenizers.0.behavior", "\"Isolated\"", "behavior")]
    [InlineData("pre_tokenizer.pretokenizers.0.pattern", """{"String":" "}""", "not known")]
    [InlineData("pre_tokenizer.pretokenizers.0.pattern.Regex", "\"\\\\s+\"", "not known")]
    [InlineData("pre_tokenizer.pretokenizers.1.use_regex", "true", "cuts twice")]
    [InlineData("pre_tokenizer.pretokenizers.0.pattern.Regex", // tiktoken's own, which Oniguruma reads otherwise
        """
        "'(?i:[sdmt]|ll|ve|re)|[^\\r\\n\\p{L}\\p{N}]?+\\p{L}++|\\p{N}{1,3}+| ?[^\\s\\p{L}\\p{N}]++[\\r\\n]*+|\\s++$|\\s*[\\r\\n]|\\s+(?!\\S)|\\s"
        """, "digits")]
    public void AnotherCut_IsRefused(string path, string value, string says)
        => Changed("cl100k.tokenizer.json", path, value, says);

    private static void Changed(string file, string path, string value, string says)
    {
        var json = JsonNode.Parse(Gold(file))!;
        var steps = path.Split('.');
        var at = json;
        foreach (var step in steps[..^1])
            at = int.TryParse(step, out var i) ? at[i]! : at[step]!;
        at[steps[^1]] = JsonNode.Parse(value);
        var changed = Encoding.UTF8.GetBytes(json.ToJsonString());

        if (says == "")
            BpeModel.FromHuggingFace(changed);
        else
            Assert.Contains(says, Assert.Throws<ArgumentException>(() => BpeModel.FromHuggingFace(changed)).Message);
    }
}
