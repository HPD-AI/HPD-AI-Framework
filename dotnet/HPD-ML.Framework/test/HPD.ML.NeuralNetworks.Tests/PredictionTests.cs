namespace HPD.ML.NeuralNetworks.Tests;

using System.Runtime.CompilerServices;
using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Rows are predicted together. Nobody should be able to tell.</summary>
public class PredictionTests
{
    private static readonly NetworkOptions Short = new() { Epochs = 1, Seed = 1 };

    /// <summary>The scores of every row in a table of its own.</summary>
    private static string Alone(IModel model, IDataHandle data, string column, DataType type)
        => string.Join(" ", Made.Read<object>(data, column).Select(value =>
        {
            Array one = value is int[] words ? new[] { words } : new[] { (float[])value };
            return Made.Bits(model.Apply(Made.Table((column, type, one))));
        }));

    [Fact]
    public void Texts_OfAnyLength_GiveWhatTheyGiveAlone()
    {
        var data = Made.Reviews(700, 1); // more than are read ahead
        // The second network does not skip the zeros that fill up a text, so more of them would change its answer.
        foreach (var learner in new[] { Fits.Reviews(Short), ILearner.NeuralNetwork("Happy", () => new Unmasked(), options: Short, features: "Words") })
        {
            var model = learner.Fit(Made.Reviews(40, 2));
            Assert.Equal(Alone(model, data, "Words", DataType.List(DataType.Int32)), Made.Bits(model.Apply(data)));
        }
    }

    [Fact]
    public void Photos_GiveWhatTheyGiveAlone()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // to the bit on the built-in engine only: EveryEngineTests
        var data = Made.Photos(300, 1);
        var model = Fits.Photos(Short).Fit(Made.Photos(40, 2));
        Assert.Equal(Alone(model, data, "Photo", DataType.Vector(DataType.Float32, 1, 12, 12)), Made.Bits(model.Apply(data)));
    }

    [Fact]
    public void ALoopThatRunsAsLongAsAnyRowNeeds_GivesEachRowItsOwn()
    {
        var data = Made.Rounds(300, 0, 30, 1);
        var model = ILearner.NeuralNetwork("End", () => new Repeater(), options: Short).Fit(Made.Rounds(20, 1, 3, 2));
        Assert.Equal(Alone(model, data, "Features", DataType.Vector(DataType.Float32, 2)), Made.Bits(model.Apply(data)));
    }

    [Fact]
    public void OtherColumns_StayWithTheirRow()
    {
        var data = Made.Reviews(600, 1);
        var numbered = Made.Table(("Row", DataType.Int32, Enumerable.Range(0, 600).ToArray()), ("Words", DataType.List(DataType.Int32), Made.Read<int[]>(data, "Words")));
        var output = Fits.Reviews(Short).Fit(Made.Reviews(20, 2)).Apply(numbered);

        Assert.Equal(600, output.RowCount);
        Assert.Equal(Enumerable.Range(0, 600), Made.Read<int>(output, "Row"));
        Assert.Equal(
            Made.Read<float>(output, "Score").Select(score => score > 0), Made.Read<bool>(output, "PredictedLabel"));
    }

    /// <summary>A source without an end, that counts what is taken from it.</summary>
    private sealed class Endless(int? badRow = null) : StreamNode
    {
        private const int Rows = 100; // in each batch
        private static readonly DataSchema Made =
            new(new DataField("Features", DataType.List(DataType.Float32)), new DataField("Other", DataType.Int32));

        public int Taken { get; private set; }
        public bool Disposed { get; private set; }
        public string[] Columns { get; private set; } = [];
        public override DataSchema Schema => Made;

        public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
            IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Columns = [.. columns.Select(c => Made[c].Name)];
            try
            {
                while (true)
                {
                    int first = Taken;
                    Taken += Rows;
                    float[][] features = [.. Enumerable.Range(first + 1, Rows).Select(row => row == badRow ? new float[2] : [row, 0, 0])];
                    var all = new ColumnBatch(Made,
                        [ColumnData.FromArray(features, Made[0].Type, pool), ColumnData.From<int>(new int[Rows], pool: pool)],
                        sources: RowPositions.Range(0, first, Rows));
                    using (all)
                        yield return all.Select([.. Columns]);
                }
            }
            finally
            {
                Disposed = true;
            }
        }
    }

    [Fact]
    public void Rows_AreTakenALittleAtATime()
    {
        var source = new Endless();
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(source);
        Assert.Equal(0, source.Taken);
        int given = 0;
        foreach (var batch in output.Batches(new() { Columns = ["Score"], BatchRows = 256 }))
            using (batch)
            {
                given += batch.Rows;
                // A batch of the reader, and no more of the source's than it takes to fill it.
                Assert.InRange(source.Taken, given, given + 100);
                if (given > 1000)
                    break;
            }
        Assert.True(source.Disposed);
        // The network needs its column, even if nobody asked for it, and nothing else.
        Assert.Equal(["Features"], source.Columns);
    }

    [Fact]
    public void ManyRows_GiveWhatFewGive_AndAreNotTakenFarAhead()
    {
        const int Count = 12_000;
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        var source = new Endless();
        var scores = new List<float>();
        foreach (var batch in model.Apply(source).Batches(new() { Columns = ["Score"] }))
            using (batch)
            {
                scores.AddRange(batch.ReadSingles("Score"));
                Assert.InRange(source.Taken, scores.Count, scores.Count + 100);
                if (scores.Count >= Count)
                    break;
            }

        for (int at = 0; at < Count; at += 100)
        {
            var few = Made.Table(("Features", DataType.Vector(DataType.Float32, 3), Enumerable.Range(at + 1, 100).Select(i => new float[] { i, 0, 0 }).ToArray()));
            Assert.Equal(Made.Scores(model.Apply(few)), scores.Skip(at).Take(100));
        }
    }

    /// <summary>Reads until it fails, which it does again when asked again, and gives how many rows came out.</summary>
    private static int RowsBefore(IDataHandle output, int batchRows, string expected)
    {
        var reader = output.Read(new() { Columns = ["Score"], BatchRows = batchRows });
        try
        {
            int rows = 0;
            while (true)
            {
                try
                {
                    using var batch = reader.NextAsync().AsTask().GetAwaiter().GetResult();
                    Assert.NotNull(batch);
                    rows += batch.Rows;
                }
                catch (InvalidOperationException error)
                {
                    Assert.Contains(expected, error.Message);
                    Assert.Contains(expected, Assert.Throws<InvalidOperationException>(
                        () => reader.NextAsync().AsTask().GetAwaiter().GetResult()).Message);
                    return rows;
                }
            }
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Theory]
    [InlineData(float.NaN, "has NaN in row 11000")]
    [InlineData(float.MaxValue, "gives no number for row 11000")]
    public void ABadRowAmongMany_FailsAfterTheRowsBeforeIt(float bad, string expected)
    {
        var rows = Enumerable.Range(1, 12_000).Select(i => i == 11_000 ? new[] { bad, bad, bad } : [i % 7, 1, 0]).ToArray();
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Features", rows[10_999])));
        var output = model.Apply(Made.Table(("Features", DataType.Vector(DataType.Float32, 3), rows)));
        // A table is predicted in its blocks of 4096 rows: those before the one with the bad row come out.
        Assert.Equal(8000, RowsBefore(output, 1000, expected));
    }

    [Fact]
    public void ABatch_StaysAsItWas_WhenTheReaderGoesOn()
    {
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(new Endless());
        using var batches = output.Batches(new() { Columns = ["Features", "Score"], BatchRows = 100 }).GetEnumerator();
        Assert.True(batches.MoveNext());
        using var first = batches.Current;
        float score = first.ReadSingles("Score")[0];
        for (int i = 0; i < 6; i++)
        {
            Assert.True(batches.MoveNext());
            batches.Current.Dispose();
        }

        Assert.Equal((1f, score), (first.ReadFeatures("Features")[0][0], first.ReadSingles("Score")[0]));
    }

    /// <summary>A photo that is not there until it is asked for, and counts how often it is.</summary>
    private sealed class Large(int size, float value, Action read) : LargeValue
    {
        public override object Read()
        {
            read();
            var numbers = new float[size];
            numbers[0] = value;
            return numbers;
        }
    }

    [Fact]
    public void LargeRows_AreTakenFewAtATime()
    {
        const int Size = 1 << 14, Rows = 500;
        var type = DataType.Large(DataType.Vector(DataType.Float32, Size));
        int read = 0;
        Table Data(Func<int, float> value) => Core.Table.From(
            ("Features", ColumnData.Large(type.Element!, Enumerable.Range(0, Rows)
                .Select(row => (LargeValue?)new Large(Size, value(row), () => Interlocked.Increment(ref read))).ToArray())),
            ("Amount", ColumnData.From<float>(new float[Rows])));
        var model = ILearner.NeuralNetwork("Amount", () => new Linear(), options: Short).Fit(Data(_ => 1));

        read = 0;
        var output = model.Apply(Data(row => row == 1 ? float.NaN : 1));
        Assert.Contains("'Features' has NaN in row 2", Assert.Throws<InvalidOperationException>(() => output.ReadSingles("Score")).Message);
        // Only those that went through the network together were read, not all of the batch.
        Assert.InRange(read, 2, Math.Max(4, Cores.Count));
        Assert.Equal(Rows, model.Apply(Data(_ => 1)).ReadSingles("Score").Length);
    }

    [Fact]
    public void NumbersTooLargeToComputeWith_GiveNoAnswer()
    {
        var learner = ILearner.NeuralNetwork("Left", () => new ChurnNet(4), options: Short);
        IDataHandle Rows(params float[] ages) => Made.Table(
            ("Features", DataType.Float32, ages), ("Left", DataType.Bool, ages.Select(a => a > 0).ToArray()));
        var output = learner.Fit(Rows(1, -1)).Apply(Rows(1, 2, float.MaxValue, 3));
        string message = Assert.Throws<InvalidOperationException>(() => output.ReadSingles("Score")).Message;
        Assert.Contains("gives no number for row 3", message);
        Assert.Contains("normalize", message);
    }

    [Fact]
    public void ABadRow_FailsAfterTheRowsBeforeIt()
    {
        var output = Fits.Amounts(Short).Fit(Made.Amounts(5, 1)).Apply(new Endless(badRow: 300));
        Assert.Equal(200, RowsBefore(output, 100, "in row 300"));
    }

    [Fact]
    public void PredictOne_GivesTheSameAsTheTable()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // to the bit on the built-in engine only: EveryEngineTests
        var data = Made.Customers(30, 2);
        var model = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(4), options: Short)).Fit(Made.Customers(40, 1));
        float[] scores = Made.Scores(model.Apply(data));
        var ages = Made.Read<float>(data, "Age");
        var cities = Made.Read<string>(data, "City");
        Assert.Equal(scores, ages.Zip(cities, (age, city) => One(model, age, city)));
    }

    private static float One(IModel model, float age, string city)
    {
        return model.PredictOne(("Age", age), ("City", city)).Get<float>("Score");
    }

    [Fact]
    public void SeveralThreads_MayPredictAtOnce()
    {
        var (photos, reviews) = (Made.Photos(100, 1), Made.Reviews(300, 1));
        var (seeing, reading) = (Fits.Photos(Short).Fit(Made.Photos(20, 2)), Fits.Reviews(Short).Fit(Made.Reviews(20, 2)));
        // New models, so that the threads also compile at the same time.
        string[] Predict((IModel Seeing, IModel Reading) m) => [Made.Bits(m.Seeing.Apply(photos)), Made.Bits(m.Reading.Apply(reviews))];
        var expected = Predict((Fits.SaveAndLoad(seeing), Fits.SaveAndLoad(reading)));

        var answers = new string[8][];
        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() => answers[i] = Predict((seeing, reading)))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.All(answers, a => Assert.Equal(expected, a));
    }

    [Fact]
    public void ANumberThatIsMissing_IsAnError_NotAnAnswer()
    {
        var model = Fits.Amounts(Short).Fit(Made.Amounts(5, 1));
        Assert.Contains("'Features' has NaN in row 1", Assert.Throws<InvalidOperationException>(
            () => model.PredictOne(("Features", new[] { 1, float.NaN, 2 }))).Message);
    }
}
