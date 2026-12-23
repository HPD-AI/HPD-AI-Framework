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
- `from:` trains the last learner further and keeps every step before it as it was fitted. The last learner
  must be able to continue, and the model must come from the same steps.
- A mistake in a column name is found before training, and names the step.
- Joining changes no operand, so several pipelines can share a beginning.
- Join steps collected in code with `steps.Aggregate((a, b) => a | b)`.
- `data.Folds(5, seed: 1)` gives the parts for cross-validation.
