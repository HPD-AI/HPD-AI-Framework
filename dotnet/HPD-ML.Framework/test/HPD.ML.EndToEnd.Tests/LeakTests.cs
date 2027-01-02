namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.Transforms;

/// <summary>On noise, an honest prediction is right about as often as a coin. One that saw the row is right more often.</summary>
public sealed class LeakTests
{
    private const int Rows = 100, Features = 400;

    private static IDataHandle Noise(int seed = 1, int rows = Rows)
    {
        var random = new Random(seed);
        var columns = new List<(string, Array)>();
        for (int f = 0; f < Features; f++)
            columns.Add(($"F{f}", Enumerable.Range(0, rows).Select(_ => (float)random.NextDouble() - 0.5f).ToArray()));
        columns.Add(("Left", Enumerable.Range(0, rows).Select(_ => random.Next(2) == 0).ToArray()));
        return ITransform.Concatenate("Features", [.. Enumerable.Range(0, 60).Select(f => $"F{f}")]).Apply(Table.From([.. columns]));
    }

    // Hardly regularized, so that it learns the answers of the rows it sees by heart.
    private static ILearner Fitting(string features)
        => new LogisticRegressionLearner("Left", features, options: new() { L2Regularization = 0.001f });

    private static double Right(Capture seen, IDataHandle data)
        => seen.Data!.ReadSingles("PredictedLabel").Zip(data.ToTable().ReadSingles("Left"))
            .Count(p => p.First == p.Second) / (double)Rows;

    [Fact]
    public void ASelectionBeforeAPredictorThatFeedsAnother_IsRepeatedInEachFold()
    {
        var data = Noise();
        var seen = new Capture("Score");
        var selection = ILearner.MutualInfoFeatureSelection("Left", [.. Enumerable.Range(0, Features).Select(f => $"F{f}")], topK: 20, numBins: 4);
        var learner = selection | (ITransform)new GatherSelected() | Fitting("Picked") | (ILearner)seen;

        var model = learner.Fit(data);

        Assert.InRange(Right(seen, data), 0.35, 0.62);
        // The model that is kept chose on all rows.
        var alone = (selection | (ITransform)new GatherSelected() | Fitting("Picked")).Fit(data);
        Assert.Equal(alone.Apply(data).ToTable().ReadSingles("Score"), model.Apply(data).ToTable().ReadSingles("Score"));
    }

    [Fact]
    public void ARowDroppingStepAfterASelection_IsRefused_NotFittedDishonestly()
    {
        var selection = ILearner.MutualInfoFeatureSelection("Left", ["F0", "F1", "F2"], topK: 3);
        var learner = selection | (ITransform)new GatherSelected() | ITransform.DropMissing("F0")
            | Fitting("Picked") | (ILearner)new Capture("Score");

        var error = Assert.Throws<InvalidOperationException>(() => learner.Fit(Noise()));

        Assert.Contains("changes the number of rows", error.Message);
    }

    [Fact]
    public void WithValidationRows_NewRowsLikeTheOldOnesHaveNotDrifted()
    {
        var model = new HPD.ML.LightGBM.LightGbmLearner("Left", options: new() { Objective = HPD.ML.LightGBM.LightGbmObjective.Binary, EarlyStoppingRounds = 0 });
        bool Drifted(IModel m) => m.MeasureDrift(Noise(seed: 3, rows: 1000)).Columns.Single(c => c.Column == "Score").State == DriftState.Drifted;

        Assert.True(Drifted(model.Fit(Noise(rows: 500)))); // the training rows' own scores are all that is there to compare with
        Assert.False(Drifted(model.Fit(Noise(rows: 500), validation: Noise(seed: 2, rows: 500))));
    }

    /// <summary>The columns "F…" that a selection left, as one vector. It does not say what it reads, as that is not known.</summary>
    private sealed class GatherSelected : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

        private static ITransform Over(DataSchema schema) => ITransform.Concatenate(
            "Picked", [.. schema.Fields.Select(f => f.Name).Where(n => n.StartsWith('F') && n != "Features")]);

        public DataSchema GetOutputSchema(DataSchema inputSchema) => Over(inputSchema).GetOutputSchema(inputSchema);
        public IDataHandle Apply(IDataHandle input) => Over(input.Schema).Apply(input);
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
            return new Model(new ColumnCopyTransform(column, "Seen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private sealed record Nothing : ILearnedParameters;
}
