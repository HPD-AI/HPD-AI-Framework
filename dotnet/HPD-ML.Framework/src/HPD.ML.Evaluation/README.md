# HPD-ML-Evaluation

HPD ML Evaluation package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-Evaluation
```

## Use

```csharp
BinaryMetrics metrics = model.Transform.Apply(test).BinaryMetrics("Left");
Console.WriteLine($"{metrics.Accuracy} {metrics.AUC}");
```

The label is true or false, or 1 or 0. Any other value is an error that names the row.

A model that gives no probability, such as an isolation forest, needs `probabilityColumn: null`. `LogLoss` is then NaN,
and the other numbers are as usual.

Clusters are compared with known groups by `ClusteringMetrics`. Rows that DBSCAN calls noise are not a cluster in its
`DaviesBouldinIndex`. What a model cannot tell is NaN, such as `AverageDistance` for DBSCAN.

`MulticlassMetrics`, `RegressionMetrics`, `ClusteringMetrics` and `RankingMetrics` work the same way. The
transforms behind them, such as `ITransform.BinaryClassificationMetrics("Left")`, return the same numbers as
a one-row table, which is what `CrossValidator` takes.

```csharp
var result = CrossValidator.Evaluate(data, learner, ITransform.RegressionMetrics("Price"), folds: 5, seed: 1);
IModel best = result.ModelOfBestTestFold("RMSE");
```

`CrossValidator` takes a learner only. Whatever is learned from data, such as a scaler or a vocabulary, is a step of the
learner (`ILearner.MinMaxNormalize("Rooms") | learner`), so that it is fitted on the training rows of each fold.

`ModelOfBestTestFold` knows that a low `RMSE` and a high `Accuracy` are good. For a metric of your own, say it:
`result.ModelOfBestTestFold("Cost", MetricGoal.Minimize)`. The model has seen only the training rows of its fold, so `Fit` once more on all
rows for the final one. The best fold was chosen by its test rows, so its score is higher than what to expect on new rows.

The folds are random, except that a ranker is split by its searches. `by: SplitBy.Group("CustomerId")` keeps a customer
on one side, and `by: SplitBy.Time("Date")` trains each fold on the past only (see HPD-ML-Core).

To ask how sure one can be that model B beats model A on the same test rows:

```csharp
var result = Compare.Models(
    test, modelA, modelB, ITransform.BinaryClassificationMetrics("Churned"), "AUC", SplitBy.Group("CustomerId"), seed: 1);
Console.WriteLine($"{result.Difference} [{result.Low}, {result.High}]");   // B minus A
```

Both models predict the rows once. The rows are then drawn again with replacement, 1,000 times and the same for both, and
`Low` and `High` hold the middle 95% of the differences (the percentile bootstrap). It measures the luck of which test rows
one has, **not how different another training run would be**.

- `SplitBy.Group` draws whole customers or patients. Without it, rows that are alike make the interval too narrow: in one
  made-up case it held the truth 84 times in 100 instead of 95. A ranking metric draws whole searches without being told.
- `SplitBy.Label` draws as many rows of each answer as there are, for a metric such as AUC with few rows of one answer.
- Redraws on which the metric is not defined are left out and counted in `UndefinedRedraws`. More than 1 in 20 is an error.
- The interval is too narrow for little data. On made-up data it held the true difference of MSE or AUC 94 to 96 times in
  100 from 100 rows on, 91 times with 30 rows, and with groups 89, 92, 94 and 95 times with 10, 20, 50 and 200 groups.
- The metrics of this library are fast. A metric transform of your own is applied to each redraw in turn.

To see which columns a model relies on, shuffle them one at a time:

```csharp
var importance = PermutationFeatureImportance.Compute(
    model, test, ITransform.RegressionMetrics("Price"), "RMSE", ["Rooms", "Age", "City"], seed: 1);
```

`Importance` is how much worse the metric gets without the column. Higher is more important, whichever metric you take, and
about 0 means that the model does not need it. Two columns that say nearly the same can both look unimportant.
