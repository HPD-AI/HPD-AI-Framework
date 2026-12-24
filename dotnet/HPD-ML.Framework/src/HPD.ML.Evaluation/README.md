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
