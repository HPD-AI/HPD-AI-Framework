# HPD-ML-AnomalyDetection

Finds the odd rows in a table, such as a fraud among payments or a broken sensor among readings. You need no examples
of odd rows, and no labels.

For numbers that follow each other in time, see the spike and change point detectors in `HPD-ML-TimeSeries`.

## Install

```bash
dotnet add package HPD-ML-AnomalyDetection
```

## Use

```csharp
var data = InMemoryDataHandle.FromColumns(
    ("Amount", new[] { 12f, 15f, 11f, 14f, 13f, 950f, 12f, 16f }),
    ("Hour", new[] { 10f, 11f, 9f, 14f, 13f, 3f, 12f, 15f }));

var learner = ITransform.Concatenate("Features", "Amount", "Hour")
    | ILearner.IsolationForest();

var model = learner.Fit(data);
var result = model.Apply(data);
```

The result has two new columns:

| Column | Meaning |
| --- | --- |
| `Score` | How odd the row is, from 0 to 1. A higher score is odder, and usual rows are below about 0.5. |
| `PredictedLabel` | True if the row is odd, which means that its score is above the threshold. |

The score is not a probability. Use it to look at the oddest rows first.

## How it works

An isolation forest is a set of random trees. Each tree takes a few rows and splits them at random places until every
row is alone. An odd row is alone after a few splits. A usual row has many neighbours and needs more.

Columns need no scaling, because each split looks at one column. The training data may hold some odd rows, as long as
they are few.

## Options

Set these in `IsolationForestOptions`:

| Option | Default | Meaning |
| --- | --- | --- |
| `ExpectedShare` | not set | The share of odd rows that you expect, such as 0.01 for 1 in 100. About this share of the training rows is then odd. |
| `Threshold` | 0.5 | A row is odd if its score is above it. Set this or `ExpectedShare`, not both. |
| `NumberOfTrees` | 100 | More trees give steadier scores, and take longer. |
| `RowsPerTree` | 256 | The rows that each tree sees. More is seldom better. |
| `Seed` | not set | Set it to get the same model every time. |

```csharp
var learner = ILearner.IsolationForest("Features", new IsolationForestOptions { ExpectedShare = 0.01, Seed = 1 });
```

Set `ExpectedShare` if you can. With the default threshold, the number of odd rows depends on the shape of the data, and
ordinary rows at the edge can be marked too. In the small table above, that is the payment of 16. The payment of 950 has by
far the highest score.

## If you have labels

The forest does not use them, but they tell how good it is. `BinaryMetrics` is in `HPD-ML-Evaluation`:

```csharp
var metrics = model.Apply(test).BinaryMetrics("IsFraud", probabilityColumn: null);
Console.WriteLine($"{metrics.AUC} {metrics.Precision} {metrics.Recall}");
```

Keep the label out of the features. If you have many labelled examples, a classifier such as `HPD-ML-LightGBM` is
usually better.

## Good to know

- Missing values (NaN) are an error. Fill them first, for example with `ILearner.ReplaceMissing("Amount")`.
- A column that had the same value in every training row is not used. The forest does not notice when it changes later.
- If all training rows are equal, or there is only one, every row gets the score 0.5 and none is odd.
