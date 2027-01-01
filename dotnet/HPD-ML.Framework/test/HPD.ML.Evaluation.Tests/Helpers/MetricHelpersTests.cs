namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class MetricHelpersTests
{
    private static T Read<T>(Array values, Func<HPD.ML.Abstractions.ColumnBatch, T[]> read)
    {
        using var data = Table.From((ReadOnlySpan<(string, Array)>)[("x", values)]);
        return Assert.Single(read(data.Batches[0]));
    }

    private static double Number(Array values) => Read(values, batch => batch.ReadDoubles("x"));

    private static int Class(Array values) => Read(values, batch => MetricHelpers.ReadClasses(batch, "x"));

    [Fact]
    public void ToDouble_FromFloat_Converts() => Assert.Equal(-1.5, Number(new[] { -1.5f }));

    [Fact]
    public void ToDouble_FromInt_Converts() => Assert.Equal(42.0, Number(new[] { 42 }));

    [Fact]
    public void AClass_IsAWholeNumberOfAnyType()
    {
        Assert.Equal(7, Class(new[] { 7u }));
        Assert.Equal(3, Class(new[] { 3f }));
        Assert.Equal(3, Class(new[] { 3.0 }));
        Assert.Equal(3, Class(new[] { 3L }));
        Assert.Equal(1, Class(new[] { true }));
    }

    [Fact]
    public void AFraction_IsNoClass()
        => Assert.Contains("2.7", Assert.Throws<InvalidOperationException>(() => Class(new[] { 2.7 })).Message);
}
