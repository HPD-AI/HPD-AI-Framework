namespace HPD.ML.Serialization.Zip;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A model's contract as the manifest holds it.</summary>
internal static class ManifestContract
{
    public static List<ManifestOperation> Write(ModelContract? contract)
        => contract is null
            ? throw new InvalidOperationException(
                "The model does not say what it takes, because one of its steps does not say which columns it reads. " +
                "A step of your own says so by implementing IRequiresColumns.")
            : [.. contract.Operations.Select(o => new ManifestOperation
            {
                Name = o.Name,
                Inputs = [.. o.Inputs.Fields.Select(f => Column(f.Name, f.Type))],
                Outputs = [.. o.Outputs.Fields.Select(f => Column(f.Name, f.Type))],
                Settings = [.. o.Settings.Select(Setting)],
                Stateful = o.Stateful,
                Details = [.. o.Details.Select(d => new ManifestDetail
                {
                    Column = d.Column,
                    Kind = d.Kind.ToString(),
                    Values = d.Values?.ToList()
                })]
            })];

    public static List<ManifestSummary>? WriteReference(ModelContract? contract)
        => contract?.Reference?.Select(s => new ManifestSummary
        {
            Column = s.Column,
            Output = s.Output,
            Rows = s.Rows,
            Missing = s.Missing,
            Of = s.Of.ToString(),
            Edges = [.. s.Edges],
            Values = [.. s.Values],
            Shares = [.. s.Shares]
        }).ToList();

    public static ModelContract Read(List<ManifestOperation>? operations, List<ManifestSummary>? reference)
    {
        if (operations is not { Count: > 0 })
            throw Damaged("it does not say what the model takes");
        return new(
            [.. operations.Select(o => new ModelOperation(
                o.Name ?? throw Damaged("an operation has no name"), Schema(o.Inputs), Schema(o.Outputs),
                [.. (o.Settings ?? []).Select(Setting)], o.Stateful)
            {
                Details = [.. (o.Details ?? []).Select(d => new InputDetail(
                    d.Column ?? throw Damaged("a detail names no column"), Named<ValueKind>(d.Kind), d.Values))]
            })],
            reference?.Select(s => new ColumnSummary(
                s.Column ?? throw Damaged("a summary names no column"), s.Output, s.Rows, s.Missing, Named<SummaryOf>(s.Of),
                s.Edges ?? [], s.Values ?? [], s.Shares ?? [])).ToList());
    }

    private static T Named<T>(string? name) where T : struct, Enum
        => Enum.TryParse(name, out T value) && Enum.IsDefined(value) ? value : throw Damaged($"'{name}' is not a kind");

    private static ManifestSetting Setting(OperationSetting setting) => new()
    {
        Name = setting.Name,
        Type = setting.Type == SettingType.YesNo ? "yesNo" : "wholeNumber",
        Default = Convert.ToString(setting.Default, CultureInfo.InvariantCulture),
        Min = setting.Min,
        Max = setting.Max
    };

    private static OperationSetting Setting(ManifestSetting setting)
    {
        string name = setting.Name ?? throw Damaged("a setting has no name");
        return setting.Type switch
        {
            "yesNo" when bool.TryParse(setting.Default, out bool yes) => new(name, SettingType.YesNo, yes),
            "wholeNumber" when int.TryParse(setting.Default, CultureInfo.InvariantCulture, out int number)
                => new(name, SettingType.WholeNumber, number, setting.Min, setting.Max),
            _ => throw Damaged($"the setting '{name}' cannot be read")
        };
    }

    // A type by its kind and what that kind needs. The values of a vector, list or the like are a column without a name.
    private static ManifestColumn Column(string? name, DataType type) => new()
    {
        Name = name,
        Type = type.Kind.ToString(),
        Unit = type.Kind is DataKind.Time or DataKind.Timestamp ? type.Unit.ToString() : null,
        TimeZone = type.TimeZone,
        Precision = type.Kind == DataKind.Decimal ? type.Precision : null,
        Scale = type.Kind == DataKind.Decimal ? type.Scale : null,
        Shape = type.Kind == DataKind.Vector ? [.. type.Shape] : null,
        Size = type.Kind == DataKind.Sparse ? type.Size : null,
        Element = type.Element is null ? null : Column(null, type.Element),
        Fields = type.Kind == DataKind.Struct ? [.. type.Fields.Select(f => Column(f.Name, f.Type))] : null,
        Categories = type.Categories is { } map ? [.. Enumerable.Range(0, map.Count).Select(i => map[i])] : null
    };

    private static DataSchema Schema(List<ManifestColumn>? columns)
        => new((columns ?? throw Damaged("an operation has no columns"))
            .Select(c => new DataField(c.Name ?? throw Damaged("a column has no name"), Type(c))).ToArray());

    private static DataType Type(ManifestColumn column)
    {
        var kind = Named<DataKind>(column.Type);
        try
        {
            return kind switch
            {
                DataKind.Bool => DataType.Bool,
                DataKind.Int8 => DataType.Int8,
                DataKind.Int16 => DataType.Int16,
                DataKind.Int32 => DataType.Int32,
                DataKind.Int64 => DataType.Int64,
                DataKind.UInt8 => DataType.UInt8,
                DataKind.UInt16 => DataType.UInt16,
                DataKind.UInt32 => DataType.UInt32,
                DataKind.UInt64 => DataType.UInt64,
                DataKind.Float16 => DataType.Float16,
                DataKind.Float32 => DataType.Float32,
                DataKind.Float64 => DataType.Float64,
                DataKind.Date => DataType.Date,
                DataKind.Uuid => DataType.Uuid,
                DataKind.Text => DataType.Text,
                DataKind.Bytes => DataType.Bytes,
                DataKind.Time => DataType.Time(Named<TimeUnit>(column.Unit)),
                DataKind.Timestamp => DataType.Timestamp(Named<TimeUnit>(column.Unit), column.TimeZone),
                DataKind.Decimal => DataType.Decimal(column.Precision ?? 0, column.Scale ?? 0),
                DataKind.Vector => DataType.Vector(Element(), column.Shape ?? []),
                DataKind.Sparse => DataType.Sparse(Element(), column.Size ?? 0),
                DataKind.List => DataType.List(Element()),
                DataKind.Large => DataType.Large(Element()),
                DataKind.Struct => DataType.Struct((column.Fields ?? throw Damaged("a struct has no fields"))
                    .Select(f => new DataField(f.Name ?? throw Damaged("a field has no name"), Type(f))).ToArray()),
                DataKind.Map => Element() is { Kind: DataKind.Struct, Fields.Count: 2 } entry
                    ? DataType.Map(entry.Fields[0].Type, entry.Fields[1].Type)
                    : throw Damaged("a map has no keys and values"),
                _ => DataType.Categorical(new CategoryMap(column.Categories ?? throw Damaged("a categorical column has no values")))
            };
        }
        catch (ArgumentException error)
        {
            throw Damaged($"the type of a column is not one: {error.Message.TrimEnd('.')}");
        }

        DataType Element() => Type(column.Element ?? throw Damaged($"a {kind} says nothing of its values"));
    }

    private static InvalidOperationException Damaged(string problem)
        => new($"The model file cannot be read: {problem}.");
}
