namespace HPD.ML.Images.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;
using SkiaSharp;
using static HPD.ML.NeuralNetworks.Tensor;

public partial class LineNet(int classes) : Module
{
    readonly RandomFlip flip = new();
    readonly Conv2D look = new(8);
    readonly Dense output = new(classes);

    protected override Tensor Compute(Tensor x) => x | flip | look | Relu | (p => MaxPool(p, 4)) | Flatten | output;
}

public partial class OnlyFlip : Module
{
    readonly RandomFlip flip = new();

    protected override Tensor Compute(Tensor x) => x | flip;
}

public sealed class TrainingTests : IDisposable
{
    private readonly PhotoFolder _folder = new();
    private readonly long _kept = RowTable.MostKept;

    public void Dispose()
    {
        RowTable.MostKept = _kept;
        _folder.Dispose();
    }

    /// <summary>Photos of lines that lie or stand, in any colour, of several sizes.</summary>
    private void SaveLines(string folder, int count, int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < count; i++)
        {
            var color = new SKColor((uint)random.Next(0x808080) | 0xFF000000);
            int size = random.Next(40, 90), at = random.Next(4);
            _folder.Save($"{folder}/lying/{i:00}.png", PhotoFolder.Draw(size + 10, size, (_, y) => (y * 16 / size + at) / 2 % 2 == 0 ? color : SKColors.White));
            _folder.Save($"{folder}/standing/{i:00}.jpg", PhotoFolder.Draw(size, size, (x, _) => (x * 16 / size + at) / 2 % 2 == 0 ? color : SKColors.White), SKEncodedImageFormat.Jpeg);
        }
    }

    private static ILearner Pipeline(string[] classes, int epochs = 30)
        => ITransform.LoadImage("File", width: 16, height: 16)
            | ILearner.NeuralNetwork("Class", () => new LineNet(classes.Length), classes: classes.Length, features: ["Photo"], options: new() { Epochs = epochs, Seed = 1 })
            | ITransform.KeyToValue("PredictedLabel", classes);

    private static List<(string Label, float[] Score)> Answers(IModel model, IDataHandle data)
    {
        var answers = new List<(string, float[])>();
        using var cursor = model.Apply(data).GetCursor(["PredictedLabel", "Score"]);
        while (cursor.MoveNext())
            answers.Add((cursor.Current.GetValue<string>("PredictedLabel"), cursor.Current.GetValue<float[]>("Score")));
        return answers;
    }

    [Fact]
    public void AFolderOfPhotos_TrainsFromStartToFinish()
    {
        SaveLines("train", 24, seed: 1);
        SaveLines("test", 8, seed: 2);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "train"), out var classes);
        var (train, check) = photos.Split(0.2, seed: 1);
        var model = Pipeline(classes).Fit(train, validation: check);

        var test = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "test"), classes);
        var answers = Answers(model, test);
        Assert.True(answers.Index().Count(a => a.Item.Label == (a.Index < 8 ? "lying" : "standing")) >= 15);

        string file = Path.Combine(_folder.Path, "model.hpdml");
        model.Save(file);
        var loaded = IModel.Load(file);
        Assert.Equal(answers.SelectMany(a => a.Score), Answers(loaded, test).SelectMany(a => a.Score));

        // One photo alone, and also one that is not in a file.
        string one = Path.Combine(_folder.Path, "test/standing/03.jpg");
        Assert.Equal(answers[11].Score, loaded.PredictOne(("File", one)).GetValue<float[]>("Score"));
        Assert.Equal(answers[11].Score, loaded.PredictOne(("File", File.ReadAllBytes(one))).GetValue<float[]>("Score"));
    }

    [Fact]
    public void WhetherPhotosStayInMemory_ChangesNothing()
    {
        SaveLines("train", 10, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "train"), out var classes);
        float[] Train(long kept)
        {
            RowTable.MostKept = kept;
            return [.. Answers(Pipeline(classes, epochs: 3).Fit(photos, validation: photos), photos).SelectMany(a => a.Score)];
        }
        Assert.Equal(Train(long.MaxValue), Train(0));
    }

    [Fact]
    public void PhotosAreReadPerBatch_AndNotKeptWhenThereIsNoRoom()
    {
        var reads = new int[6];
        var data = new InMemoryDataHandle(
            new SchemaBuilder().AddColumn("Photo", FieldType.Vector<float>(1, 2, 2)).AddColumn("Price", FieldType.Scalar<float>()).Build(),
            new() { ["Photo"] = reads.Select((_, i) => (LateValue)new Counted(reads, i)).ToArray(), ["Price"] = new float[6] });

        foreach (var (room, perRow) in new[] { (0L, 3), (6 * 4 * sizeof(float), 1), (6 * 4 * sizeof(float) - 1, 3) })
        {
            RowTable.MostKept = room;
            Array.Clear(reads);
            ILearner.NeuralNetwork("Price", () => new FlatNet(), features: ["Photo"], train: (net, table) =>
            {
                Assert.Equal(0, reads.Sum()); // only checked
                foreach (var each in table.Epochs(3))
                {
                    int epoch = each.Number;
                    int before = reads.Sum(), seen = 0;
                    foreach (var batch in each.Batches(2))
                    {
                        seen += batch.Rows;
                        Assert.Equal(epoch > 0 && perRow == 1 ? before : before + seen, reads.Sum());
                    }
                }
                new Step(x => [Mean(x[0] | net)]).Run(new Values(new float[4], 1, 1, 2, 2)); // gives the network its weights
            }).Fit(data);
            Assert.All(reads, r => Assert.Equal(perRow, r));
        }
    }

    private sealed class Counted(int[] reads, int row) : LateValue
    {
        public override object Read()
        {
            Interlocked.Increment(ref reads[row]);
            return new float[] { row, 1, 2, 3 };
        }
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(0L)]
    public void Checkpoints_KnowTheNumbersOfThePhotos_NotOnlyTheirNames(long kept)
    {
        RowTable.MostKept = kept;
        SaveLines("a", 6, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        var checkpoints = new Checkpoints(Path.Combine(_folder.Path, "run")) { EveryMinutes = 0 };
        List<float> Train() =>
            [.. Answers((ITransform.LoadImage("File", width: 16, height: 16)
                    | ILearner.NeuralNetwork("Class", () => new LineNet(2), classes: 2, features: ["Photo"],
                        options: new() { Epochs = 2, Seed = 1, Checkpoints = checkpoints })
                    | ITransform.KeyToValue("PredictedLabel", classes)).Fit(photos), photos).SelectMany(a => a.Score)];
        var first = Train();
        Assert.Equal(first, Train());

        File.Copy(Path.Combine(_folder.Path, "a/lying/00.png"), Path.Combine(_folder.Path, "a/lying/01.png"), overwrite: true);
        Assert.Contains("the training rows changed", Assert.Throws<InvalidOperationException>(() => Train()).Message);
    }

    [Fact]
    public void PredictingManyPhotos_KeepsOnlyTheirNames()
    {
        SaveLines("a", 2, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        var all = Pipeline(classes, epochs: 1).Fit(photos).Apply(photos).Materialize();
        using var cursor = all.GetCursor(["Photo"]);
        Assert.True(cursor.MoveNext());
        Assert.True(cursor.Current.TryGetValue<LateValue>("Photo", out _));
        Assert.Equal(3 * 16 * 16, cursor.Current.GetValue<float[]>("Photo").Length);
    }

    [Fact]
    public void AMissingPhoto_IsFoundBeforeTraining()
    {
        SaveLines("a", 3, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        File.Delete(Path.Combine(_folder.Path, "a/lying/02.png"));
        bool started = false;
        var learner = ITransform.LoadImage("File", 16, 16)
            | ILearner.NeuralNetwork("Class", () => new LineNet(2), classes: 2, features: ["Photo"], train: (_, _) => started = true);
        string message = Assert.Throws<InvalidOperationException>(() => { learner.Fit(photos); }).Message;
        Assert.Contains("'Photo' cannot be read in row 3 of the training data", message);
        Assert.Contains("02.png' does not exist", message);
        Assert.False(started);
    }

    [Fact]
    public void Predicting_GivesTheRowsBeforeADamagedPhoto_AndPredictOneReadsOnce()
    {
        SaveLines("a", 20, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        var model = Pipeline(classes, epochs: 1).Fit(photos);
        var expected = Answers(model, photos);
        File.WriteAllText(Path.Combine(_folder.Path, "a/lying/07.png"), "");
        using var cursor = model.Apply(photos).GetCursor(["Score"]);
        for (int i = 0; i < 7; i++)
        {
            Assert.True(cursor.MoveNext());
            Assert.Equal(expected[i].Score, cursor.Current.GetValue<float[]>("Score"));
        }
        string message = Assert.Throws<InvalidOperationException>(() => { cursor.MoveNext(); }).Message;
        Assert.Contains("in row 8:", message);

        var reads = new int[1];
        var data = new InMemoryDataHandle(
            new SchemaBuilder().AddColumn("Photo", FieldType.Vector<float>(1, 2, 2)).AddColumn("Price", FieldType.Scalar<float>()).Build(),
            new() { ["Photo"] = new[] { new float[4] }, ["Price"] = new float[1] });
        ILearner.NeuralNetwork("Price", () => new FlatNet(), features: ["Photo"], options: new() { Epochs = 1 }).Fit(data).PredictOne(("Photo", new Counted(reads, 0)));
        Assert.Equal(1, reads[0]);
    }

    [Fact]
    public void Predicting_ReadsSeveralPhotosAtOnce()
    {
        var together = new Barrier(2);
        var data = new InMemoryDataHandle(
            new SchemaBuilder().AddColumn("Photo", FieldType.Vector<float>(3, 200, 200)).AddColumn("Price", FieldType.Scalar<float>()).Build(),
            new() { ["Photo"] = new LateValue[] { new Meeting(together), new Meeting(together) }, ["Price"] = new float[2] });
        int cores = Cores.Count;
        Cores.Count = 2;
        try
        {
            var model = ILearner.NeuralNetwork("Price", () => new FlatNet(), features: ["Photo"], options: new() { Epochs = 1 }).Fit(data);
            using var cursor = model.Apply(data).GetCursor(["Score"]);
            Assert.True(cursor.MoveNext() && cursor.MoveNext());
        }
        finally
        {
            Cores.Count = cores;
        }
    }

    /// <summary>Waits until another one is read at the same time.</summary>
    private sealed class Meeting(Barrier together) : LateValue
    {
        public override object Read()
            => together.SignalAndWait(TimeSpan.FromSeconds(30)) ? new float[3 * 200 * 200] : throw new TimeoutException("It was read alone.");
    }

    [Fact]
    public void ADamagedPhoto_SaysWhichRow()
    {
        SaveLines("a", 3, seed: 1);
        string file = Path.Combine(_folder.Path, "a/standing/01.jpg");
        File.WriteAllBytes(file, File.ReadAllBytes(file)[..^300]);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        string message = Assert.Throws<InvalidOperationException>(() => Pipeline(classes).Fit(photos)).Message;
        Assert.Contains("row 5 of the training data", message);
        Assert.Contains("01.jpg' is incomplete", message);
    }

    // ── RandomFlip ───────────────────────────────────────────────

    [Fact]
    public void RandomFlip_MirrorsSomePhotos_AndOnlyWhileTraining()
    {
        const int Photos = 200;
        float[] numbers = [.. Enumerable.Range(0, Photos * 2 * 2 * 3).Select(i => (float)i)];
        var input = new Values(numbers, Photos, 2, 2, 3);
        var net = new OnlyFlip();
        float[] flipped = new Step(x => [x[0] | net], seed: 1).Run(input)[0].Data;

        int mirrored = 0;
        for (int photo = 0; photo < Photos; photo++)
        {
            float[] before = numbers[(photo * 12)..((photo + 1) * 12)], after = flipped[(photo * 12)..((photo + 1) * 12)];
            float[] mirror = [.. before.Chunk(3).SelectMany(line => line.Reverse())];
            if (after.SequenceEqual(mirror))
                mirrored++;
            else
                Assert.Equal(before, after);
        }
        Assert.InRange(mirrored, 70, 130);

        var data = new InMemoryDataHandle(
            new SchemaBuilder().AddColumn("Photo", FieldType.Vector<float>(2, 2, 3)).AddColumn("Price", FieldType.Scalar<float>()).Build(),
            new() { ["Photo"] = numbers.Chunk(12).ToArray(), ["Price"] = new float[Photos] });
        var model = ILearner.NeuralNetwork("Price", () => new FirstPixel(), features: ["Photo"], train: (n, _) =>
            new Step(x => [Mean(x[0] | n)]).Run(input)).Fit(data);
        using var cursor = model.Apply(data).GetCursor(["Score"]);
        for (int photo = 0; cursor.MoveNext(); photo++)
            Assert.Equal(photo * 12f, cursor.Current.GetValue<float>("Score"));
    }
}

public partial class FlatNet : Module
{
    readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => x | Flatten | output;
}

/// <summary>Gives the first number of a photo, after the flip.</summary>
public partial class FirstPixel : Module
{
    readonly RandomFlip flip = new();
    readonly Weight one = new(Start.Ones);

    protected override Tensor Compute(Tensor x) => (x | flip | Flatten)[.., ..1] * one.Of(1);
}
