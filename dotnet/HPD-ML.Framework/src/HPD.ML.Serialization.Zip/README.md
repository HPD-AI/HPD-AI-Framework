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

## Not saved

- `LambdaTransform` runs arbitrary delegates and cannot be saved. Metric transforms are not part of a model.
- The running state of time series transforms. A loaded one starts afresh, as the original does on every `Apply`.
