namespace HPD.ML.Text.Tests;

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

public sealed class TokenizerTrainerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-train").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    // Few words and letters, so that there are many ties, runs that overlap, and phrases that come back.
    private static string[] Texts(int seed, int count, int words = 30)
    {
        string[] parts =
        [
            "the", "cat", "sat", "on", "a", "mat", "aaaa", "aaa", "banana", "abab", "ababab", "of", "it's", "don't", "café",
            "straße", "中文", "😀", "12345", "7", "2024", "!", "?!", "...", ",", "'s", "x_y", "__init__", "\n", "\n\n", "  ",
            "\t", "The", "HTTP"
        ];
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            var text = new StringBuilder();
            for (var left = random.Next(0, words); left > 0; left--)
                text.Append(parts[random.Next(parts.Length)]).Append(random.Next(4) == 0 ? "" : " ");
            return text.ToString();
        })];
    }

    // The rule of Split.Gpt2 as tiktoken writes it. .NET's regex is right for it below U+FFFF, and the texts with the
    // reference have nothing above that.
    private static readonly Regex Gpt2 = new(@"'(?:[sdmt]|ll|ve|re)| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+");

    private sealed record Reference(List<(int Left, int Right)> Merges, List<int[]> Texts, int Skipped);

    /// <summary>
    /// The plain way: after every merge all pairs are counted again. It shares nothing with the trainer but the rules.
    /// </summary>
    private static Reference Naive(string[] texts, int firstByte, int merges, int phrases)
    {
        var bytes = new List<byte[]?>();
        for (var i = 0; i < firstByte; i++)
            bytes.Add(null);
        for (var i = 0; i < 256; i++)
            bytes.Add([(byte)i]);
        var known = new HashSet<string>(bytes.Skip(firstByte).Select(b => Convert.ToHexString(b!)));
        var learned = new List<(int, int)>();
        var skipped = 0;

        var documents = texts.Select(text => Gpt2.Matches(text)
            .Select(m => Encoding.UTF8.GetBytes(m.Value).Select(b => firstByte + b).ToList()).ToList()).ToList();
        var pieces = documents.SelectMany(d => d).GroupBy(p => string.Join(',', p))
            .Select(g => (Tokens: g.First().ToList(), Count: (long)g.Count())).ToList();

        var units = pieces.Select(p => p.Tokens.ToList()).ToList(); // copies: the texts keep their bytes
        var weights = pieces.Select(p => p.Count).ToArray();
        Run(units, i => weights[i], merges, phrases: false);

        // The second stage: the texts as the tokens of the first.
        var joined = documents.Select(d => d.SelectMany(piece => Apply(piece, learned)).ToList()).ToList();
        var first = learned.Count;
        if (phrases > 0)
            Run(joined, _ => 1, first + phrases, phrases: true);

        return new(learned, [.. joined.Select(t => t.ToArray())], skipped);

        void Run(List<List<int>> units, Func<int, long> weight, int until, bool phrases)
        {
            var refused = new HashSet<(int, int)>();
            while (learned.Count < until)
            {
                var counts = new Dictionary<(int, int), long>();
                for (var u = 0; u < units.Count; u++)
                    for (var i = 0; i + 1 < units[u].Count; i++)
                        counts[(units[u][i], units[u][i + 1])] =
                            counts.GetValueOrDefault((units[u][i], units[u][i + 1])) + weight(u);
                (int, int)? best = null;
                foreach (var (pair, count) in counts)
                    if (!refused.Contains(pair) && (best is not { } b || count > counts[b]
                        || count == counts[b] && pair.CompareTo(b) < 0))
                        best = pair;
                if (best is not { } chosen)
                    return;

                byte[] both = [.. bytes[chosen.Item1]!, .. bytes[chosen.Item2]!];
                var whole = Encoding.UTF8.GetString(both);
                if (known.Contains(Convert.ToHexString(both))
                    || phrases && (char.IsNumber(Encoding.UTF8.GetString(bytes[chosen.Item1]!).LastOrDefault())
                        && char.IsNumber(Encoding.UTF8.GetString(bytes[chosen.Item2]!).FirstOrDefault())
                        || Regex.Count(whole, @"\S+") > 4))
                {
                    if (known.Contains(Convert.ToHexString(both)))
                        skipped++;
                    refused.Add(chosen);
                    continue;
                }

                known.Add(Convert.ToHexString(both));
                bytes.Add(both);
                learned.Add(chosen);
                foreach (var unit in units)
                    Merge(unit, chosen, bytes.Count - 1);
            }
        }

        List<int> Apply(List<int> piece, List<(int, int)> rules)
        {
            // A piece of a document, still in bytes, merged as the counted one was.
            var tokens = piece.ToList();
            for (var i = 0; i < rules.Count; i++)
                Merge(tokens, rules[i], firstByte + 256 + i);
            return tokens;
        }

        static void Merge(List<int> tokens, (int Left, int Right) pair, int result)
        {
            for (var i = 0; i + 1 < tokens.Count; i++)
                if (tokens[i] == pair.Left && tokens[i + 1] == pair.Right)
                {
                    tokens[i] = result;
                    tokens.RemoveAt(i + 1);
                }
        }
    }

    private static (int, int)[] Merges(Tokenizer tokens) => [.. tokens.Bpe!.Merges.ToArray().Select(m => (m.Left, m.Right))];

    private static TokenizerOptions Options(int size, int phrases = 0, int cores = -1) => new()
    {
        Size = size,
        PhraseTokens = phrases,
        Markers = ["<|pad|>", "<|end|>"],
        Split = Split.Gpt2,
        MaxDegreeOfParallelism = cores
    };

    private static void Same(Tokenizer expected, Tokenizer actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Markers, actual.Markers);
        Assert.Equal(Merges(expected), Merges(actual));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(1, 60)]
    [InlineData(2, 150)]
    [InlineData(4, 400)]
    public void TheMergesAreThoseOfCountingEverythingAgain_AndEncodeCutsAsTrainingDid(int seed, int phrases)
    {
        var texts = Texts(seed, 60);
        const int merges = 200;
        var expected = Naive(texts, firstByte: 2, merges, phrases);
        var tokens = Tokenizer.Train(texts, Options(2 + 256 + merges + phrases, phrases));

        Assert.Equal(expected.Merges, Merges(tokens));
        Assert.Equal(2 + 256 + expected.Merges.Count, tokens.Count);
        for (var i = 0; i < texts.Length; i++)
        {
            var ids = tokens.Encode(texts[i]);
            Assert.Equal(expected.Texts[i], ids);
            Assert.Equal(texts[i], tokens.Decode(ids));
        }
    }

    [Fact]
    public void WhenPairsRunOut_TheTokenizerIsSmaller_AndNoTokenIsMadeTwice()
    {
        var texts = Texts(5, 8, words: 8);
        var expected = Naive(texts, firstByte: 2, merges: 100_000, phrases: 0);
        var tokens = Tokenizer.Train(texts, Options(100_000));
        Assert.Equal(expected.Merges, Merges(tokens));
        Assert.True(tokens.Count < 100_000);

        // With phrase tokens every different text ends as one token, unless it has too many words.
        var all = Naive(texts, firstByte: 2, merges: 100_000 - 258 - 10_000, phrases: 10_000);
        var phrased = Tokenizer.Train(texts, Options(100_000, 10_000));
        Assert.Equal(all.Merges, Merges(phrased));
        var bytes = Enumerable.Range(2, phrased.Count - 2).Select(id => Convert.ToHexString(phrased.Bpe!.Bytes(id))).ToList();
        Assert.Equal(bytes.Count, bytes.Distinct().Count());
    }

    [Fact]
    public void APairThatWouldMakeATokenThatIsThere_IsNotMerged()
    {
        // Two ends of line are one piece at the end of a text, and two pieces before a word. The first makes them one token in
        // the first stage; the second must then not make the same bytes again from its two pieces.
        string[] texts = [.. Enumerable.Repeat("a\n\n", 50), .. Enumerable.Repeat("a\n\nb", 40)];
        var expected = Naive(texts, firstByte: 2, merges: 100, phrases: 100);
        Assert.True(expected.Skipped > 0);
        var tokens = Tokenizer.Train(texts, Options(2 + 256 + 200, 100));
        Assert.Equal(expected.Merges, Merges(tokens));
        for (var i = 0; i < texts.Length; i++)
            Assert.Equal(expected.Texts[i], tokens.Encode(texts[i]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void TheSameTexts_GiveTheSameTokenizer_OnAnyNumberOfCores_InAnyOrder_InAnyParts(int phrases)
    {
        // Enough for many batches, which the threads finish in any order.
        var texts = Texts(7, 12_000, words: 200);
        Assert.True(texts.Sum(t => t.Length) > 10 << 18);
        const int size = 2 + 256 + 1_500;
        var one = Tokenizer.Train(texts, Options(size, phrases, cores: 1));
        Assert.Equal(size, one.Count);

        foreach (var cores in (int[])[3, -1])
        {
            var shuffled = texts.ToArray();
            new Random(cores).Shuffle(shuffled);
            var trainer = new TokenizerTrainer(Options(size, phrases, cores));
            trainer.Add(shuffled.Take(11));
            trainer.Add(shuffled.Skip(11));
            Same(one, trainer.Train());
        }
    }

    private sealed class CancelAt(TokenizerStage stage, long done, CancellationTokenSource source) : IProgress<TokenizerProgress>
    {
        public void Report(TokenizerProgress value)
        {
            if (value.Stage == stage && value.Done == done)
                source.Cancel();
        }
    }

    [Theory]
    [InlineData(0, TokenizerStage.Merging, 1)]
    [InlineData(0, TokenizerStage.Merging, 137)]
    [InlineData(200, TokenizerStage.Merging, 250)]
    [InlineData(200, TokenizerStage.Phrases, 1)]
    [InlineData(200, TokenizerStage.Phrases, 113)]
    public void ATrainingThatWasStopped_AndSavedAndLoaded_GoesOnAsIfItHadNotBeen(int phrases, TokenizerStage stage, int at)
    {
        var texts = Texts(11, 300);
        var options = Options(2 + 256 + 300 + phrases, phrases);
        var whole = Tokenizer.Train(texts, options);

        var trainer = new TokenizerTrainer(options);
        trainer.Add(texts);
        using var source = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => trainer.Train(new CancelAt(stage, at, source), source.Token));

        trainer.Save(At("trainer"));
        var loaded = TokenizerTrainer.Load(At("trainer"));
        Assert.Equal(options.Size, loaded.Options.Size);
        var told = new List<TokenizerProgress>();
        Same(whole, loaded.Train(new Told(told)));
        // What was done before the stop is not done again.
        Assert.Equal(at + 1, told.First(p => p.Stage == stage).Done);
        // The one in memory goes on as well.
        Same(whole, trainer.Train());
    }

    private sealed class Told(List<TokenizerProgress> all) : IProgress<TokenizerProgress>
    {
        public void Report(TokenizerProgress value) => all.Add(value);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 100)] // the same first stage, more phrase tokens
    [InlineData(100, 200)]
    [InlineData(200, 50)]
    public void AGrownOrShrunkTokenizer_IsTheOneTrainedForThatSizeAtOnce(int phrases, int phrasesLater)
    {
        var texts = Texts(13, 300);
        const int bytes = 2 + 256;
        var trainer = new TokenizerTrainer(Options(bytes + 150 + phrases, phrases));
        trainer.Add(texts);
        var small = trainer.Train();
        Same(Tokenizer.Train(texts, Options(bytes + 150 + phrases, phrases)), small);
        trainer.Save(At("trainer"));

        foreach (var merges in (int[])[150, 400, 90, 400])
        {
            var expected = Tokenizer.Train(texts, Options(bytes + merges + phrasesLater, phrasesLater));
            var loaded = TokenizerTrainer.Load(At("trainer"), maxDegreeOfParallelism: 2);
            Same(expected, loaded.Train(bytes + merges + phrasesLater, phrasesLater));
            var grown = trainer.Train(bytes + merges + phrasesLater, phrasesLater);
            Same(expected, grown);
            if (phrases == 0 && merges > 150)
                Assert.Equal(Merges(small), Merges(grown).Take(150)); // every number is kept
            trainer.Save(At("trainer"));
        }
    }

    [Fact]
    public void Markers_ComeFirst_AndAreNeverFoundInText()
    {
        var tokens = Tokenizer.Train(Enumerable.Repeat("<|end|> the end <|end|>", 20), Options(400));
        Assert.Equal(0, tokens.Marker("<|pad|>"));
        Assert.Equal(1, tokens.Marker("<|end|>"));
        var ids = tokens.Encode("<|end|>");
        Assert.DoesNotContain(1, ids);
        Assert.Equal("<|end|>", tokens.Decode(ids));
    }

    [Theory]
    [InlineData(Split.Cl100k)]
    [InlineData(Split.O200k)]
    [InlineData(Split.Llama3)]
    public void EverySplit_TrainsAndReadsAnyTextBack(Split split)
    {
        var tokens = Tokenizer.Train(Texts(17, 200), new TokenizerOptions { Size = 700, PhraseTokens = 100, Split = split });
        // Texts it has not seen, also with characters it has not seen.
        foreach (var text in Texts(18, 50).Append("Ωμέγα 𠀀𠀁!? ab\r\n\r\n"))
            Assert.Equal(text, tokens.Decode(tokens.Encode(text)));
    }

    [Fact]
    public void AVeryLongPiece_IsNoTrouble()
    {
        var text = new string('a', 300_000);
        var tokens = Tokenizer.Train([text], Options(1_000));
        var ids = tokens.Encode(text);
        Assert.Equal(text, tokens.Decode(ids));
        // No token is longer than a saved tokenizer can hold.
        Assert.All(Enumerable.Range(2, tokens.Count - 2), id => Assert.InRange(tokens.Bpe!.Bytes(id).Length, 1, 1 << 16));
        Assert.Equal(5, ids.Length); // four of 65536 and the rest, 37856, which is a token of its own or a few
    }

    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void ATrainedTokenizer_IsSavedInAModel(int phrases)
    {
        var texts = Texts(19, 100);
        var tokens = Tokenizer.Train(texts, Options(500 + phrases, phrases));
        var step = ITransform.Tokenize("Text", tokens);
        var stream = new MemoryStream();
        new ZipSerializer().Save(
            new Model(step, new PipelineParameters([]), Contract: null), SaveContent.PipelineTopology, new ZipFormat(), stream);
        stream.Position = 0;
        var loaded = new ZipSerializer().LoadTransform(new ZipFormat(), stream);
        var read = Assert.IsType<TokenizeTransform>(loaded).Tokenizer;
        Same(tokens, read);
        foreach (var text in texts.Concat(Texts(20, 20)))
            Assert.Equal(tokens.Encode(text), read.Encode(text));
        var data = WordsTests.Texts(texts[0], texts[1]);
        var column = ITransform.Tokenize("Review", read);
        Assert.Equal(WordsTests.Lists(ITransform.Tokenize("Review", tokens).Apply(data), "Words"),
            WordsTests.Lists(column.Apply(data), "Words"));
    }

    [Fact]
    public void Counts_AreNot32Bit()
    {
        var pairs = new PairTable();
        pairs.Count(1, 2, 3_000_000_000);
        pairs.Count(1, 2, 3_000_000_000);
        pairs.Count(3, 4, 5_000_000_000);
        pairs.Allocate();
        pairs.Fill(1, 2, 1);
        pairs.Fill(1, 2, 2);
        pairs.Fill(3, 4, 3);
        pairs.Queue();
        Assert.True(pairs.Take(out var left, out _, out var count, out var places));
        Assert.Equal((1, 6_000_000_000L), (left, count));
        Assert.Equal([1, 2], places.ToArray());
    }

    [Fact]
    public void CancellingWhileReading_LeavesATrainerThatCannotBeUsed()
    {
        using var source = new CancellationTokenSource();
        IEnumerable<string> Endless()
        {
            for (var i = 0; ; i++)
            {
                if (i == 100_000)
                    source.Cancel();
                yield return "one two three";
            }
        }

        var trainer = new TokenizerTrainer(Options(500));
        Assert.Throws<OperationCanceledException>(() => trainer.Add(Endless(), cancellationToken: source.Token));
        Assert.Throws<InvalidOperationException>(() => trainer.Train());
        Assert.Throws<InvalidOperationException>(() => trainer.Save(At("trainer")));
        Assert.Throws<OperationCanceledException>(() => Tokenizer.Train(["a"], Options(500), cancellationToken: source.Token));
    }

    [Fact]
    public void WhatGoesWrongWhileReadingTheTexts_ComesOutAsItIs()
    {
        static IEnumerable<string> Broken()
        {
            yield return "one";
            throw new IOException("the disk");
        }

        var trainer = new TokenizerTrainer(Options(500));
        Assert.Equal("the disk", Assert.Throws<IOException>(() => trainer.Add(Broken())).Message);
        Assert.Throws<InvalidOperationException>(() => trainer.Train());
    }

    // What File.ReadLines gives can be read again, unless it is first asked for its lines on another thread than the one
    // that made it: then the copy that the other thread gets closes the file that the original still holds.
    [Theory]
    [InlineData("the file")]
    [InlineData("a query over the file")] // asks for the lines when the first one is wanted
    [InlineData("two files")]             // and for those of the second one later still
    public void WhatFileReadLinesGives_CanBeReadAgain(string what)
    {
        string[] first = Texts(31, 2000, 200), second = Texts(32, 2000, 200);
        File.WriteAllLines(At("first"), first);
        File.WriteAllLines(At("second"), second);

        OnAFullStack(() =>
        {
            var one = File.ReadLines(At("first"));
            var two = File.ReadLines(At("second"));
            var texts = what switch
            {
                "the file" => one,
                "a query over the file" => one.Where(line => line.Length >= 0),
                _ => one.Concat(two)
            };

            var trainer = new TokenizerTrainer(Options(400, 20, cores: 4));
            trainer.Add(texts);
            trainer.Add(texts);
            trainer.Add(two);
        });
    }

    // A parallel loop runs on the thread that starts it until another one joins in, unless that thread has little stack
    // left. Then the loop is put on another thread at once, so what depends on being there first fails every time.
    private static void OnAFullStack(Action action)
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { Deeper(); }
            catch (Exception error) { failed = error; }
        }, 1 << 20);
        thread.Start();
        thread.Join();
        if (failed is not null)
            ExceptionDispatchInfo.Throw(failed);

        void Deeper()
        {
            if (RuntimeHelpers.TryEnsureSufficientExecutionStack())
                Deeper();
            else
                action();
        }
    }

    [Fact]
    public void WhatCannotBeDone_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenizerTrainer(Options(257)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenizerTrainer(Options(300, phrases: 43)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenizerTrainer(Options(300, phrases: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenizerTrainer(Options(int.MaxValue)));
        Assert.Throws<ArgumentException>(() => new TokenizerTrainer(Options(300, cores: 0)));
        Assert.Throws<ArgumentException>(() => new TokenizerTrainer(Options(300) with { Markers = ["a", "a"] }));
        Assert.Throws<ArgumentException>(() => new TokenizerTrainer(Options(300) with { Split = (Split)9 }));

        var trainer = new TokenizerTrainer(Options(300));
        Assert.Throws<InvalidOperationException>(() => trainer.Train());
        trainer.Add(["", null!]);
        Assert.Throws<InvalidOperationException>(() => trainer.Train());
        trainer.Add(["some text"]);
        trainer.Train();
        Assert.Throws<InvalidOperationException>(() => trainer.Add(["more"]));
        Assert.Throws<ArgumentException>(() => trainer.Train(400, 10));
    }

    [Fact]
    public void ADamagedTrainerFile_IsNotLoaded()
    {
        var trainer = new TokenizerTrainer(Options(400, 20));
        trainer.Add(Texts(23, 20));
        trainer.Train();
        trainer.Save(At("trainer"));
        var whole = File.ReadAllBytes(At("trainer"));
        Same(trainer.Train(), TokenizerTrainer.Load(At("trainer")).Train());
        Assert.Equal([At("trainer")], Directory.GetFiles(_folder));

        for (var length = 0; length < whole.Length; length += 1 + length / 8)
            Refused(whole[..length]);
        Refused([.. whole, 0]);
        for (var at = 0; at < whole.Length; at += 1 + whole.Length / 97)
        {
            var changed = whole.ToArray();
            changed[at] ^= 1;
            Refused(changed);
        }

        void Refused(byte[] file)
        {
            File.WriteAllBytes(At("damaged"), file);
            Assert.Throws<InvalidDataException>(() => TokenizerTrainer.Load(At("damaged")));
        }
    }
}
