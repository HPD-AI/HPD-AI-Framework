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

## Quotes in CSV files

A field in quotes can hold separators and line breaks. A quote inside it is written as two:

```text
Id,Comment
1,"Good, but slow.
She said ""never again""."
```

A text in quotes is read exactly as it is, with the spaces around it. `""` is an empty text, and a field with nothing in
it is a missing one. `CsvWriter` writes them that way, so texts come back as they were saved.

Spaces between a closing quote and the separator do not count. Other text there belongs to the field, as in Excel and
pandas: `"a"b` is `ab`.

A quote that is never closed is an error that names the row it starts in.

## Use When

Use this package when you need this HPD ML capability.
