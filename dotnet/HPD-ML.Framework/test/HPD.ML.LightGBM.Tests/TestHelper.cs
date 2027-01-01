namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class TestHelper
{
    /// <summary>Create a simple DataHandle with float[] features and float labels.</summary>
    internal static IDataHandle Data(float[][] features, float[] labels)
    {
        return Table.From(
            ("Features", features),
            ("Label", labels));
    }

    /// <summary>Create a DataHandle with scalar float features and float labels.</summary>
    internal static IDataHandle ScalarData(float[] features, float[] labels)
    {
        return Table.From(
            ("Features", features),
            ("Label", labels));
    }

    /// <summary>Create a simple two-leaf regression tree.</summary>
    internal static RegressionTree TwoLeafTree(
        int splitFeature, double threshold, double leftValue, double rightValue)
    {
        return new RegressionTree(
            numLeaves: 2,
            splitFeatures: [splitFeature],
            thresholds: [threshold],
            leftChild: [~0],   // leaf 0
            rightChild: [~1],  // leaf 1
            isCategoricalSplit: [false],
            categoricalValues: [null],
            missingValues: [MissingValueRoute.NaNAsZero],
            leafValues: [leftValue, rightValue]);
    }

    /// <summary>Create a single-leaf (stump) tree.</summary>
    internal static RegressionTree SingleLeafTree(double value)
    {
        return new RegressionTree(
            numLeaves: 1,
            splitFeatures: [],
            thresholds: [],
            leftChild: [],
            rightChild: [],
            isCategoricalSplit: [],
            categoricalValues: [],
            missingValues: [],
            leafValues: [value]);
    }

    /// <summary>Collect all values of a float column from a DataHandle.</summary>
    internal static List<float> CollectFloat(IDataHandle data, string column)
    {
        return data.Values<float>(column);
    }

    /// <summary>Collect all values of a bool column from a DataHandle.</summary>
    internal static List<bool> CollectBool(IDataHandle data, string column)
    {
        return data.Values<bool>(column);
    }

    /// <summary>Collect all values of a uint column from a DataHandle.</summary>
    internal static List<uint> CollectUint(IDataHandle data, string column)
    {
        return data.Values<uint>(column);
    }

    /// <summary>Collect all float[] values from a DataHandle column.</summary>
    internal static List<float[]> CollectFloatArray(IDataHandle data, string column)
    {
        return data.Values<float[]>(column);
    }

    internal static int CountRows(IDataHandle data)
    {
        return data.AllRows().Count;
    }
}
