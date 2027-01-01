# HPD-ML-Images

Photos as an ordinary column, for the neural networks of HPD ML.

```bash
dotnet add package HPD-ML-Images
dotnet add package HPD-ML-NeuralNetworks
dotnet add package HPD-ML-Transforms         # turns the number of a class back into its name
dotnet add package HPD-ML-Serialization-Zip  # saves models
```

## From a folder to a model

Put the photos of each class in a folder with its name:

```text
photos/cats/1.jpg
photos/cats/2.jpg
photos/dogs/1.jpg
```

```csharp
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Images;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;
using static HPD.ML.NeuralNetworks.Tensor;

var photos = IDataHandle.LoadImageFolder("photos", out var classes); // the columns File and Class
var (train, check) = photos.Split(0.2, seed: 1);

var model = (ITransform.LoadImage("File", width: 64, height: 64)     // the column Photo
    | ILearner.NeuralNetwork("Class", () => new PhotoNet(classes.Length), classes: classes.Length, features: ["Photo"])
    | ITransform.KeyToValue("PredictedLabel", classes))              // "cats" instead of 0
    .Fit(train, validation: check);

model.Save("photos.hpdml");
using var answer = IModel.Load("photos.hpdml").PredictOne(("File", "new.jpg"));
Console.WriteLine(answer.ReadTexts("PredictedLabel")[0]);
```

```csharp
public partial class PhotoNet(int classes) : Module
{
    readonly RandomFlip flip = new();
    readonly Conv2D edges = new(16), shapes = new(32);
    readonly Dense output = new(classes);

    protected override Tensor Compute(Tensor x)
    {
        x = x | flip;                    // while training, mirrors half of the photos
        x = MaxPool(x | edges | Relu, 4);  // finds patterns, and keeps the strongest of every 4 × 4
        x = MaxPool(x | shapes | Relu, 4); // patterns of patterns
        return x | Flatten | output;
    }
}
```

There is no graphics card support yet, so begin with small sizes such as 64 × 64, and hundreds or a few thousand photos.

## What `LoadImage` does

- It reads JPEG, PNG, WebP, GIF (the first picture) and BMP. It does not read HEIC, which iPhones can save. Convert those to JPEG.
- The column holds the name of a file, or a `byte[]` with what is in the file, for example from a web page. A name without a folder is
  looked for in the folder in which the program runs.
- A photo is turned upright if the camera was held on its side. Then it is scaled until it fills the size you ask for, and what sticks out
  at the sides is cut off. So nothing is stretched, but something at the very edge of a wide photo gets lost.
- You get red, green and blue × height × width, from 0 to 1. Where a photo is transparent, it is white.

Every photo goes through the same step when you train and when you predict, because it is part of the model.

## Memory

A photo is read when it is needed, on all cores. Before training, only the start of every file is read, to find those that are missing or are
not photos. If the photos to learn from, in the size you ask for, take less than an eighth of the memory of the computer, they stay in memory
after the first time. The same goes for those to validate with. Otherwise they are read again in every epoch. The result is the same.

If you need the numbers of the photos several times yourself, keep them with `ToTable()`: each read of `Photo` reads the files again.

## Without classes

`IDataHandle.LoadImageFolder("photos")` gives only the names, for photos to predict. To measure a model with other photos, use the same classes:
`IDataHandle.LoadImageFolder("test", classes)`. If a table says what is on each photo, or a price, load that table, for example with `LoadCsv`,
and give the column with the names to `LoadImage`.

## When you publish

On Linux the package brings what it needs, so there is nothing to install. It has files for many kinds of computers. Say which one you mean, and
your program takes only those: `dotnet publish -r linux-x64`.
