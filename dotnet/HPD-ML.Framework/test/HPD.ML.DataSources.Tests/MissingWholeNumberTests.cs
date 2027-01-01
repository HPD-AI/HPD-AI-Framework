namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

/// <summary>A whole-number column with a missing value stays a column of whole numbers.</summary>
public sealed class MissingWholeNumberTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    /// <summary>Id has every value. Age (int) and Size (long) each miss one. Flag is a bool with a missing value.</summary>
    private IDataHandle Load(string format, MissingValuePolicy policy = MissingValuePolicy.Missing, int scanRows = 0, Type? ageHint = null)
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
            ? CsvSource.Open(_path, new CsvOptions { MissingValuePolicy = policy, InferenceScanRows = scanRows, TypeHints = hints })
            : JsonSource.Open(_path, new JsonOptions { MissingValuePolicy = policy, InferenceScanRows = scanRows, TypeHints = hints });
    }

    public static TheoryData<string> Formats => ["csv", "json", "jsonl"];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Gaps_AreMissing_AndTheColumnsStayWhole(string format)
    {
        var lazy = Load(format);
        using var table = lazy.ToTable();
        foreach (var data in new[] { lazy, table })
        {
            Assert.Equal([DataType.Int32, DataType.Bool, DataType.Int32, DataType.Int64], data.Schema.Fields.Select(f => f.Type));
            Assert.Equal([30, null, 40], data.Values<int?>("Age"));
            Assert.Equal([3_000_000_000, 4, null], data.Values<long?>("Size"));
            Assert.Equal([1, 2, 3], data.Values<int>("Id"));
            Assert.Equal([true, null, false], data.Values<bool?>("Flag"));
            Assert.Equal([30, double.NaN, 40], data.ReadDoubles("Age", MissingNumbers.NaN));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void TheErrorPolicy_RefusesGaps_ButNotWhileTypesAreFound(string format)
    {
        var data = Load(format, MissingValuePolicy.Error);

        Assert.Equal(DataType.Int32, data.Schema["Age"].Type);
        Assert.Equal([1, 2, 3], data.Values<int>("Id"));
        Assert.Contains("'Age'", Assert.Throws<InvalidOperationException>(() => data.Values<int?>("Age")).Message);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void ATypeHint_IsKept_AndGapsDoNotChangeATypeFoundFromSomeRows(string format)
    {
        Assert.Equal([30, null, 40], Load(format, ageHint: typeof(float)).Values<float?>("Age"));
        Assert.Equal(DataType.Int32, Load(format, scanRows: 1).Schema["Age"].Type);
        Assert.Equal(DataType.Int32, Load(format, scanRows: 2).Schema["Age"].Type);
    }
}
