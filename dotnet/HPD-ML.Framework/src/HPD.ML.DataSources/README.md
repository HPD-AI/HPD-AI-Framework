# HPD-ML-DataSources

HPD ML DataSources package for HPD applications.

## Install

```bash
dotnet add package HPD-ML-DataSources
```

## Empty values

An empty number in a CSV or JSON file is read as NaN, which means that it is missing. `ILearner.ReplaceMissing("Age")`,
`ITransform.IndicateMissing("Age")` and `ITransform.DropMissing("Age")` find it. A column of whole numbers with gaps
becomes a column of `double`, because whole numbers have no NaN.

To read gaps as 0, or to refuse them, say so:

```csharp
var data = IDataHandle.LoadCsv("customers.csv", new() { MissingValuePolicy = MissingValuePolicy.Error });
```

## Use When

Use this package when you need this HPD ML capability.
