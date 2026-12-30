namespace TuningTests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.LightGBM;
using HPD.ML.Tuning;

public class GroupedTuningTests
{
    private static InMemoryDataHandle Searches()
    {
        var random = new Random(1);
        var x = Enumerable.Range(0, 400).Select(_ => new[] { (float)random.NextDouble(), (float)random.NextDouble() }).ToArray();
        return InMemoryDataHandle.FromColumns(
            ("Features", x),
            ("Label", x.Select(v => MathF.Round(v[0] * 3)).ToArray()),
            ("Query", Enumerable.Range(0, 400).Select(i => $"q{i / 8}").ToArray()));
    }

    private static readonly ITransform Metrics = ITransform.RankingMetrics(groupColumn: "Query", truncationLevels: [3]);

    private static ILearner Ranker(int leaves = 4)
        => ILearner.LightGbmRanking(options: new() { GroupColumn = "Query", NumberOfIterations = 10, NumberOfLeaves = leaves, Seed = 1 });

    private static double[] Scores(IEnumerable<CrossValidationFold> folds) => [.. folds.Select(f =>
    {
        using var cursor = f.Metrics.GetCursor(["NDCG@3"]);
        Assert.True(cursor.MoveNext());
        return cursor.Current.GetValue<double>("NDCG@3");
    })];

    /// <summary>Records which searches it was trained on and applied to.</summary>
    private sealed class Watched(ILearner inner, List<(HashSet<string> Train, HashSet<string> Test)> seen) : ILearner, IHasGroups
    {
        public IReadOnlyList<string> GroupColumns => ((IHasGroups)inner).GroupColumns;
        public ISchema GetOutputSchema(ISchema inputSchema) => inner.GetOutputSchema(inputSchema);
        public IObservable<ProgressEvent> Progress => inner.Progress;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            var model = inner.Fit(input, ct);
            var trained = Queries(input.TrainData);
            return new Model(new LambdaWatch(model.Transform, data => seen.Add((trained, Queries(data)))), model.Parameters, Contract: null);
        }

        private static HashSet<string> Queries(IDataHandle data)
        {
            var queries = new HashSet<string>();
            using var cursor = data.GetCursor(["Query"]);
            while (cursor.MoveNext())
                queries.Add(cursor.Current.GetValue<string>("Query"));
            return queries;
        }
    }

    private sealed class LambdaWatch(ITransform inner, Action<IDataHandle> onApply) : ITransform
    {
        public TransformProperties Properties => inner.Properties;
        public ISchema GetOutputSchema(ISchema inputSchema) => inner.GetOutputSchema(inputSchema);
        public IDataHandle Apply(IDataHandle input)
        {
            onApply(input);
            return inner.Apply(input);
        }
    }

    [Fact]
    public void ARanker_IsTunedAndCrossValidatedByItsSearches_WithoutBeingTold()
    {
        var data = Searches();
        var seen = new List<(HashSet<string> Train, HashSet<string> Test)>();
        var result = Tuning.FindBest(data, t => new Watched(Ranker(t.Whole("Leaves", 2, 8, start: 4)), seen),
            Metrics, "NDCG@3", new() { MaxTrials = 3, Folds = 4, Seed = 1 });

        var measured = seen.Where(s => s.Train.Count < 50).ToList();
        Assert.True(measured.Count >= 6);
        Assert.All(measured, s => Assert.Empty(s.Train.Intersect(s.Test)));

        var folds = CrossValidator.Evaluate(data, result.Learner, Metrics, folds: 4, seed: 1).Folds;
        Assert.Equal(result.Best.FoldScores, Scores(folds));
        Assert.Equal(Scores(folds), Scores(CrossValidator.Evaluate(data, Ranker((int)result.Best.Settings["Leaves"]!), Metrics,
            folds: 4, by: SplitBy.Group("Query"), seed: 1).Folds));
    }

    [Fact]
    public void ARenameBeforeTheRanker_OrInTheFeaturePipeline_IsFollowed()
    {
        var data = new ColumnRenameTransform("Query", "Search").Apply(Searches());
        var rename = new ColumnRenameTransform("Search", "Query");

        var piped = CrossValidator.Evaluate(data, rename | Ranker(), Metrics, folds: 4, seed: 1);
        var apart = CrossValidator.Evaluate(data, Ranker(), Metrics, folds: 4, seed: 1, featurePipeline: rename);
        Assert.Equal(Scores(piped.Folds), Scores(apart.Folds));

        var result = Tuning.FindBest(data, _ => rename | Ranker(), Metrics, "NDCG@3", new() { MaxTrials = 1, Folds = 4, Seed = 1 });
        Assert.Equal(Scores(piped.Folds), result.Best.FoldScores);
    }

    [Fact]
    public void ASplitThatWouldLeak_EndsTheSearchWithAnError()
    {
        var data = Searches();
        var by = SplitBy.Label("Label");
        var error = Assert.Throws<InvalidOperationException>(() => Tuning.FindBest(data, _ => Ranker(), Metrics, "NDCG@3",
            new() { MaxTrials = 2, SplitBy = by, Seed = 1 }));
        Assert.Contains("Leave SplitBy out", error.Message);
        Assert.Contains("Leave SplitBy out",
            Assert.Throws<InvalidOperationException>(() => CrossValidator.Evaluate(data, Ranker(), Metrics, by: by, seed: 1)).Message);
    }
}
