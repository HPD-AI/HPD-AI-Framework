namespace HPD.ML.Text.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

public sealed class TokenizeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-text").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private string Save(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string Save(string name, byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string BertFile => Save("vocab.txt", "[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\ngood\nfilm\n##s\nGood\n");

    private TextTokenizer Bpe()
        // As in GPT-2, a space before a word belongs to it, and is written as Ġ.
        => TextTokenizer.Bpe(
            Save("vocab.json", """{"g":0,"o":1,"d":2,"Ġ":3,"go":4,"Ġg":5,"Ġgo":6,"od":7,"good":8,"<|endoftext|>":9}"""),
            Save("merges.txt", "#version: 0.2\no d\ng o\nĠ go\ngo od\n"));

    private string SentencePieceFile
    {
        get
        {
            // The parts of the file format that matter: (piece, score, type) many times, then the settings.
            static byte[] Field(int number, byte[] bytes) => [(byte)(number << 3 | 2), (byte)bytes.Length, .. bytes];
            static byte[] Piece(string text, float score, byte type)
                => Field(1, [.. Field(1, System.Text.Encoding.UTF8.GetBytes(text)), 2 << 3 | 5, .. BitConverter.GetBytes(score), 3 << 3, type]);
            byte[] trainer = Field(2, [3 << 3, 2]); // BPE
            byte[] normalizer = Field(3, [3 << 3, 1, 4 << 3, 1, 5 << 3, 1]); // a space in front, and spaces as ▁
            return Save("tokenizer.model",
            [
                .. Piece("<unk>", 0, 2), .. Piece("<s>", 0, 3), .. Piece("</s>", 0, 3),
                .. Piece("▁a", -1, 1), .. Piece("▁", -2, 1), .. Piece("a", -3, 1), .. Piece("b", -4, 1), .. Piece("▁ab", -5, 1), .. trainer, .. normalizer
            ]);
        }
    }

    [Fact]
    public void Bert_AddsItsStartAndEnd()
    {
        var tokenizer = TextTokenizer.Bert(BertFile);
        Assert.Equal(9, tokenizer.Count);
        Assert.Equal([2, 5, 6, 7, 3], tokenizer.Read("Good films"));
        Assert.Equal([2, 8, 6, 7, 3], TextTokenizer.Bert(BertFile, lowerCase: false).Read("Good films"));
        Assert.Equal([2, 1, 3], tokenizer.Read("awful"));
        Assert.Equal([2, 3], tokenizer.Read(null));
        foreach (string text in (string[])["good\nfilm", "good\r\nfilm", "good\tfilm", "g\u00F3od film", "go\u0301od film"])
            Assert.Equal([2, 5, 6, 3], tokenizer.Read(text));
    }

    [Fact]
    public void Bpe_JoinsPiecesInTheOrderOfItsFile()
    {
        var tokenizer = Bpe();
        Assert.Equal(10, tokenizer.Count);
        Assert.Equal([8, 6, 7], tokenizer.Read("good good"));
    }

    [Fact]
    public void SentencePiece_ReadsItsFile()
    {
        var tokenizer = TextTokenizer.SentencePiece(SentencePieceFile);
        Assert.Equal(8, tokenizer.Count);
        Assert.Equal([1, 7, 3], tokenizer.Read("ab a"));
    }

    [Fact]
    public void ASavedModel_DoesNotNeedTheFiles()
    {
        TextTokenizer[] all = [TextTokenizer.Bert(BertFile), TextTokenizer.Bert(BertFile, lowerCase: false), Bpe(), TextTokenizer.SentencePiece(SentencePieceFile)];
        Directory.Delete(_folder, recursive: true);
        var data = WordsTests.Texts("Good good films", "ab a", "", null);
        foreach (var tokenizer in all)
        {
            var step = ITransform.Tokenize("Review", tokenizer, "Ids");
            var stream = new MemoryStream();
            new ZipSerializer().Save(new Model(step, new PipelineParameters([])), SaveContent.PipelineTopology, new ZipFormat(), stream);
            stream.Position = 0;
            var loaded = new ZipSerializer().LoadTransform(new ZipFormat(), stream);
            Assert.Equal(tokenizer.Count, Assert.IsType<TokenizeTransform>(loaded).Tokenizer.Count);
            Assert.Equal(WordsTests.Lists(step.Apply(data), "Ids"), WordsTests.Lists(loaded.Apply(data), "Ids"));
        }
    }

    [Fact]
    public void AWrongFile_IsAnError()
    {
        Assert.Contains("not a word list for Bert", Assert.Throws<ArgumentException>(() => TextTokenizer.Bert(Save("a.txt", "good\nfilm\n"))).Message);
        Assert.Contains("not a word list for Bpe", Assert.Throws<ArgumentException>(() => TextTokenizer.Bpe(BertFile, BertFile)).Message);
        Assert.Contains("not a SentencePiece file", Assert.Throws<ArgumentException>(() => TextTokenizer.SentencePiece(BertFile)).Message);
        Assert.Throws<FileNotFoundException>(() => TextTokenizer.Bert(Path.Combine(_folder, "gone.txt")));
    }
}
