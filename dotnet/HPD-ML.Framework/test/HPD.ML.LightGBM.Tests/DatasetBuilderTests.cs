namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Core;

public class DatasetBuilderTests
{
    public static TheoryData<Array> Labels() =>
    [
        new[] { false, true, true },
        new[] { 0f, 1f, 1f },
        new[] { 0.0, 1.0, 1.0 },
        new[] { 0, 1, 1 },
        new[] { 0u, 1u, 1u },
    ];

    [Theory]
    [MemberData(nameof(Labels))]
    public void Materialize_ReadsScalarFeaturesAndAnyNumericLabel(Array labels)
    {
        var data = InMemoryDataHandle.FromColumns(
            ("X", new[] { 0.5, 1.5, 2.5 }), ("Label", labels), ("Weight", new[] { 1.0, 2.0, 3.0 }),
            ("Group", new[] { 7L, 7L, 8L }));

        var (matrix, read, weights, groups, rows, columns) =
            DatasetBuilder.Materialize(data, "X", "Label", "Weight", "Group");

        Assert.Equal([0.5f, 1.5f, 2.5f], matrix);
        Assert.Equal([0f, 1f, 1f], read);
        Assert.Equal([1f, 2f, 3f], weights!);
        Assert.Equal([2, 1], groups!);
        Assert.Equal((3, 1), (rows, columns));
    }
}
