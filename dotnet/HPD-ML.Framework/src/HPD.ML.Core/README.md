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
