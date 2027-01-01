# HPD-ML-MulticlassClassification

Learns which one of several: small, medium or large; which species; which department an e-mail is for.

```bash
dotnet add package HPD-ML-MulticlassClassification
dotnet add package HPD-ML-Transforms         # prepares columns
dotnet add package HPD-ML-DataSources        # reads files
dotnet add package HPD-ML-Evaluation         # measures models
dotnet add package HPD-ML-Serialization-Zip  # saves models
```

## From a table to a model

Say that `shirts.csv` starts like this:

```text
Height,Weight,Size
158,55,small
176,71,medium
```

```csharp
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.MulticlassClassification;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

string[] sizes = ["small", "medium", "large"];
var numbers = new Dictionary<string, int> { ["small"] = 0, ["medium"] = 1, ["large"] = 2 };

var shirts = IDataHandle.LoadCsv("shirts.csv");
var (train, check) = shirts.Split(0.2, seed: 1);

var model = (ITransform.ValueToKey("Size", numbers)
    | ILearner.MeanVarianceNormalize("Height")
    | ILearner.MeanVarianceNormalize("Weight")
    | ITransform.Concatenate("Features", "Height", "Weight")
    | ILearner.MulticlassLogisticRegression("Size"))
    .Fit(train);

Console.WriteLine(model.Apply(check).MulticlassMetrics("Size").MicroAccuracy); // the share of right answers

model.Save("shirts.hpdml");
using var answer = IModel.Load("shirts.hpdml").PredictOne(("Height", 178), ("Weight", 74));
Console.WriteLine(sizes[answer.Column<uint>("PredictedLabel")[0]]);      // the most probable size
Console.WriteLine(string.Join(" ", answer.ReadFeatures("Score").Values));  // the probability of each size
```

## Which learner

| | `MulticlassLogisticRegression` | `NaiveBayes` |
| --- | --- | --- |
| What it learns | a weight for each feature and class | the mean and the spread of each feature in each class |
| Speed | many passes over the rows | one pass |
| Probabilities | good | often too sure, if features say nearly the same thing |
| Size of the features | normalize them first, or training may end too early | does not matter |

`LightGbmMulticlass` of HPD-ML-LightGBM finds more complicated rules. A `NeuralNetwork` with `classes` needs far more
examples. All of them add the same columns, so you can try each as the last step without another change.

## The label

Classes are whole numbers from 0. `ValueToKey` makes them from texts. How many there are is taken from the data. Then
every number from 0 to the largest must occur, so that a label that counts from 1, or that is an amount, is found out.

If a class may have no rows, set `NumberOfClasses`. The probability of such a class is always 0:

```csharp
ILearner.NaiveBayes("Size", options: new() { NumberOfClasses = 4 });
```

## Options

| Option | Meaning |
| --- | --- |
| `L2Regularization` | Logistic regression only: keeps the weights small, which helps with few rows. The default is 1, the same as `C = 1` in scikit-learn. A larger number keeps them smaller. |
| `MaxIterations` | Logistic regression only: how many steps it may take (default 100). `Progress` tells the loss after each. If it still falls at the end, normalize the features, or allow more steps. |
| `VarianceSmoothing` | Naive Bayes only: how forgiving it is of values that it has not seen in a class (default 1e-9). Try more, such as 0.01, if it is too sure. |

Features must be numbers: fill gaps with `ReplaceMissing` first.
