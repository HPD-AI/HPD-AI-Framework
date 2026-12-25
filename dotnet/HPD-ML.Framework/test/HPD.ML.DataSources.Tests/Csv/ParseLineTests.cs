namespace HPD.ML.DataSources.Tests;

public class ParseLineTests
{
    [Fact]
    public void Simple_CommaSeparated()
    {
        var result = CsvDataHandle.ParseLine("a,b,c", ',', '"');
        Assert.Equal(["a", "b", "c"], result);
    }

    [Fact]
    public void QuotedField_WithComma()
    {
        var result = CsvDataHandle.ParseLine("a,\"b,c\",d", ',', '"');
        Assert.Equal(["a", "b,c", "d"], result);
    }

    [Fact]
    public void QuotedField_EscapedQuote()
    {
        var result = CsvDataHandle.ParseLine("a,\"b\"\"c\",d", ',', '"');
        Assert.Equal(["a", "b\"c", "d"], result);
    }

    /// <summary>Text after the closing quote was once a field of its own, so that all later values were in the wrong column.</summary>
    [Theory]
    [InlineData("\"a\" ,b", "a")]
    [InlineData("\"a\"\t ,b", "a")]
    [InlineData("\"a,x\" ,b", "a,x")]
    [InlineData("\" a \" ,b", " a ")]
    [InlineData("\"a\"x,b", "ax")] // as Excel and pandas read it
    [InlineData("\"a\" \"x\",b", "a \"x\"")]
    public void QuotedField_WithTextAfterIt_IsOneField(string line, string first)
    {
        Assert.Equal([first, "b"], CsvDataHandle.ParseLine(line, ',', '"'));
        Assert.Equal(["b", first], CsvDataHandle.ParseLine("b," + line[..^2], ',', '"'));
    }

    [Fact]
    public void EmptyFields()
    {
        var result = CsvDataHandle.ParseLine("a,,c", ',', '"');
        Assert.Equal(["a", "", "c"], result);
    }

    [Fact]
    public void TrailingComma()
    {
        var result = CsvDataHandle.ParseLine("a,b,", ',', '"');
        Assert.Equal(["a", "b", ""], result);
    }

    [Fact]
    public void CustomSeparator()
    {
        var result = CsvDataHandle.ParseLine("a\tb\tc", '\t', '"');
        Assert.Equal(["a", "b", "c"], result);
    }
}
