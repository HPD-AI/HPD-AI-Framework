# HPD-ML-Serialization-Zip

HPD ML Serialization Zip package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-Serialization-Zip
```

## Use

```csharp
model.Save("model.zip");
IModel loaded = IModel.Load("model.zip");
```

A save that fails leaves an existing file as it was. For streams, or parts of a model, use the serializer:

```csharp
new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
IModel loaded = new ZipSerializer().Load(new ZipFormat(), stream);
```

Every fitted model of an HPD.ML learner can be saved, alone or in a composed pipeline, and predicts
exactly the same after loading. `Load` only accepts a complete model. Something saved with
`SaveContent.LearnedParameters` or `SaveContent.PipelineTopology` is read with `LoadParameters` or
`LoadTransform`.

`Save` throws, without writing anything, if the model holds a type that has no codec. For a transform
or parameters type of your own, implement `IModelCodec<T>` and register it before both saving and loading:

```csharp
var serializer = new ZipSerializer();
serializer.RegisterTransformCodec(new LogScaleCodec());
model.Save("model.zip", serializer);

sealed class LogScaleCodec : IModelCodec<LogScaleTransform>
{
    public string TypeId => "acme.log-scale"; // stored in the file, so never change it
    public int Version => 1;
    public void Write(LogScaleTransform value, ModelWriter writer) => writer.Write(value.ColumnName);
    public LogScaleTransform Read(ModelReader reader) => new(reader.ReadString());
}
```

A model with a step from `HPD-ML-Images` or `HPD-ML-Text` needs that package in the program that loads it too. If it is
missing, loading says which one to add.

## What a model takes and gives

A model says which columns to give it and which it answers with, and the file keeps that:

```csharp
foreach (var operation in IModel.Load("model.zip").Contract!.Operations)
{
    Console.WriteLine(operation.Name);                                           // predict
    Console.WriteLine(string.Join(", ", operation.Inputs.Columns.Select(c => c.Name)));  // Size, Rooms
    Console.WriteLine(string.Join(", ", operation.Outputs.Columns.Select(c => c.Name))); // Score
}
```

A model may answer more than `predict`. It is asked by name, and the inputs and settings are checked first:

```csharp
var items = model.Invoke("recommend", users, new() { ["count"] = 20 });   // also "similar"
var next  = forecaster.Invoke("forecast", history, new() { ["horizon"] = 30 });
```

| Operation | Takes | Gives, one row for | Settings |
|---|---|---|---|
| `recommend` | the user column | each user: `Items`, `Scores`, `Known` | `count` (10), `includeSeen` (false) |
| `similar` | the item column | each item: `Items`, `Scores`, `Known` | `count` (10) |
| `forecast` | the history, in order | the whole history: `Forecast`, `LowerBound`, `UpperBound` | `horizon` (as fitted) |

`operation.Details` says what each input holds: a number, text, a file, or one of a set of values, which it lists. A call
that gives text where a number is needed is refused.

`Fit` also keeps a summary of the training data in `Contract.Reference`: how the values of each input and each answer are
spread. It is for noticing later that new data looks different. **It puts facts about your data in the model file**: the
bounds of ranges of numbers, and the values of columns that hold few, such as city names. Text that does not repeat is
kept as lengths only. Pictures and files are not summarized, nor are the answers of a model that takes them, or that cannot answer some of
its training rows.
To keep none of it:

```csharp
var model = learner.Fit(train, keepReference: false);
```

- The inputs are the columns that the steps read and do not make themselves. The label is not one of them.
- A step of your own says what it reads by implementing `IRequiresColumns`. A model with a step that does not has no
  contract (`Contract` is null) and cannot be saved.
- Files saved by an earlier version are not read. Train and save the model again.

## Not saved

- `LambdaTransform` runs arbitrary delegates and cannot be saved. Metric transforms are not part of a model.
- The running state of time series transforms. A loaded one starts afresh, as the original does on every `Apply`.
