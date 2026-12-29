namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

public class DriftTests
{
    private static readonly string[] Colours = ["red", "green", "blue", "black"];

    /// <summary>Rows with a column of each kind that is summarized in its own way.</summary>
    private static IDataHandle Rows(int count, int seed, float shift = 0, double missing = 0, string? colour = null, int length = 20)
    {
        var random = new Random(seed);
        var number = new float[count];
        var kind = new string[count];
        var note = new string[count];
        var size = new int[count];
        var flag = new bool[count];
        var vector = new float[count][];
        for (int i = 0; i < count; i++)
        {
            number[i] = random.NextDouble() < missing ? float.NaN : (float)(random.NextDouble() * 10) + shift;
            kind[i] = colour ?? Colours[random.Next(Colours.Length)];
            note[i] = new string((char)('a' + random.Next(26)), 1 + random.Next(length)) + random.Next(100_000, 999_999);
            size[i] = random.Next(5) + (int)shift;
            flag[i] = random.NextDouble() < 0.3 + shift / 20;
            vector[i] = [(float)random.NextDouble() + shift, (float)random.NextDouble()];
        }

        return InMemoryDataHandle.FromColumns(
            ("Number", number), ("Colour", kind), ("Note", note), ("Size", size), ("Flag", flag), ("Vector", vector));
    }

    private static DriftCounter Counter(IDataHandle training)
    {
        var columns = training.Schema.Columns.Select(c => c.Name).ToList();
        var model = new Model(new Keeps(), new None(), training.Schema)
        {
            Contract = new([new(ModelContract.Predict, training.Schema, new Schema([]), [])])
        };
        var reference = model.WithReference(training).Contract!.Reference!;
        Assert.Equal(columns, reference.Select(r => r.Column));
        return new(reference);
    }

    private static DriftReport Report(IDataHandle rows)
    {
        var counter = Counter(Rows(5000, 1));
        counter.Add(rows, output: false);
        return counter.Report();
    }

    private static DriftState Of(DriftReport report, string column) => report.Columns.Single(c => c.Column == column).State;

    [Fact]
    public void RowsLikeTheTrainingData_HaveNotDrifted()
    {
        var report = Report(Rows(3000, 2));

        Assert.False(report.Drifted, string.Join(", ", report.Columns.Where(c => c.State != DriftState.Steady)));
        Assert.All(report.Columns, c => Assert.Equal(3000, c.Rows));
        Assert.All(report.Columns, c => Assert.InRange(c.Distance, 0, 0.1));
    }

    [Theory]
    [InlineData("Number")]
    [InlineData("Size")]
    [InlineData("Flag")]
    [InlineData("Vector")]
    public void ShiftedValues_HaveDrifted(string column)
        => Assert.Equal(DriftState.Drifted, Of(Report(Rows(1000, 2, shift: 4)), column));

    [Fact]
    public void ANewValue_MoreGaps_AndLongerText_HaveDrifted()
    {
        Assert.Equal(DriftState.Drifted, Of(Report(Rows(1000, 2, colour: "purple")), "Colour"));
        var gaps = Report(Rows(1000, 2, missing: 0.3));
        Assert.Equal(DriftState.Drifted, Of(gaps, "Number"));
        Assert.InRange(gaps.Columns.Single(c => c.Column == "Number").Missing, 0.25, 0.35);
        Assert.Equal(DriftState.Drifted, Of(Report(Rows(1000, 2, length: 200)), "Note"));
    }

    [Fact]
    public void AFewRows_AreNotJudged()
    {
        var report = Report(Rows(50, 2, shift: 40));

        Assert.False(report.Drifted);
        Assert.All(report.Columns, c => Assert.Equal(DriftState.TooFewRows, c.State));
    }

    /// <summary>A small sample is far from the training data by chance alone, and a fixed limit takes that for drift.</summary>
    [Fact]
    public void SmallSamplesOfTheSameData_RaiseFewAlarms()
    {
        var counter = Counter(Rows(5000, 1));
        int alarms = 0, overAFixedLimit = 0;
        var which = new List<string>();
        for (int seed = 0; seed < 200; seed++)
        {
            counter.Clear();
            counter.Add(Rows(120, 1000 + seed), output: false);
            var report = counter.Report();
            alarms += report.Drifted ? 1 : 0;
            which.AddRange(report.Columns.Where(c => c.State == DriftState.Drifted).Select(c => c.Column));
            overAFixedLimit += report.Columns.Any(c => c.Distance >= 0.1) ? 1 : 0;
        }

        Assert.True(alarms <= 6, $"{alarms} of 200 samples raised an alarm: {string.Join(", ", which.CountBy(n => n))}"); // 1 in 100 is asked for
        Assert.InRange(overAFixedLimit, 100, 200);
    }

    [Fact]
    public void RowsReadOneByOne_AreCountedAsRowsInMemory()
    {
        var rows = Rows(700, 2, shift: 1, missing: 0.1);
        DriftCounter held = Counter(Rows(2000, 1)), read = Counter(Rows(2000, 1));

        held.Add(rows, output: false);
        read.Add(new OneByOne(rows), output: false);

        Assert.Equal(held.Report().Columns, read.Report().Columns);
    }

    private sealed class OneByOne(IDataHandle rows) : IDataHandle
    {
        public ISchema Schema => rows.Schema;
        public long? RowCount => rows.RowCount;
        public OrderingPolicy Ordering => rows.Ordering;
        public MaterializationCapabilities Capabilities => rows.Capabilities;
        public IRowCursor GetCursor(IEnumerable<string> columnsNeeded) => rows.GetCursor(columnsNeeded);
        public IDataHandle Materialize() => this;
        public IAsyncEnumerable<IRow> StreamRows(CancellationToken cancellationToken = default) => rows.StreamRows(cancellationToken);

        public bool TryGetColumnBatch<T>(string columnName, int startRow, int rowCount, out System.Numerics.Tensors.ReadOnlyTensorSpan<T> batch)
            where T : unmanaged, System.Numerics.INumber<T>
            => rows.TryGetColumnBatch(columnName, startRow, rowCount, out batch);
    }

    [Fact]
    public void Counters_AddUp()
    {
        var training = Rows(2000, 1);
        DriftCounter one = Counter(training), two = Counter(training), both = Counter(training);
        one.Add(Rows(300, 2), output: false);
        two.Add(Rows(200, 3, shift: 2), output: false);
        both.Add(one);
        both.Add(two);

        Assert.All(both.Report().Columns, c => Assert.Equal(500, c.Rows));
    }

    [Fact]
    public void AModelWithNoSummary_HasNothingToCompareWith()
    {
        var model = new Model(new Keeps(), new None(), new Schema([]));

        Assert.Throws<InvalidOperationException>(() => model.MeasureDrift(Rows(10, 1)));
    }

    private sealed class None : ILearnedParameters;

    private sealed class Keeps : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = true };
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }
}
