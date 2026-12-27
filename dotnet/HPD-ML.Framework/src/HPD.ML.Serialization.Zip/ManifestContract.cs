namespace HPD.ML.Serialization.Zip;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A model's contract as the manifest holds it.</summary>
internal static class ManifestContract
{
    // Each with its array type, so that no type is made while the program runs.
    private static readonly (Type Value, Type Array)[] Types =
    [
        (typeof(float), typeof(float[])), (typeof(double), typeof(double[])), (typeof(decimal), typeof(decimal[])),
        (typeof(bool), typeof(bool[])), (typeof(string), typeof(string[])), (typeof(sbyte), typeof(sbyte[])),
        (typeof(byte), typeof(byte[])), (typeof(short), typeof(short[])), (typeof(ushort), typeof(ushort[])),
        (typeof(int), typeof(int[])), (typeof(uint), typeof(uint[])), (typeof(long), typeof(long[])),
        (typeof(ulong), typeof(ulong[])), (typeof(DateTime), typeof(DateTime[])),
        (typeof(DateTimeOffset), typeof(DateTimeOffset[]))
    ];

    public static List<ManifestOperation> Write(ModelContract? contract)
        => contract is null
            ? throw new InvalidOperationException(
                "The model does not say what it takes, because one of its steps does not say which columns it reads. " +
                "A step of your own says so by implementing IRequiresColumns.")
            : [.. contract.Operations.Select(o => new ManifestOperation
            {
                Name = o.Name,
                Inputs = [.. o.Inputs.Columns.Select(Column)],
                Outputs = [.. o.Outputs.Columns.Select(Column)],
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

    private static ManifestColumn Column(IColumn column)
    {
        var clr = column.Type.ClrType;
        var value = clr.IsArray ? clr.GetElementType()! : clr;
        if (Types.All(t => t.Value != value))
            throw new InvalidOperationException(
                $"Column '{column.Name}' holds {clr.Name}, which cannot be written in a model file.");
        return new()
        {
            Name = column.Name,
            Type = value.Name,
            Array = clr.IsArray,
            Vector = column.Type.IsVector,
            Dimensions = column.Type.Dimensions?.ToList()
        };
    }

    private static Schema Schema(List<ManifestColumn>? columns)
        => new([.. (columns ?? throw Damaged("an operation has no columns")).Select(c =>
        {
            var (value, array) = Types.FirstOrDefault(t => t.Value.Name == c.Type);
            if (value is null)
                throw Damaged($"'{c.Type}' is not a type of column");
            return (IColumn)new Core.Column(
                c.Name ?? throw Damaged("a column has no name"),
                new FieldType(c.Array ? array : value, c.Vector, c.Dimensions?.ToArray()));
        })]);

    private static InvalidOperationException Damaged(string problem)
        => new($"The model file cannot be read: {problem}.");
}
