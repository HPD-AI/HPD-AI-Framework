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
    private readonly long _kept = NetworkRows.MostKept;

    public void Dispose()
    {
        NetworkRows.MostKept = _kept;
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

    private static Table LargePhotos(int[] shape, LargeValue[] photos)
        => Table.From(
            ("Photo", ColumnData.Large(DataType.Vector(DataType.Float32, shape), photos)),
            ("Price", ColumnData.From<float>(new float[photos.Length])));

    private static ILearner Pipeline(string[] classes, int epochs = 30)
        => ITransform.LoadImage("File", width: 16, height: 16)
            | ILearner.NeuralNetwork("Class", () => new LineNet(classes.Length), classes: classes.Length, features: ["Photo"], options: new() { Epochs = epochs, Seed = 1 })
            | ITransform.KeyToValue("PredictedLabel", classes);

    private static List<(string Label, float[] Score)> Answers(IModel model, IDataHandle data)
    {
        var table = model.Apply(data).ToTable(new() { Columns = ["PredictedLabel", "Score"] });
        return [.. table.ReadTexts("PredictedLabel").Zip(table.ReadValues("Score"), (label, score) => (label!, (float[])score!))];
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
        foreach (object given in new object[] { one, File.ReadAllBytes(one) })
        {
            var predicted = loaded.PredictOne(("File", given));
            Assert.Equal(answers[11].Score, predicted.Get<float[]>("Score"));
        }
    }

    [Fact]
    public void WhetherPhotosStayInMemory_ChangesNothing()
    {
        SaveLines("train", 10, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "train"), out var classes);
        float[] Train(long kept)
        {
            NetworkRows.MostKept = kept;
            return [.. Answers(Pipeline(classes, epochs: 3).Fit(photos, validation: photos), photos).SelectMany(a => a.Score)];
        }
        Assert.Equal(Train(long.MaxValue), Train(0));
    }

    [Fact]
    public void PhotosAreReadPerBatch_AndKeptOnlyAsFarAsThereIsRoom()
    {
        var reads = new int[6];
        var data = LargePhotos([1, 2, 2], [.. reads.Select((_, i) => new Counted(reads, i))]);

        // With room for all but one photo, five are read once and one in every epoch.
        const int Photo = 4 * sizeof(float);
        foreach (var (room, perRow) in new (long, int[])[]
            { (0, [3, 3, 3, 3, 3, 3]), (6 * Photo, [1, 1, 1, 1, 1, 1]), (6 * Photo - 1, [1, 1, 1, 1, 1, 3]) })
        {
            NetworkRows.MostKept = room;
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
                        if (room % (6 * Photo) == 0)
                            Assert.Equal(epoch > 0 && room > 0 ? before : before + seen, reads.Sum());
                    }
                }
                new Step(x => [Mean(x[0] | net)]).Run(new Values(new float[4], 1, 1, 2, 2)); // gives the network its weights
            }).Fit(data);
            Assert.Equal(perRow, reads.Order());
        }
    }

    private sealed class Counted(int[] reads, int row) : LargeValue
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
        NetworkRows.MostKept = kept;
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
        var all = Pipeline(classes, epochs: 1).Fit(photos).Apply(photos).ToTable();
        var kept = all.Batches[0]["Photo"];
        Assert.Equal(DataKind.Large, kept.Type.Kind);
        Assert.Equal(3 * 16 * 16, ((float[])kept.GetValue(0)!).Length);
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
    public void Predicting_GivesTheBatchesBeforeADamagedPhoto_AndPredictOneReadsOnce()
    {
        SaveLines("a", 20, seed: 1);
        var photos = IDataHandle.LoadImageFolder(Path.Combine(_folder.Path, "a"), out var classes);
        var model = Pipeline(classes, epochs: 1).Fit(photos);
        var expected = Answers(model, photos);
        File.WriteAllText(Path.Combine(_folder.Path, "a/lying/07.png"), "");
        // A block is predicted as a whole, so the damaged photo costs the rows of its block and no earlier ones.
        var blocks = photos.ToTable(new() { BatchRows = 7 });
        int given = 0;
        string message = Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var batch in model.Apply(blocks).Batches(new() { Columns = ["Score"], BatchRows = 7 }))
                using (batch)
                    for (int i = 0; i < batch.Rows; i++, given++)
                        Assert.Equal(expected[given].Score, (float[])batch["Score"].GetValue(i)!);
        }).Message;
        Assert.Equal(7, given);
        Assert.Contains("in row 8:", message);

        var reads = new int[1];
        var data = Table.From(
            ("Photo", ColumnData.From<float>(new float[4], DataType.Vector(DataType.Float32, 1, 2, 2))),
            ("Price", ColumnData.From<float>(new float[1])));
        ILearner.NeuralNetwork("Price", () => new FlatNet(), features: ["Photo"], options: new() { Epochs = 1 }).Fit(data)
            .PredictOne(("Photo", new Counted(reads, 0)));
        Assert.Equal(1, reads[0]);
    }

    [Fact]
    public void Predicting_ReadsSeveralPhotosAtOnce()
    {
        var together = new Barrier(2);
        var data = LargePhotos([3, 200, 200], [new Meeting(together), new Meeting(together)]);
        int cores = Cores.Count;
        Cores.Count = 2;
        try
        {
            var model = ILearner.NeuralNetwork("Price", () => new FlatNet(), features: ["Photo"], options: new() { Epochs = 1 }).Fit(data);
            Assert.Equal(2, model.Apply(data).ReadValues("Score").Length);
        }
        finally
        {
            Cores.Count = cores;
        }
    }

    /// <summary>Waits until another one is read at the same time.</summary>
    private sealed class Meeting(Barrier together) : LargeValue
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

        var data = Table.From(
            ("Photo", ColumnData.From<float>(numbers, DataType.Vector(DataType.Float32, 2, 2, 3))),
            ("Price", ColumnData.From<float>(new float[Photos])));
        var model = ILearner.NeuralNetwork("Price", () => new FirstPixel(), features: ["Photo"], train: (n, _) =>
            new Step(x => [Mean(x[0] | n)]).Run(input)).Fit(data);
        Assert.Equal(Enumerable.Range(0, Photos).Select(photo => photo * 12f), model.Apply(data).ReadSingles("Score"));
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
