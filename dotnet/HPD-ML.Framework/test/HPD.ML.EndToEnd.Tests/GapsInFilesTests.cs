namespace HPD.ML.EndToEnd.Tests;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Transforms;

/// <summary>An empty number in a file is a gap and not a zero, without any setting.</summary>
public sealed class GapsInFilesTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    private IDataHandle Load(string format)
    {
        File.WriteAllText(_path, format == "csv"
            ? "Name,Age,Income\na,20,1.5\nb,,\nc,40,2.5\n"
            : """[{"Name":"a","Age":20,"Income":1.5},{"Name":"b","Age":null},{"Name":"c","Age":40,"Income":2.5}]""");
        return format == "csv" ? CsvSource.Open(_path) : JsonSource.Open(_path);
    }

    /// <summary>The column's values as numbers, and null where one is missing.</summary>
    private static List<float?> Read(IDataHandle data, string column)
        => [.. data.ReadValues(column).Select(v => v is null ? (float?)null : Convert.ToSingle(v, CultureInfo.InvariantCulture))];

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public void ReplaceMissing_FillsThem_WithTheMeanOfTheOthers(string format)
    {
        var data = Load(format);
        Assert.Equal([20, null, 40], Read(data, "Age"));

        var filled = (ILearner.ReplaceMissing("Age") | ILearner.ReplaceMissing("Income")).Fit(data).Apply(data);
        Assert.Equal([20, 30, 40], Read(filled, "Age"));
        Assert.Equal([1.5f, 2, 2.5f], Read(filled, "Income"));

        // The filled column holds plain numbers of its own type.
        using var rows = filled.ToTable();
        Assert.Equal(DataType.Int32, rows.Schema["Age"].Type);
        Assert.Equal(DataType.Float64, rows.Schema["Income"].Type);
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public void DropMissing_AndIndicateMissing_SeeThem(string format)
    {
        var data = Load(format);

        Assert.Equal([20, 40], Read(ITransform.DropMissing("Age").Apply(data), "Age"));
        Assert.Equal([0, 1, 0], Read(ITransform.IndicateMissing("Income").Apply(data), "Income_Missing"));
    }
}
