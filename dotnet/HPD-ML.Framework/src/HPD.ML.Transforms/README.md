# HPD-ML-Transforms

HPD ML Transforms package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-Transforms
```

## Many numbers into a few: PCA

Some tables have many columns of numbers that say almost the same, such as the height, the arm length and the leg length of
people. Principal component analysis (PCA) finds the directions in which the rows really differ and gives each row one number per
direction. A few of these often stand for dozens of columns, so the next step learns faster and is less distracted by noise.

```csharp
using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.Transforms;

// Eight people. Height, arm and leg grow together; the shoe size is a bit more on its own.
var people = Table.From(
    ("Features", new float[][]
    {
        [160, 68, 74, 37], [165, 70, 77, 40], [170, 72, 79, 38], [174, 74, 81, 41],
        [178, 75, 83, 40], [183, 78, 85, 44], [187, 80, 88, 42], [192, 82, 90, 45]
    }),
    ("Label", new[] { false, false, false, false, true, true, true, true }));

var model = (ILearner.MeanVarianceNormalize("Features")                 // all on one scale
    | ILearner.Pca("Features", new() { Components = 2 })                // four numbers become two
    | ILearner.LogisticRegression())                                    // learns from the two
    .Fit(people);

var answer = model.PredictOne(("Features", new float[] { 180, 77, 84, 43 }));
Console.WriteLine(answer.Get<bool>("PredictedLabel"));

var pca = (PcaParameters)((PipelineParameters)model.Parameters).Learners[1];
Console.WriteLine($"The first component alone holds {pca.ExplainedVarianceRatio[0]:P0} of the differences.");
```

**Put `MeanVarianceNormalize` before it** unless all numbers are in the same unit. Otherwise a column with large numbers, such as an
income, decides everything.

Say how much to keep in one of two ways:

- `Components = 10`: ten numbers per row.
- `VarianceToKeep = 0.95`: as few numbers as keep 95 % of the differences between the rows. This is what happens if you say nothing.

`Whiten = true` scales every component to the same size. K-Means then no longer looks mostly at the first ones. Set it also
before learners that need numbers near 1, such as `OnlineGradientDescent`, `Sdca` and neural networks: the first components of
many columns are large. The third argument, `outputColumn`, keeps the old column and puts the result in a new one.

What the model has learned is in `PcaParameters`: `Components` has the weight of each input in each component, and
`ExplainedVarianceRatio` says how much each one holds. Components have no names. Their weights are the only hint at what they mean.

- Missing numbers (NaN) are an error in training. Use `ReplaceMissing` on their columns first. In prediction they give NaN.
- It needs at least two rows, and gives at most as many components as there are rows and values in a row.
- The rows need not fit in memory: they are then read again, with the same result. If there are more than 10,000 rows and
  also more than 10,000 values in each, set `Components`, to at most 1,000.
- The same data gives the same components every time. They do not depend on chance or on the number of cores.

## Speed

A step computes only its own new columns. All others are shared with its input and not copied. Rows are read and computed in
batches, several at once on all cores, and only a few are held at a time, so this also works on files that do not fit in memory.
`ToTable()` keeps the result in memory.

## Use When

Use this package when you need this HPD ML capability.
