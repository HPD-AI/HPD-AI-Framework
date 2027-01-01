namespace HPD.ML.DataSources.Tests;

using System.Globalization;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public sealed class CsvRowContractTests : RowContractTests, IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    // A second column, so that a missing first one does not make an empty line.
    private CsvSource Open(string fields, DataType type, CsvOptions? options = null)
    {
        File.WriteAllText(_path, $"{Column},Other\n{fields}");
        return CsvSource.Open(_path, new DataSchema(new DataField(Column, type), new DataField("Other", DataType.Int32)), options);
    }

    protected override IDataHandle RowWith(object? value, DataType type)
        => Open($"{Convert.ToString(value, CultureInfo.InvariantCulture)},1\n", type);

    [Fact]
    public void MalformedText_IsAnError()
        => Assert.Contains("holds 'abc' in column 'V', which is not Float64",
            Assert.Throws<InvalidDataException>(() => Open("abc,1\n", DataType.Float64).ReadValues(Column)).Message);

    [Fact]
    public void AShortLine_LacksTheLaterColumns()
    {
        var source = Open("1\n", DataType.Int32);

        Assert.Equal([null], source.ReadValues("Other"));
    }

    [Fact]
    public void AMissingField_IsRefused_IfAskedFor()
        => Assert.Throws<InvalidOperationException>(
            () => Open(",1\n", DataType.Int32, new() { MissingValuePolicy = MissingValuePolicy.Error }).ReadValues(Column));
}

public sealed class JsonRowContractTests : RowContractTests, IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    private JsonSource Open(string json, Type type)
    {
        File.WriteAllText(_path, $"{{\"{Column}\":{json}}}");
        return JsonSource.Open(_path, new() { TypeHints = new Dictionary<string, Type> { [Column] = type } });
    }

    private static Type ClrType(DataType type) => type.Kind switch
    {
        DataKind.Bool => typeof(bool),
        DataKind.Int32 => typeof(int),
        DataKind.Int64 => typeof(long),
        DataKind.UInt8 => typeof(byte),
        DataKind.UInt32 => typeof(uint),
        DataKind.Float32 => typeof(float),
        DataKind.Float64 => typeof(double),
        DataKind.Decimal => typeof(decimal),
        _ => typeof(string)
    };

    protected override IDataHandle RowWith(object? value, DataType type)
        => Open(JsonSerializer.Serialize(value), ClrType(type));

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"4\"")]
    [InlineData("2.5")]
    [InlineData("[1]")]
    public void ValueThatDoesNotFitTheColumn_IsAnError(string json)
        => Assert.Throws<InvalidDataException>(() => Open(json, typeof(int)).ReadValues(Column));

    [Fact]
    public void AnArray_IsNeverAVector()
        => Assert.Throws<NotSupportedException>(() => Open("[1,2]", typeof(float[])));

    [Fact]
    public void PathThroughAScalar_IsAMissingValue()
    {
        File.WriteAllText(_path, "{\"a\":{\"b\":1}}\n{\"a\":1}");
        var source = JsonSource.Open(_path);

        Assert.Equal([1, null], source.ReadValues("a.b"));
    }
}
