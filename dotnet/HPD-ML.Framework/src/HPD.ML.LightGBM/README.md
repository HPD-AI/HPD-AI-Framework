# HPD-ML-LightGBM

Gradient boosted trees for HPD ML: binary and multiclass classification, regression and ranking.
[LightGBM](https://github.com/lightgbm-org/LightGBM) trains the model, and managed code scores it.

## Install

```bash
dotnet add package HPD-ML-LightGBM
```

## Platforms

Training needs LightGBM's native library. It comes with this package through the official
[LightGBM](https://www.nuget.org/packages/LightGBM) package, for:

| Platform | Also needed |
| --- | --- |
| Windows x64 | the Visual C++ runtime |
| Linux x64 (glibc) | `libgomp.so.1`, for example `apt install libgomp1` |
| macOS x64 | `libomp`, for example `brew install libomp` |

On any other platform, such as Apple Silicon or Linux on ARM, install or build LightGBM yourself and put
its library next to your application: `lib_lightgbm.dylib`, `lib_lightgbm.so` or `lib_lightgbm.dll`.
Use version 4.7. Without the library, training throws a `DllNotFoundException` that says so.

Scoring, saving and loading a trained model never use the native library, so they work on every platform.

## Use

```csharp
var learner = ILearner.LightGbmRegression("Label", "Features", new LightGbmOptions { NumberOfIterations = 200 });
var model = learner.Fit(new LearnerInput(data));
var predictions = model.Transform.Apply(data);
```
