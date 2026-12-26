namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;

/// <summary>A whole-number column with a missing value, which only a floating-point column can hold as NaN.</summary>
public sealed class MissingWholeNumberTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    /// <summary>Id has every value. Age (int) and Size (long) each miss one. Flag is a bool with a missing value.</summary>
    private IDataHandle Load(string format, MissingValuePolicy policy, int scanRows = 0, Type? ageHint = null)
    {
        File.WriteAllText(_path, format switch
        {
            "csv" => "Id,Flag,Age,Size\n1,true,30,3000000000\n2,,,4\n3,false,40\n",
            "json" => """[{"Id":1,"Flag":true,"Age":30,"Size":3000000000},{"Id":2,"Age":null,"Size":4},{"Id":3,"Flag":false,"Age":40}]""",
            _ => """
                {"Id":1,"Flag":true,"Age":30,"Size":3000000000}
                {"Id":2,"Flag":null,"Size":4}
                {"Id":3,"Flag":false,"Age":40,"Size":null}
                """
        });
        var hints = ageHint is null ? null : new Dictionary<string, Type> { ["Age"] = ageHint };
        return format == "csv"
            ? CsvDataHandle.Create(_path, new CsvOptions { MissingValuePolicy = policy, InferenceScanRows = scanRows, TypeHints = hints })
            : JsonDataHandle.Create(_path, new JsonOptions { MissingValuePolicy = policy, InferenceScanRows = scanRows, TypeHints = hints });
    }

    private static Type TypeOf(IDataHandle data, string column) => data.Schema.FindByName(column)!.Type.ClrType;

    private static List<T> Read<T>(IDataHandle data, string column)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([column]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(column));
        return values;
    }

    public static TheoryData<string> Formats => ["csv", "json", "jsonl"];

    [Theory]
    [MemberData(nameof(Formats))]
    public void NaNPolicy_MakesTheColumnDouble_AndNaNSurvivesLoadingIntoMemory(string format)
    {
        var lazy = Load(format, MissingValuePolicy.NaN);
        foreach (var data in new[] { lazy, lazy.Materialize() })
        {
            Assert.Equal(typeof(double), TypeOf(data, "Age"));
            Assert.Equal([30, double.NaN, 40], Read<double>(data, "Age"));
            Assert.Equal([30.0, double.NaN, 40.0], Read<object>(data, "Age"));
            Assert.Equal([3_000_000_000, 4, double.NaN], Read<double>(data, "Size"));
            Assert.Equal(typeof(int), TypeOf(data, "Id")); // nothing is missing
            Assert.Equal([1, 2, 3], Read<int>(data, "Id"));
            Assert.Equal([true, false, false], Read<bool>(data, "Flag"));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void OtherPolicies_KeepWholeNumbers(string format)
    {
        foreach (var policy in new[] { MissingValuePolicy.DefaultValue, MissingValuePolicy.Error })
        {
            Assert.Equal(typeof(int), TypeOf(Load(format, policy), "Age"));
            Assert.Equal(typeof(long), TypeOf(Load(format, policy), "Size"));
        }
        Assert.Equal([30, 0, 40], Read<int>(Load(format, MissingValuePolicy.DefaultValue).Materialize(), "Age"));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void ATypeHint_AndTheScannedRows_Decide(string format)
    {
        Assert.Equal(typeof(int), TypeOf(Load(format, MissingValuePolicy.NaN, ageHint: typeof(int)), "Age"));
        Assert.Equal([30, float.NaN, 40], Read<float>(Load(format, MissingValuePolicy.NaN, ageHint: typeof(float)).Materialize(), "Age"));
        Assert.Equal(typeof(int), TypeOf(Load(format, MissingValuePolicy.NaN, scanRows: 1), "Age"));
        Assert.Equal(typeof(double), TypeOf(Load(format, MissingValuePolicy.NaN, scanRows: 2), "Age"));
    }
}
