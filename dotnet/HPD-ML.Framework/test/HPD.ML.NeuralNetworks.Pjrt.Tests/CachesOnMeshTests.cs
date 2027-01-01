namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using HPD.ML.Serialization.Zip;

/// <summary>
/// Predicting and writing text on several devices: the same placement as in training, caches spread as what is written
/// into them, and the numbers of one device. Cases on 4 devices need them, and are passed over with fewer.
/// </summary>
public sealed class CachesOnMeshTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-caches-mesh-").FullName;
    private readonly PjrtEngine _engine = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private const int Words = 50, Length = 32, Width = 128, Heads = 4, Layers = 2;

    private static Gpt2 NewGpt2() => new(Words, Length, Width, Layers, Heads);

    private IEnumerable<int> Counts => new[] { 2, 4 }.Where(n => n <= _engine.Devices);

    /// <summary>
    /// The placement of a training run: heads and the two layers after them split, the table kept in pieces in the
    /// computer's memory, and the blocks computed again. On 4 devices, 2 share the rows.
    /// </summary>
    private static PlacementMap Split(Gpt2 network, int devices, bool recompute = true)
    {
        if (devices == 1)
            return Placement.OneDevice;
        int sharing = devices == 4 ? 2 : 1;
        var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
        return Placement.For<Gpt2>(mesh, (p, net) =>
        {
            p.Rows(data);
            foreach (var block in net.Blocks)
            {
                p.Split(block.Attention, Shard.Heads, model);
                p.Split(block.Wide, Shard.Outputs, model);
                p.Split(block.Back, Shard.Inputs, model);
                if (recompute)
                    p.Recompute(block);
            }
            p.Weights(net.Table).Store(data, Memory.Host);
        }).Of(network);
    }

    private static Values Ids(int rows, int length, params int[] ids)
        => new([.. ids.Select(i => (float)i)], rows, length);

    private static Step Predicting(Module network, PlacementMap on)
        => new(x => [network.Forward(x[0])], training: false, placement: on);

    /// <summary>The scores of a prompt read at once, then one word at a time, and again after clearing.</summary>
    private static List<float> Read(Step step, int rows)
    {
        var all = new List<float>();
        for (int text = 0; text < 2; text++)
        {
            var random = new Random(5);
            Values Next(int length)
                => new([.. Enumerable.Range(0, rows * length).Select(_ => (float)random.Next(Words))], rows, length);
            all.AddRange(step.Run(Next(5))[0].Data);
            for (int i = 0; i < 4; i++)
                all.AddRange(step.Run(Next(1))[0].Data);
            step.ClearCaches();
        }
        return all;
    }

    [PjrtFact]
    public void TextReadBitByBit_GivesTheScoresOfOneDevice_AndEachDeviceHoldsItsPartOfTheCaches()
    {
        using var used = Engine.Use(_engine);
        foreach (int rows in new[] { 1, 4 })
        {
            var network = NewGpt2();
            var expected = Read(Predicting(network, Placement.OneDevice), rows);
            var one = Predicting(network, Placement.OneDevice).Report(Ids(rows, 1, new int[rows]));
            // Keys and values of each block, the positions each has read, and those of the positions.
            Assert.Equal((2L * rows * Width * Length + 1) * Layers * 4 + 4, one.CacheBytes);
            foreach (int devices in Counts)
            {
                var step = Predicting(network, Split(network, devices));
                Near.Check([.. expected], [.. Read(step, rows)], 1e-4f, $"{devices} devices, {rows} rows");

                var report = step.Report(Ids(rows, 1, new int[rows]));
                int sharing = devices == 4 && rows > 1 ? 2 : 1, splitting = devices == 4 ? 2 : devices;
                // Keys and values, of each block.
                var keys = report.Numbers.Where(n => n.Name.StartsWith("blocks[", StringComparison.Ordinal) && n.Shape.Count == 4).ToArray();
                Assert.Equal(2 * Layers, keys.Length);
                Assert.All(keys, n => Assert.Equal([rows / sharing, Heads / splitting, Length, Width / Heads], n.Kept));
                Assert.Contains("caches of them", report.ToString());
                Assert.True(report.CacheBytes < one.CacheBytes);
                // Nothing of a cache moves for a word.
                Assert.True(report.MovedBytes < report.CacheBytes, report.ToString());
                // Each device holds its part, and no whole cache beside it, also after other shapes have run.
                step.Run(Ids(rows, 3, new int[rows * 3]));
                step.Run(Ids(rows, 1, new int[rows]));
                int held = step.CacheValues.Cast<PjrtHeld>().Where(c => c.Length > 1).Sum(c => c.Kept.Take(devices).Max());
                // But for the counts of what was read, one number each.
                Assert.Equal(report.CacheBytes / 4 - (Layers + 1), held);
                // Nothing is learned, so nothing is computed again.
                Assert.Empty(report.Recomputed);
                Assert.Contains(report.Notes, n => n.Contains("recomputing does nothing"));
            }
        }
    }

    [PjrtFact]
    public void AGenerator_WritesTheWordsOfOneDevice_GreedyAndSampled_InFloatsAndInSmallForms()
    {
        using var used = Engine.Use(_engine);
        foreach (var format in new[] { WeightFormat.Float, WeightFormat.Int8, WeightFormat.Int4 })
        {
            var network = NewGpt2();
            Predicting(network, Placement.OneDevice).Run(Ids(1, 1, 0));
            if (format != WeightFormat.Float)
                network.Shrink(format);
            int[] prompt = [3, 14, 15, 9, 26, 5, 35];
            foreach (var options in new GenerationOptions[]
                     {
                         new() { MaxNewTokens = 12, PromptChunk = 4 },
                         new() { MaxNewTokens = 12, PromptChunk = 4, Temperature = 1.3f, Seed = 2, Answers = 3 }
                     })
            {
                var expected = new Generator(network, options).Complete(prompt);
                foreach (int devices in Counts)
                {
                    var generator = new Generator(network, options, placement: Split(network, devices));
                    Assert.True(generator.Report(prompt.Length).Fits);
                    // Twice: a second run uses the caches of the first again, cleared.
                    for (int run = 0; run < 2; run++)
                    {
                        var answers = generator.Complete(prompt);
                        Assert.Equal(expected.Select(a => string.Join(' ', a.Tokens)), answers.Select(a => string.Join(' ', a.Tokens)));
                    }
                }
            }
        }
    }

    /// <summary>Pieces of 8, 4, 2 and 1 words, and a full chunk before them, against one word at a time on one device.</summary>
    [PjrtFact]
    public void APromptReadInPieces_WritesTheWordsOfReadingItOneWordAtATime_OnSeveralDevicesToo()
    {
        using var used = Engine.Use(_engine);
        var network = NewGpt2();
        Predicting(network, Placement.OneDevice).Run(Ids(1, 1, 0));
        foreach (int length in new[] { 7, 15, 16, 21 })
        {
            int[] prompt = [.. Enumerable.Range(0, length).Select(i => (i * 11 + 3) % Words)];
            var options = new GenerationOptions { MaxNewTokens = 6 };
            var expected = new Generator(network, options with { PromptChunk = 1 }).Run(prompt).ToArray();
            foreach (int chunk in new[] { 8, 32 })
            foreach (int devices in Counts.Prepend(1))
                Assert.Equal(expected, new Generator(network, options with { PromptChunk = chunk }, placement: Split(network, devices)).Run(prompt));
        }
    }

    /// <summary>What a search over several texts does: each row goes on with the memory of another.</summary>
    [PjrtFact]
    public void CachesAreReordered_AndEachDeviceKeepsItsPart()
    {
        using var used = Engine.Use(_engine);
        var network = NewGpt2();
        int[][] texts = [[1, 2, 3], [4, 5, 6], [7, 8, 9], [10, 11, 12]];
        int[] from = [2, 2, 0, 1], next = [13, 14, 15, 16];

        // Read without any reordering: the texts that the rows stand for afterwards, from the start.
        var whole = Predicting(network, Placement.OneDevice);
        var expected = whole.Run(Ids(4, 4, [.. from.SelectMany((row, i) => texts[row].Append(next[i]))]))[0];
        int words = expected.Shape[2];
        float[] last = [.. Enumerable.Range(0, 4).SelectMany(row => expected.Data.Skip((row * 4 + 3) * words).Take(words))];

        foreach (int devices in Counts.Prepend(1))
        {
            var step = Predicting(network, Split(network, devices));
            step.ReorderCaches(0, 0, 0, 0); // nothing is remembered yet, so there is nothing to move
            step.Run(Ids(4, 3, [.. texts.SelectMany(t => t)]));
            step.ReorderCaches(from);
            Near.Check(last, step.Run(Ids(4, 1, next))[0].Data, 1e-4f, $"{devices} devices");
            Assert.Throws<ArgumentException>(() => step.ReorderCaches(0, 1));
            Assert.Throws<ArgumentException>(() => step.ReorderCaches(0, 1, 2, 4));
        }
    }

    /// <summary>Several words are read after others are already remembered, with the caches split.</summary>
    [PjrtFact]
    public void APromptReadInSeveralChunks_GivesTheScoresOfTheWholeText()
    {
        using var used = Engine.Use(_engine);
        var network = NewGpt2();
        int[] text = [3, 14, 15, 9, 26, 5, 35, 8, 9, 7, 9];
        var whole = Predicting(network, Placement.OneDevice).Run(Ids(1, 11, text))[0].Data;
        foreach (int devices in Counts)
        {
            var reads = Predicting(network, Split(network, devices));
            var given = new List<float>();
            foreach (var (at, length) in new[] { (0, 4), (4, 4), (8, 1), (9, 2) })
                given.AddRange(reads.Run(Ids(1, length, text[at..(at + length)]))[0].Data);
            Near.Check(whole, [.. given], 1e-4f, $"{devices} devices");
        }
    }

    /// <summary>3 rows, which 2 devices cannot share evenly, some taken twice by the reordering.</summary>
    [PjrtFact]
    public void ThreeRows_AreReordered_OnDevicesThatCannotShareThemEvenly()
    {
        using var used = Engine.Use(_engine);
        var network = NewGpt2();
        int[][] texts = [[1, 2, 3], [4, 5, 6], [7, 8, 9]];
        int[] from = [1, 1, 2], next = [13, 14, 15];
        var expected = Predicting(network, Placement.OneDevice)
            .Run(Ids(3, 4, [.. from.SelectMany((row, i) => texts[row].Append(next[i]))]))[0];
        int words = expected.Shape[2];
        float[] last = [.. Enumerable.Range(0, 3).SelectMany(row => expected.Data.Skip((row * 4 + 3) * words).Take(words))];
        foreach (int devices in Counts)
        {
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var data);
            var step = Predicting(network, Placement.For<Gpt2>(mesh, (p, _) => p.Rows(data)).Of(network));
            step.Run(Ids(3, 3, [.. texts.SelectMany(t => t)]));
            step.ReorderCaches(from);
            Near.Check(last, step.Run(Ids(3, 1, next))[0].Data, 1e-4f, $"{devices} devices");
        }
    }

    /// <summary>3 heads, which 2 and 4 devices cannot share evenly: of 4, one has none.</summary>
    [Theory]
    [InlineData(WeightFormat.Float)]
    [InlineData(WeightFormat.Int8)]
    public void FewerHeadsThanDevices_WriteTheWordsOfOneDevice(WeightFormat format)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        var network = new Gpt2(Words, Length, 96, Layers, 3);
        Predicting(network, Placement.OneDevice).Run(Ids(1, 1, 0));
        if (format != WeightFormat.Float)
            network.Shrink(format);
        var options = new GenerationOptions { MaxNewTokens = 8, PromptChunk = 4 };
        int[] prompt = [3, 14, 15, 9, 26];
        var expected = new Generator(network, options).Complete(prompt)[0].Tokens;
        foreach (int devices in Counts)
        {
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var share);
            var placement = Placement.For<Gpt2>(mesh, (p, net) =>
            {
                foreach (var block in net.Blocks)
                    p.Split(block.Attention, Shard.Heads, share);
            }).Of(network);
            Assert.Equal(expected, new Generator(network, options, placement: placement).Complete(prompt)[0].Tokens);
        }
    }

    /// <summary>One placement trains a model and predicts with it, and a runtime serves it on the same devices.</summary>
    [PjrtFact]
    public async Task AModel_PredictsOnThePlacementItWasTrainedWith()
    {
        using var used = Engine.Use(_engine);
        var random = new Random(1);
        float[][] features = [.. Enumerable.Range(0, 30).Select(_ => Made.Numbers(random, 4))];
        var rows = new InMemoryDataHandle(
            new Schema([new Column("Features", FieldType.Vector<float>(4)), new Column("Amount", FieldType.Scalar<float>())], default),
            new Dictionary<string, Array> { ["Features"] = features, ["Amount"] = features.Select(f => f[0] - 2 * f[1]).ToArray() });
        float[] Scores(IModel model)
        {
            using var cursor = model.Transform.Apply(rows).GetCursor(["Score"]);
            var scores = new List<float>();
            while (cursor.MoveNext())
                scores.Add(cursor.Current.GetValue<float>("Score"));
            return [.. scores];
        }

        foreach (int devices in Counts)
        {
            int sharing = devices == 4 ? 2 : 1;
            var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var share);
            var placement = Placement.For<Reader>(mesh, (p, net) =>
            {
                p.Rows(data);
                p.Split(net.Attention, Shard.Heads, share);
                p.Weights(net).Store(Memory.Host);
                p.Recompute(net.Attention);
            });
            var learner = ILearner.NeuralNetwork(
                "Amount", () => new Reader(8, 4), options: new() { Epochs = 2, Seed = 1, BatchSize = 8, Placement = placement });
            var model = learner.Fit(rows);
            var expected = Scores(model);
            var placed = model.On(placement);
            Near.Check(expected, Scores(placed), 1e-5f, $"{devices} devices");
            Near.Check(expected, Scores(placed.On(Placement.OneDevice)), 1e-6f, "back on one");

            // The runtime places what it reads, and a file says nothing about placement.
            string path = Path.Combine(_folder, $"reader{devices}.zip");
            placed.Save(path);
            var given = new List<string>();
            await using var models = new HPD.ML.Runtime.ModelRuntime(new()
            {
                Prepare = (name, read) =>
                {
                    given.Add(name);
                    return read.On(placement);
                }
            });
            await models.LoadAsync("amount", path);
            var answer = await models["amount"].PredictAsync(rows);
            using var cursor = answer.Rows.GetCursor(["Score"]);
            var served = new List<float>();
            while (cursor.MoveNext())
                served.Add(cursor.Current.GetValue<float>("Score"));
            Near.Check(expected, [.. served], 1e-5f, "served");
            Assert.Equal(["amount"], given);
        }
    }

    [PjrtFact]
    public void Suggest_ForWriting_CountsTheCaches_AndWhatItGivesWritesTheSameWords()
    {
        using var used = Engine.Use(_engine);
        var network = new Gpt2(Words, 512, Width, Layers, Heads);
        var options = new GenerationOptions { MaxNewTokens = 8, PromptChunk = 8, Answers = 2, Temperature = 1, Seed = 1 };
        var expected = new Generator(network, options).Complete([1, 2, 3]).Select(a => string.Join(' ', a.Tokens));
        var free = Placement.Suggest(network, options);
        var needs = free.Suggestion!.Report;
        Assert.True(needs.CacheBytes >= 2L * 2 * Width * 512 * Layers * 4 / needs.Devices.Count);

        if (_engine.Devices < 2)
            return;
        // Less than one device takes: the caches or the weights must be divided.
        var one = new Generator(network, options, placement: Placement.OneDevice).Report(3);
        var tight = Placement.Suggest(network, options, memory: one.PeakBytes * 3 / 4);
        Assert.True(tight.Suggestion!.Report.PeakBytes <= one.PeakBytes * 3 / 4);
        Assert.DoesNotContain("again", tight.Suggestion.Chosen);
        Assert.Equal(expected, new Generator(network, options, placement: tight).Complete([1, 2, 3]).Select(a => string.Join(' ', a.Tokens)));
    }

    /// <summary>
    /// Weights kept in the computer's memory, which a run takes to the device in turns, and weights in pieces: both
    /// write as if they were not, on one device and on several.
    /// </summary>
    [PjrtFact]
    public void WeightsInTheComputersMemory_AndInPieces_WriteTheSameWords()
    {
        // Any weight is large enough to go to the device on its own.
        using var used = Engine.Use(new PjrtEngine { HostWindow = 1 });
        var network = NewGpt2();
        var options = new GenerationOptions { MaxNewTokens = 10, PromptChunk = 4 };
        var expected = new Generator(network, options).Complete([1, 2, 3, 4, 5])[0].Tokens;
        var scores = Read(Predicting(network, Placement.OneDevice), 1);
        foreach (int devices in Counts.Prepend(1))
        {
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var model);
            foreach (var memory in new[] { Memory.Host, Memory.Device })
            {
                var placement = Placement.For<Gpt2>(mesh, (p, net) =>
                {
                    if (devices > 1)
                        p.Weights(net).Store(model, memory);
                    else
                        p.Weights(net).Store(memory);
                }).Of(network);
                var generator = new Generator(network, options, placement: placement);
                var report = generator.Report(5);
                Assert.Equal(memory == Memory.Host, report.Stretches > 1);
                Assert.Equal(expected, generator.Complete([1, 2, 3, 4, 5])[0].Tokens);
                Near.Check([.. scores], [.. Read(Predicting(network, placement), 1)], 1e-4f, $"{devices} devices, {memory}");
            }
        }
    }

    /// <summary>Two generators of one network on different placements, at once: each gets its own words.</summary>
    [PjrtFact]
    public void GeneratorsOnDifferentPlacements_RunAtOnce()
    {
        using var used = Engine.Use(_engine);
        if (_engine.Devices < 2)
            return;
        var network = NewGpt2();
        var options = new GenerationOptions { MaxNewTokens = 10, Temperature = 1, Seed = 4 };
        var expected = string.Join(' ', new Generator(network, options).Complete([1, 2])[0].Tokens);
        var placements = Counts.Prepend(1).Select(n => Split(network, n)).ToArray();
        Parallel.For(0, 12, i =>
        {
            using var here = Engine.Use(_engine);
            var generator = new Generator(network, options, placement: placements[i % placements.Length]);
            Assert.Equal(expected, string.Join(' ', generator.Complete([1, 2])[0].Tokens));
        });
    }

    /// <summary>
    /// GPT-2 as published, from a folder named by HPD_ML_GPT2. Without it, nothing is checked here and the test passes.
    /// </summary>
    [PjrtFact]
    public void PublishedGpt2_WritesTheSameWordsSplitAsOnOneDevice()
    {
        if (Environment.GetEnvironmentVariable("HPD_ML_GPT2") is not { Length: > 0 } folder)
            return;
        using var used = Engine.Use(_engine);
        // "The meaning of life is"
        int[] prompt = [464, 3616, 286, 1204, 318];
        foreach (var format in new[] { WeightFormat.Float, WeightFormat.Int8, WeightFormat.Int4 })
        {
            var network = Gpt2.FromFolder(folder, format);
            foreach (var options in new GenerationOptions[]
                     {
                         new() { MaxNewTokens = 24 },
                         new() { MaxNewTokens = 24, Temperature = 0.9f, TopK = 40, Seed = 1, Answers = 2 }
                     })
            {
                var expected = new Generator(network, options).Complete(prompt).Select(a => string.Join(' ', a.Tokens)).ToArray();
                Console.WriteLine($"{format}: {string.Join(" | ", expected)}");
                foreach (int devices in Counts)
                {
                    var generator = new Generator(network, options, placement: Split(network, devices));
                    Assert.Equal(expected, generator.Complete(prompt).Select(a => string.Join(' ', a.Tokens)));
                }
            }
        }
    }
}
