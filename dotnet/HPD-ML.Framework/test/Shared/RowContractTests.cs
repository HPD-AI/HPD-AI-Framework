namespace HPD.ML.Tests.Shared;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using Xunit;

/// <summary>What every source of rows keeps to, for values that text formats can hold too.</summary>
public abstract class RowContractTests
{
    public const string Column = "V";

    /// <summary>One row with <paramref name="value"/> (null for missing) in <see cref="Column"/>, of the given type.</summary>
    protected abstract IDataHandle RowWith(object? value, DataType type);

    private static readonly object[] Values = [42, 42L, 42u, (byte)42, 1.5f, 0.1, 1.25m, true, "hello"];

    public static TheoryData<int> Cases => [.. Enumerable.Range(0, Values.Length)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void AValue_ComesBackAsWhatWasStored(int at)
    {
        object value = Values[at];
        var data = RowWith(value, DataType.From(value.GetType()));

        Assert.Equal(DataType.From(value.GetType()), data.Schema[Column].Type);
        object? read = Assert.Single(data.ReadValues(Column));
        Assert.Equal(value, read);
        Assert.Equal(value.GetType(), read!.GetType());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void NumbersRead_AsNumbersOfAnyType_AndTextDoesNot(int at)
    {
        object value = Values[at];
        var data = RowWith(value, DataType.From(value.GetType()));

        if (value is string)
        {
            Assert.Contains("'V' holds Text", Assert.Throws<InvalidOperationException>(() => data.ReadDoubles(Column)).Message);
            Assert.Throws<InvalidOperationException>(() => data.ReadSingles(Column));
            Assert.Throws<InvalidOperationException>(() => data.ReadFeatures(Column));
            Assert.Equal("hello", Assert.Single(data.ReadTexts(Column)));
            return;
        }
        double expected = value is bool ? 1 : Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, Assert.Single(data.ReadDoubles(Column)));
        Assert.Equal((float)expected, Assert.Single(data.ReadSingles(Column)));
        var features = data.ReadFeatures(Column);
        Assert.Equal((1, 1, (float)expected), (features.Rows, features.Width, features[0][0]));
        Assert.Throws<InvalidOperationException>(() => data.ReadTexts(Column));
    }

    [Fact]
    public void ATypedView_NeedsTheStoredType()
    {
        var data = RowWith(-1, DataType.Int32);
        using var table = data.ToTable();
        var batch = table.Batches[0];

        Assert.Equal(-1, batch.Column<int>(Column)[0]);
        Assert.Contains("holds Int32", Assert.Throws<InvalidOperationException>(() => { _ = batch.Column<uint>(Column).Length; }).Message);
        Assert.Throws<InvalidOperationException>(() => { _ = batch.Column<float>(Column).Length; });
        Assert.Throws<InvalidOperationException>(() => data.Where(new ColumnName<float>(Column) > 0f));
        // Yes or no is not guessed from another number.
        Assert.Contains("is -1, but yes or no", Assert.Throws<InvalidOperationException>(() => data.ReadYesNo(Column)).Message);
    }

    [Fact]
    public void AMissingColumn_IsNamed()
    {
        var data = RowWith(42, DataType.Int32);

        Assert.Contains("'Missing'", Assert.Throws<KeyNotFoundException>(() => data.ReadValues("Missing")).Message);
        Assert.Throws<KeyNotFoundException>(() => data.Select("Missing"));
    }

    [Theory]
    [InlineData(DataKind.Int32)]
    [InlineData(DataKind.Float32)]
    [InlineData(DataKind.Float64)]
    [InlineData(DataKind.Bool)]
    public void AMissingNumber_IsMissing_AndReadingItSaysWhere(DataKind kind)
    {
        var type = kind switch
        {
            DataKind.Int32 => DataType.Int32,
            DataKind.Float32 => DataType.Float32,
            DataKind.Bool => DataType.Bool,
            _ => DataType.Float64
        };
        var data = RowWith(null, type);

        Assert.Equal(type, data.Schema[Column].Type);
        Assert.Null(Assert.Single(data.ReadValues(Column)));
        Assert.Contains("Row 0 of 'V' has no value", Assert.Throws<InvalidOperationException>(() => data.ReadDoubles(Column)).Message);
        Assert.Throws<InvalidOperationException>(() => data.ReadFeatures(Column));
        Assert.Throws<InvalidOperationException>(() => data.ReadYesNo(Column));
        Assert.True(float.IsNaN(Assert.Single(data.ReadSingles(Column, MissingNumbers.NaN))));
        Assert.True(float.IsNaN(data.ReadFeatures(Column, MissingNumbers.NaN)[0][0]));
    }

    [Fact]
    public void MissingText_IsNullText()
    {
        var data = RowWith(null, DataType.Text);

        Assert.Null(Assert.Single(data.ReadTexts(Column)));
        Assert.Null(Assert.Single(data.ReadValues(Column)));
    }
}
