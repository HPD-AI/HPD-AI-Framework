# HPD-ML-LightGBM

Gradient boosted trees for HPD ML: binary and multiclass classification, regression and ranking.
[LightGBM](https://github.com/lightgbm-org/LightGBM) trains the model, and managed code scores it.

## Install

```bash
dotnet add package HPD-ML-LightGBM
```

## Platforms

Training needs LightGBM's native library, and this package brings it for:

| Platform | Also needed |
| --- | --- |
| Windows x64 | the Visual C++ runtime |
| Linux x64 (glibc) | `libgomp.so.1`, for example `apt install libgomp1` |
| Linux Arm64 (glibc 2.17 or later) | nothing |
| macOS x64 | `libomp`, for example `brew install libomp` |
| macOS on Apple Silicon (12 or later) | nothing |

The x64 libraries come through the official [LightGBM](https://www.nuget.org/packages/LightGBM) package. The two Arm
libraries are built by HPD from LightGBM's source at the same release, 4.7.0, with LLVM's OpenMP runtime linked in; their
licences are in the package under `licenses/lightgbm`.

On any other platform, such as Windows on Arm or a musl Linux (Alpine), install or build LightGBM 4.7 yourself and put
its library next to your application: `lib_lightgbm.so` or `lib_lightgbm.dll`. Without the library, training throws a
`DllNotFoundException` that says so.

Scoring, saving and loading a trained model never use the native library, so they work on every platform.

## Use

```csharp
var learner = ILearner.LightGbmRegression("Label", "Features", new LightGbmOptions { NumberOfIterations = 200 });
var model = learner.Fit(data);
var predictions = model.Apply(data);
```

### Weights, groups and categories

Set these in `LightGbmOptions`:

| Option | Meaning |
| --- | --- |
| `WeightColumn` | How much each row counts. Weights are 0 or more. |
| `GroupColumn` | Ranking only: the query a row belongs to (default `GroupId`). Rows of a group must follow each other. |
| `CategoricalFeatureIndices` | The positions in the feature vector that hold a category code (0, 1, 2, ...) and not an amount. Missing values, NaN and negative codes, such as the -1 that `ValueToKey` gives an unknown value, are missing. |

```csharp
var cities = new Dictionary<string, int> { ["Paris"] = 0, ["Rome"] = 1, ["Oslo"] = 2 };
var learner = ITransform.ValueToKey("City", cities)
    | ITransform.Concatenate("Features", "Age", "Income", "City")
    | ILearner.LightGbmBinaryClassification("Left", options: new LightGbmOptions
    {
        WeightColumn = "Importance",
        CategoricalFeatureIndices = [2] // City
    });
```

A yes/no label is a `bool`, or 1 and 0. Classes are whole numbers from 0. Any other label is an error, and so is training
on rows that all have the same one.

Columns used only for training, such as weights and groups, are not needed to predict.

Cross-validation and tuning split a ranker by its groups. To keep test data apart yourself, do the same:

```csharp
var (train, test) = data.Split(0.2, SplitBy.Group("GroupId"), seed: 1);
```

### Validation and early stopping

```csharp
var (train, check) = data.Split(0.2, seed: 1);
var model = learner.Fit(train, validation: check);
```

| `EarlyStoppingRounds` | With validation data | Without |
| --- | --- | --- |
| not set | stops after 10 rounds without a better metric, and keeps the best round | trains every round |
| above 0 | stops after that many rounds, and keeps the best round | an error |
| 0 | trains and keeps every round | trains every round |

Training cannot continue from an existing model: `Fit(newData, from: oldModel)` throws.
