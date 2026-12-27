namespace HPD.ML.DataSources.Tests;

using System.Globalization;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public sealed class CsvRowContractTests : RowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
        => Read(Convert.ToString(value, CultureInfo.InvariantCulture)!, columnType);

    private static IRow Read(string field, Type columnType, CsvOptions? options = null)
    {
        var schema = new SchemaBuilder().AddColumn(ReadCase.Column, new FieldType(columnType)).Build();
        return new CsvRow(schema, [new(field.AsMemory(), IsQuoted: false)], options ?? new CsvOptions());
    }

    [Fact]
    public void MalformedText_IsIncompatible()
    {
        var row = Read("abc", typeof(double));

        Assert.False(row.TryGetValue<double>(ReadCase.Column, out _));
        Assert.Throws<InvalidCastException>(() => row.GetValue<double>(ReadCase.Column));
        Assert.Throws<InvalidCastException>(() => row.GetValue<object>(ReadCase.Column));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)] // the line is shorter than the header
    public void MissingField_KeepsTheColumnType(string? field)
    {
        var schema = new SchemaBuilder().AddColumn<int>(ReadCase.Column).Build();
        var row = new CsvRow(schema, field is null ? [] : [new(field.AsMemory(), IsQuoted: false)],
            new CsvOptions { MissingValuePolicy = MissingValuePolicy.DefaultValue });

        Assert.Equal(0f, row.GetValue<float>(ReadCase.Column));
        Assert.Equal(0, row.GetValue<object>(ReadCase.Column));
        Assert.False(row.TryGetValue<float[]>(ReadCase.Column, out _));
    }

    [Fact]
    public void MissingField_NaNPolicy_IntegerColumnReadAsFloat_IsNaN()
    {
        var row = Read("", typeof(int), new CsvOptions { MissingValuePolicy = MissingValuePolicy.NaN });

        Assert.Equal(float.NaN, row.GetValue<float>(ReadCase.Column));
        Assert.Equal(double.NaN, row.GetValue<double>(ReadCase.Column));
        Assert.Equal(0, row.GetValue<int>(ReadCase.Column));
        Assert.False(row.TryGetValue<float[]>(ReadCase.Column, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void MissingField_ErrorPolicy_ThrowsOnlyFromGetValue(string? field)
    {
        var schema = new SchemaBuilder().AddColumn<int>(ReadCase.Column).Build();
        var row = new CsvRow(schema, field is null ? [] : [new(field.AsMemory(), IsQuoted: false)],
            new CsvOptions { MissingValuePolicy = MissingValuePolicy.Error });

        Assert.False(row.TryGetValue<int>(ReadCase.Column, out _));
        Assert.Throws<InvalidOperationException>(() => row.GetValue<int>(ReadCase.Column));
    }

    [Fact]
    public void MissingText_ReadsAsNullText()
    {
        var row = Read("", typeof(string));

        Assert.Null(row.GetValue<string>(ReadCase.Column));
        Assert.Null(row.GetValue<object>(ReadCase.Column));
        Assert.False(row.TryGetValue<float>(ReadCase.Column, out _));
    }
}

public sealed class JsonRowContractTests : RowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
        => Read(JsonSerializer.Serialize(value), columnType);

    private static IRow Read(string json, Type columnType)
    {
        var schema = new SchemaBuilder().AddColumn(ReadCase.Column, new FieldType(columnType)).Build();
        var element = JsonDocument.Parse($"{{\"{ReadCase.Column}\":{json},\"Extra\":1}}").RootElement;
        return new JsonRow(schema, element, new JsonOptions());
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"4\"")]
    [InlineData("2.5")]
    [InlineData("[1]")]
    public void ValueThatDoesNotFitTheColumn_IsIncompatible(string json)
    {
        var row = Read(json, typeof(int));

        Assert.False(row.TryGetValue<int>(ReadCase.Column, out _));
        Assert.Throws<InvalidCastException>(() => row.GetValue<int>(ReadCase.Column));
        Assert.Throws<InvalidCastException>(() => row.GetValue<object>(ReadCase.Column));
    }

    [Fact]
    public void ArrayText_IsNeverAVector()
    {
        // Used to hand back the text itself, typed as float[].
        var row = Read("[1,2]", typeof(float[]));

        Assert.False(row.TryGetValue<float[]>(ReadCase.Column, out _));
        Assert.Throws<InvalidCastException>(() => row.GetValue<float[]>(ReadCase.Column));
    }

    [Fact]
    public void PropertyOutsideTheSchema_IsAMissingColumn()
    {
        var row = Read("1", typeof(int));

        Assert.False(row.TryGetValue<int>("Extra", out _));
        Assert.Throws<KeyNotFoundException>(() => row.GetValue<int>("Extra"));
    }

    [Fact]
    public void PathThroughAScalar_IsAMissingValue()
    {
        var schema = new SchemaBuilder().AddColumn<int>("a.b").Build();
        var row = new JsonRow(schema, JsonDocument.Parse("{\"a\":1}").RootElement, new JsonOptions());

        Assert.Equal(0, row.GetValue<int>("a.b"));
    }
}
