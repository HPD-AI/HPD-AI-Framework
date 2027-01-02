# HPD-ML-Core

HPD ML Core package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-Core
```

## Use

`|` means "then". It joins learners and transforms, in any order, into one pipeline:

```csharp
var (train, check) = data.Split(0.2, seed: 1);

var pipeline = ILearner.MinMaxNormalize("Age")
    | ILearner.OneHotEncode("City")
    | ITransform.Concatenate("Features", "Age", "City")
    | ILearner.AveragedPerceptron("Left");

var model = pipeline.Fit(train, validation: check);
var newer = pipeline.Fit(newData, from: model);
```

- Validation data goes through the fitted steps. Nothing but the learners that use it, for example to stop
  early, learns from it.
- `from:` trains only the last learner further, which must be able to continue. Learners before it are not
  fitted again: what they learned in the old model is reused. Transforms are taken from the pipeline.
- `from:` needs a model of the same steps. It checks how many steps and learners there are, the type of each
  transform, and the columns each step reads, if the step declares them. It does **not** notice that an earlier
  learner has another kind or other settings, and that change then has no effect.
- To follow `Progress`, subscribe to the pipeline that you fit, not to one that was joined into it. Fits that
  run at the same time and share a pipeline or a learner mix their events.
- A mistake in a column name is found before training, and names the step.
- Joining changes no operand, so several pipelines can share a beginning.
- Join steps collected in code with `steps.Aggregate((a, b) => a | b)`.
- `data.Folds(5, seed: 1)` gives the parts for cross-validation.

## Stacking

A model says more about the rows it was trained on than about new ones. When a later learner reads what a predictor
gives (`Score`, say), the pipeline cross-fits that step by itself: each training row's prediction comes from a model
that did not see it, and the model that is kept is trained on all rows. Pipelines without this cost nothing extra.

- Every learner says whether it learns from labels (`ILearner.LearnsFromLabels`, which a learner of your own must
  answer). Those that do (regression, classification, LightGBM, networks, recommendation) are cross-fitted. Clustering,
  anomaly detection and transforms learn no label and are not. A feature selection learns from labels but is not either,
  because every fold would select other features.
- The folds of linear models, naive Bayes and matrix factorization are trained at the same time, as are those of
  LightGBM with `NumberOfThreads = 1`, with the results of one at a time. `learner.CrossFit(atOnce: 1)` limits it.
- 5 folds, by the learners' groups, or else with the share of each class. `learner.CrossFit(folds: 10, seed: 1)`
  changes it and `learner.WithoutCrossFit()` turns it off.
- For rows in the order of time, say so: `learner.CrossFit(by: SplitBy.Time("Date"))`. The earliest rows are then left
  out of what later steps train on.

## Memory

You never have to dispose anything: tables, splits, predictions, answers and metrics are ordinary .NET memory, and a batch
of a read loop that you do not dispose is collected like any object (`using (batch)` only returns its memory for reuse
sooner).

## Sorting

```csharp
var ordered = orders.Sort("CustomerId", SortColumn.Desc("Date"));
var largest = orders.Top(10, SortColumn.Desc("Amount"));
```

Rows that are equal keep their order. NaN and then missing values come last in both directions. The rows need not fit in
memory: sorted parts are written to temporary files and merged, and the result is the same.

## Honest splits

A random split puts rows of one customer, patient or search on both sides, and the test score is then too good.

```csharp
data.Split(0.2, SplitBy.Group("CustomerId"), seed: 1);   // a customer is on one side only
data.Split(0.2, SplitBy.Label("Churned"), seed: 1);      // both sides get the same share of each answer
data.Split(0.2, SplitBy.Time("Date"));                   // the latest rows are the test
data.Folds(5, SplitBy.Group("CustomerId"), seed: 1);
```

- `Group` comes as close to the test fraction as whole groups allow. A group much larger than the test is trained on.
- `Time` keeps rows of the same time together and ignores the seed. Its folds train on the past and test on what
  came next, so the first part of the rows is never tested.
- Every row needs a value in the column. A row without one is an error.
- A learner with groups, such as a ranker, says so (`IHasGroups`). Cross-validation and tuning then split by them.
  `Split` does not know the learner, so give it `SplitBy.Group` yourself.
- `test.RowsAlsoIn(train, "Text")` gives the rows of `test` that are also in `train`, and
  `data.WithoutDuplicates("Text")` drops repeats. Both compare exact values.
