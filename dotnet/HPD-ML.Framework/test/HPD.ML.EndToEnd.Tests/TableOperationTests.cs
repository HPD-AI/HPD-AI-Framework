namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>Joins, groups and target encoding as a user writes them, in C# 14.</summary>
public sealed class TableOperationTests
{
    private static readonly ColumnName<long> UserId = "user";
    private static readonly ColumnName<string> City = "city";
    private static readonly ColumnName<double> Amount = "amount";
    private static readonly ColumnName<double> Label = "label";
    private static readonly ColumnName<double> Spend = "spend";
    private static readonly ColumnName<long> Orders = "orders";
    private static readonly ColumnName Amounts = "amounts";

    [Fact]
    public void TypedNames_JoinAndGroup()
    {
        var orders = Table.From(("user", new long[] { 2, 1, 2 }), ("amount", new double[] { 1, 2, 3 }));
        var users = Table.From(("user", new long[] { 1, 2 }), ("city", new[] { "a", "b" }));

        var totals = orders.Lookup(users, on: UserId)
            .GroupBy(City)
            .Aggregate(Spend.Is(Agg.Sum(Amount)), Orders.Is(Agg.Count()), Amounts.Is(Agg.Collect(Amount)))
            .ToTable();

        Assert.Equal([4.0, 2.0], totals.ReadDoubles("spend"));
        Assert.Equal(2L, totals.Batches[0]["orders"].GetValue(0));
        Assert.Equal(1, orders.LeftJoin(users, on: [UserId]).ValueCounts(City).Where(City.Is("a")).ToTable().RowCount);
    }

    // Each row has a city of its own, or nearly, and the label is noise: nothing can be learned from the city.
    private static Table Noise(int rows, int seed)
    {
        var random = new Random(seed);
        return Table.From(("city", Enumerable.Range(0, rows).Select(i => $"c{seed}-{i / 2}").ToArray()),
            ("label", Enumerable.Range(0, rows).Select(_ => random.NextDouble()).ToArray()));
    }

    private static double SquaredError(IDataHandle data)
    {
        var table = data.ToTable();
        return table.ReadSingles("Score").Zip(table.ReadDoubles("label")).Average(p => Math.Pow(p.First - p.Second, 2));
    }

    [Fact]
    public void TargetEncoding_FeedsALearner_OutOfFold()
    {
        var data = Noise(400, 1);
        var seen = new Capture("Score");
        ILearner learner = ILearner.TargetEncode(City, Label, folds: 5, smoothing: 0)
            | new OrdinaryLeastSquaresLearner("label", "city");

        var model = learner.Fit(data);
        var honest = (learner | (ILearner)seen).Fit(data);

        // In sample, a city of two rows tells half of each label: an error far below the labels' variance of 1/12.
        var inSample = (new TargetEncodeLearner("city", "label", smoothing: 0).Fit(new LearnerInput(data)).Transform);
        var leaked = new OrdinaryLeastSquaresLearner("label", "city").Fit(new LearnerInput(inSample.Apply(data)));
        Assert.True(SquaredError(leaked.Transform.Apply(inSample.Apply(data))) < 0.06);
        // Out of fold, the predictor sees that the encoding of other rows says nothing.
        Assert.InRange(SquaredError(seen.Data!), 0.07, 0.11);

        using var stream = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
        stream.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), stream);
        Assert.Equal(model.Apply(data).ToTable().ReadSingles("Score"), loaded.Apply(data).ToTable().ReadSingles("Score"));
    }

    private sealed class Capture(string column) : ILearner, IRequiresColumns
    {
        public bool LearnsFromLabels => false;
        public Table? Data { get; private set; }
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public IEnumerable<ColumnRequirement> RequiredColumns => [new(column)];
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Data = input.TrainData.ToTable(ct: ct);
            return new Model(new ColumnCopyTransform(column, "Seen"), new PipelineParameters([]), input.TrainData.Schema);
        }
    }
}
