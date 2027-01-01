namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class RowViewTests
{
    private static readonly ColumnName<int> Number = new("N");
    private static readonly ColumnName<float> Fraction = new("F");
    private static readonly ColumnName<string> Word = new("S");

    private static Table Row() => TestHelper.Data(("N", new[] { 42 }), ("F", new[] { 3.14f }), ("S", new[] { "hello" }));

    [Fact]
    public void Row_GivesEachColumnAsItsType()
    {
        using var data = Row();
        foreach (var row in data.Rows(Number, Fraction, Word))
        {
            Assert.Equal(42, row.Get(Number));
            Assert.Equal(3.14f, row.Get(Fraction));
            Assert.Equal("hello", row.Get(Word));
        }
        // A number read as a float is widened.
        Assert.Equal([42f], TestHelper.CollectFloat(data, "N"));
    }

    [Fact]
    public void Row_MissingColumn_Throws()
    {
        using var data = Row();
        Assert.Throws<KeyNotFoundException>(() =>
        {
            foreach (var row in data.Rows())
                row.Get(new ColumnName<int>("X"));
        });
    }
}
