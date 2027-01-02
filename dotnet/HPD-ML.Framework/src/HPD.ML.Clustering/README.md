# HPD-ML-Clustering

Puts rows that are alike into groups, without examples of the right answer: customers who buy the same things, or places
where many trips begin.

```bash
dotnet add package HPD-ML-Clustering
dotnet add package HPD-ML-Transforms   # prepares columns
```

## Which learner

| | `KMeans` | `Dbscan` |
| --- | --- | --- |
| You say | how many clusters there are | how near two neighbours are |
| A cluster is | the rows nearest to one middle, so it is round | a place with many rows, of any shape |
| Rows that fit nowhere | go to the nearest cluster anyway | are noise, cluster 0 |
| Many features | works well | is harder: distances become alike |

Both add a column `PredictedLabel` with the number of the cluster, from 1. Both compare distances, so columns with
different units must be made comparable first. `ILearner.MeanVarianceNormalize("Features")` does that.

## KMeans

```csharp
var model = (ILearner.MeanVarianceNormalize("Features")
    | ILearner.KMeans("Features", new KMeansOptions { NumberOfClusters = 3, Seed = 1 }))
    .Fit(data);
```

It also adds `Score`, the squared distance to each middle. `ILearner.MiniBatchKMeans` looks at a few rows at a time. It is faster
for many rows, and a little less exact.

## Dbscan

Say that these are the places where trips began, in kilometres:

```csharp
using HPD.ML.Abstractions;
using HPD.ML.Clustering;
using HPD.ML.Core;

var trips = Table.From(("Features", new float[][]
{
    [1.0f, 1.0f], [1.2f, 1.1f], [0.9f, 1.2f], [1.1f, 0.8f], [1.3f, 1.3f],
    [5.0f, 4.0f], [5.2f, 4.1f], [5.1f, 3.8f], [4.8f, 4.2f], [5.3f, 3.9f],
    [9.0f, 0.5f]
}));

var model = ILearner.Dbscan(radius: 0.5, options: new DbscanOptions { MinimumNeighbors = 4 }).Fit(trips);
var result = model.Apply(trips); // PredictedLabel is 1 for the first five, then 2 five times, and 0 for the last

var found = (DbscanParameters)model.Parameters;
Console.WriteLine($"{found.ClusterCount} clusters, noise rows: {found.NoiseRowCount}"); // 2 clusters, noise rows: 1

var taxi = model.PredictOne(("Features", new float[] { 1.1f, 1.4f }));
Console.WriteLine(taxi.Get<uint>("PredictedLabel")); // 1
```

A row with at least `MinimumNeighbors` rows within the radius, itself included, is in a dense place. It is called a core
point. Core points within the radius of each other are in the same cluster. Any other row, also a new one, belongs to the
cluster of the nearest core point within the radius, or to none (0).

### Choosing the radius

There is no default, because no value fits all data. If it is too small, all rows are noise. If it is too great, all are one
cluster. Neither is an error, so look at `ClusterCount` and `NoiseRowCount`.

```csharp
double[] distances = trips.NeighborDistances(minimumNeighbors: 4);
Console.WriteLine(distances[(int)(0.9 * distances.Length)]); // about 0.5
```

This is how far each row must look to find so many rows, sorted. The one at 90% is the radius with which at least 90% of the
rows are in a dense place. Draw all of them as a line: it is flat for a long time and then turns up steeply. A good radius is
where it turns. With normalized features, give `NeighborDistances` the normalized data.

A greater `MinimumNeighbors` (5 if not set) asks for denser places. Take a greater one for many rows or much noise.

### Good to know

- One radius holds for all places. If one cluster is much denser than another, no radius may fit both.
- The clusters are those of scikit-learn. There, a row between two clusters goes to the one that is found first. Here, it goes
  to the nearer one, whatever the order of the rows.
- The model keeps the core points, which may be nearly all training rows. So a saved model is about as large as the data.
- Rows that do not fit the memory budget (`BatchPool.Shared.Budget`) are split into boxes in a temporary file, with the same
  clusters; about 5 bytes per row stay in memory. This is slower, and the more so the more features there are: at 100,000
  rows, about 1.5 times as long with 2 features and 4 times with 128. If the core points do not fit either, `Fit` says so, and
  `new DbscanLearner(radius).Cluster(data)` still gives the cluster of each training row, as `Labels`.
- A million rows with 2 features take about a second. With dozens of features it takes longer, and most of all if the rows
  form no clusters: then twice the rows take four times as long. Reduce them with `ILearner.Pca` first.
- Missing values and NaN are errors. Fill them first, for example with `ILearner.ReplaceMissing("Age")`.
