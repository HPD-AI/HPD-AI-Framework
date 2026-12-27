namespace HPD.ML.Tests.Shared;

using HPD.ML.Abstractions;
using Xunit;

/// <summary>One stored value, read as one type, and the outcome <see cref="IRow"/> promises.</summary>
public sealed class ReadCase
{
    private readonly string _name;
    private readonly Action<IRow> _assert;

    private ReadCase(string name, object? value, Type columnType, Action<IRow> assert)
    {
        _name = name;
        Value = value;
        ColumnType = columnType;
        _assert = assert;
    }

    public const string Column = "V";

    public object? Value { get; }
    public Type ColumnType { get; }

    public static ReadCase Reads<T>(object value, T expected)
        => new($"{Describe(value)} as {typeof(T).Name}", value, value.GetType(), row => Succeeds(row, expected));

    public static ReadCase Fails<T>(object value)
        => new($"{Describe(value)} is not {typeof(T).Name}", value, value.GetType(), Incompatible<T>);

    public static ReadCase NullReads<T>(Type columnType)
        => new($"null {columnType.Name} as {typeof(T).Name}", null, columnType, row => Succeeds<T?>(row, default));

    public static ReadCase NullFails<T>(Type columnType)
        => new($"null {columnType.Name} is not {typeof(T).Name}", null, columnType, Incompatible<T>);

    public void Check(IRow row) => _assert(row);

    public override string ToString() => _name;

    private static string Describe(object value)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{value.GetType().Name} {value}");

    private static void Succeeds<T>(IRow row, T expected)
    {
        Assert.Equal(expected, row.GetValue<T>(Column));
        Assert.True(row.TryGetValue<T>(Column, out var value));
        Assert.Equal(expected, value);
        // Assert.Equal compares boxed numbers by value; the box must have the promised type too.
        Assert.Equal((object?)expected?.GetType(), ((object?)value)?.GetType());
    }

    private static void Incompatible<T>(IRow row)
    {
        Assert.False(row.TryGetValue<T>(Column, out var value));
        Assert.Equal(default, value);
        var error = Assert.Throws<InvalidCastException>(() => row.GetValue<T>(Column));
        Assert.Contains("Column '", error.Message);
    }
}

/// <summary>The outcomes every row implementation shares, for values that text formats can hold too.</summary>
public abstract class RowContractTests
{
    /// <summary>A row of the implementation under test with <paramref name="value"/> in <see cref="ReadCase.Column"/>.</summary>
    protected abstract IRow RowWith(object? value, Type columnType);

    public static TheoryData<ReadCase> ScalarCases() =>
    [
        // Exact types
        ReadCase.Reads(42, 42),
        ReadCase.Reads(42L, 42L),
        ReadCase.Reads(42u, 42u),
        ReadCase.Reads((byte)42, (byte)42),
        ReadCase.Reads(1.5f, 1.5f),
        ReadCase.Reads(0.1, 0.1),
        ReadCase.Reads(1.25m, 1.25m),
        ReadCase.Reads(true, true),
        ReadCase.Reads("hello", "hello"),

        // object is the raw boxed value
        ReadCase.Reads<object>(42, 42),
        ReadCase.Reads<object>(1.5f, 1.5f),
        ReadCase.Reads<object>(0.1, 0.1),
        ReadCase.Reads<object>(true, true),
        ReadCase.Reads<object>("hello", "hello"),

        // Numeric to numeric
        ReadCase.Reads(0.1, 0.1f),
        ReadCase.Reads(1.5f, 1.5),
        ReadCase.Reads(1.25m, 1.25f),
        ReadCase.Reads(1.25m, 1.25),
        ReadCase.Reads(-3, -3f),
        ReadCase.Reads(-3, -3.0),
        ReadCase.Reads(-3, -3L),
        ReadCase.Reads(7L, 7),
        ReadCase.Reads(7u, 7),
        ReadCase.Reads(7, 7u),
        ReadCase.Reads(7, (byte)7),
        ReadCase.Reads(7f, 7),
        ReadCase.Reads(-7.0, -7L),
        ReadCase.Reads(7m, 7),
        ReadCase.Reads(16777217, 16777216f),            // nearest float
        ReadCase.Reads(9007199791611905L, 9007200328482816f), // nearest float, not nearest-of-nearest-double
        ReadCase.Reads(ulong.MaxValue, 18446744073709551616.0),
        ReadCase.Reads(9223372036854774784.0, 9223372036854774784L),

        // Numbers the target cannot represent
        ReadCase.Fails<int>(2.5),
        ReadCase.Fails<int>(2.5f),
        ReadCase.Fails<long>(2.5m),
        ReadCase.Fails<int>(3e9),
        ReadCase.Fails<int>(3000000000L),
        ReadCase.Fails<uint>(-1),
        ReadCase.Fails<ulong>(-1),
        ReadCase.Fails<byte>(256),
        ReadCase.Fails<long>(9223372036854775808.0),
        ReadCase.Fails<ulong>(18446744073709551616.0),
        ReadCase.Fails<float>(1e300),

        // bool reads as 0 or 1; no number reads as bool
        ReadCase.Reads(true, 1f),
        ReadCase.Reads(false, 0.0),
        ReadCase.Reads(true, 1),
        ReadCase.Fails<bool>(1),
        ReadCase.Fails<bool>(1f),

        // Text is only text
        ReadCase.Fails<float>("1.5"),
        ReadCase.Fails<int>("abc"),
        ReadCase.Fails<bool>("true"),
        ReadCase.Fails<string>(42),
        ReadCase.Fails<string>(1.5),
        ReadCase.Fails<string>(true),

        // Scalars are not vectors
        ReadCase.Fails<float[]>(1.5f),
        ReadCase.Fails<float[]>(1.5),
        ReadCase.Fails<float[]>("hello"),
        ReadCase.Fails<string[]>("hello"),
    ];

    [Theory]
    [MemberData(nameof(ScalarCases), DisableDiscoveryEnumeration = true)]
    public void Scalar(ReadCase read) => read.Check(RowWith(read.Value, read.ColumnType));

    [Fact]
    public void MissingColumn_ThrowsKeyNotFound_OrReturnsFalse()
    {
        var row = RowWith(42, typeof(int));

        Assert.Throws<KeyNotFoundException>(() => row.GetValue<int>("Missing"));
        Assert.Throws<KeyNotFoundException>(() => row.GetValue<object>("Missing"));
        Assert.False(row.TryGetValue<int>("Missing", out _));
        Assert.False(row.TryGetValue<float[]>("Missing", out _));
        Assert.False(row.TryGetValue<object>("Missing", out _));
    }

    [Fact]
    public void RefStruct_IsIncompatible()
    {
        var row = RowWith(1.5f, typeof(float));

        Assert.False(row.TryGetValue<ReadOnlySpan<float>>(ReadCase.Column, out var span));
        Assert.True(span.IsEmpty);
        Assert.Throws<InvalidCastException>(() => { row.GetValue<ReadOnlySpan<float>>(ReadCase.Column); });
        Assert.False(row.TryGetValue<ReadOnlySpan<float>>("Missing", out _));
    }
}

/// <summary>The further cases of rows that hold CLR values rather than text.</summary>
public abstract class BoxedRowContractTests : RowContractTests
{
    private static readonly float[] Vector = [1f, 2f];
    private static readonly DateTime Date = new(2026, 1, 2);

    public static TheoryData<ReadCase> BoxedCases() =>
    [
        ReadCase.Reads(Vector, Vector),
        ReadCase.Reads<object>(Vector, Vector),
        ReadCase.Reads(Date, Date),
        ReadCase.Reads(DayOfWeek.Friday, DayOfWeek.Friday),
        ReadCase.Reads(double.NaN, float.NaN),
        ReadCase.Reads(double.PositiveInfinity, float.PositiveInfinity),
        ReadCase.Fails<int>(double.NaN),
        ReadCase.Fails<long>(float.PositiveInfinity),

        ReadCase.Fails<float>(Vector),
        ReadCase.Fails<int>(Vector),
        ReadCase.Fails<double[]>(Vector),
        ReadCase.Fails<string>(Vector),
        ReadCase.Fails<int>(DayOfWeek.Friday),
        ReadCase.Fails<DayOfWeek>(5),
        ReadCase.Fails<long>(Date),
        // The runtime itself lets int[] pass for uint[], which would reinterpret the sign bit.
        ReadCase.Fails<uint[]>(new[] { -1 }),
        ReadCase.Fails<IReadOnlyList<uint>>(new[] { -1 }),

        ReadCase.NullReads<object>(typeof(string)),
        ReadCase.NullReads<string>(typeof(string)),
        ReadCase.NullFails<float>(typeof(string)),
        ReadCase.NullFails<float[]>(typeof(float[])),
    ];

    [Theory]
    [MemberData(nameof(BoxedCases), DisableDiscoveryEnumeration = true)]
    public void Boxed(ReadCase read) => read.Check(RowWith(read.Value, read.ColumnType));
}
