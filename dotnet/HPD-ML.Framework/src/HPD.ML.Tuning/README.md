# HPD-ML-Tuning

Finds good settings for a learner, or the best of several learners, by trying many.

## Install

```bash
dotnet add package HPD-ML-Tuning
```

## Use

You write the learner as always. Where a value may change, ask `t` for it:

```csharp
using HPD.ML.Tuning;

var (train, test) = data.Split(0.2, seed: 1);

var result = Tuning.FindBest(train, t => ILearner.LightGbmRegression("Price", options: new()
    {
        LearningRate   = t.Number("LearningRate", 0.01, 0.3, log: true, start: 0.1),
        NumberOfLeaves = t.Whole("Leaves", 8, 256, log: true, start: 31),
    }),
    ITransform.RegressionMetrics("Price"), "RMSE",
    new() { TimeLimit = TimeSpan.FromMinutes(10), Seed = 1 });

result.Model.Apply(test);      // an ordinary model, trained on all rows of train
Console.WriteLine(result.HeldBackScore);     // how good the choice is, on rows the search did not see
Console.WriteLine(result.BestOnSearchFolds); // Try 33: 2.2746 (LearningRate = 0.03945, Leaves = 162)
```

- `t.Number` gives a number and `t.Whole` a whole number, from the lowest to the highest value.
- `t.OneOf` gives one of some values, such as `t.OneOf("Bias", true, false)`.
- `log: true` is for values where 0.01 to 0.1 is as big a step as 0.1 to 1, such as learning rates and penalties.
- `start` is the value of the first try. Put there what you use today. `OneOf` starts with its first value.

Without options there are 50 tries.

## Which learner is best?

Choose with ordinary C#. Each learner asks only for what it has:

```csharp
t => t.OneOf("Kind", "linear", "trees") == "linear"
    ? ILearner.MeanVarianceNormalize("Features")
        | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = t.Number("L2", 0.001f, 1000f, log: true) })
    : ILearner.LightGbmRegression("Price", options: new() { NumberOfLeaves = t.Whole("Leaves", 8, 256, log: true) })
```

Some options are a `float`, such as `L2Regularization` here. Then write `0.001f`.

## What it does

1. It holds back a fifth of the rows. The search does not see them.
2. It splits the other rows into 5 parts (see `SplitBy` in HPD-ML-Core). Each try trains 5 times, each time on 4 of the parts, and is measured on the fifth. All tries
   have the same parts. What a pipeline learns, such as an average to scale by, comes from the 4 parts only.
3. The first 10 tries are random, apart from the start. The later ones stay near those that did well.
4. A try that is worse than the best one on each of its first two parts is stopped there.
5. The best is trained on all rows of the parts and measured on those held back, once. That is `result.HeldBackScore`.
6. The best is trained once more on all rows, those held back too. That is `result.Model`.

`result.Trials` has every try, the best first, with its settings, scores and time. A try that fails is there with its `Error`, and
the search goes on. If the first three fail, it ends with an error that shows why.

## Good to know

- **Report `result.HeldBackScore`.** The score of the best try looks too good, because it is the best of many. The held back
  rows had no part in the choice. `result.Model` is trained on them too, so it is likely a little better than the score says.
  On few rows the score is unsure: the same data with another `Seed` can give another one.
- **The held back rows are split as the parts are**: whole groups, the latest rows with `SplitBy.Time`, and each answer in
  its share with `SplitBy.Label`.
- **On small data there is no such score**: where fewer than 20 rows or one group would be held back, or the others would
  be too few for the parts, all rows are searched. `HeldBackScore` is then null and `NoHeldBackScoreReason` says why. Measure
  on rows that you kept apart.
- **It costs** two trainings of the best try, and the search chooses from a fifth fewer rows. `HeldBack = 0` turns it off,
  such as where you have test rows of your own and every row counts.
- **To watch it**, give `Progress = new Progress<TrialResult>(Console.WriteLine)`.
- **To stop it**, pass a `CancellationToken`. Then there is no result. With a `TimeLimit` you get the best so far. The two trainings of the
  best try after it come on top of the limit.
- **The same `Seed` gives the same result**, if the learners that have a `Seed` get one too and there is no `TimeLimit`.
- **A metric of your own** needs to say which way is better: `Goal = MetricGoal.Minimize`.
- **It splits at random**, or by the searches of a ranker. Where rows of one customer belong together, set
  `SplitBy = SplitBy.Group("CustomerId")`. Where later rows depend on earlier ones, such as a forecast, set
  `SplitBy = SplitBy.Time("Date")`, or it would learn from the future.
- One try runs at a time, because the learners use all cores already.
