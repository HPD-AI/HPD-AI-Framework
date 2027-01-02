namespace HPD.ML.LightGBM.Tests;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM.Native;

/// <summary>
/// A dataset into which the rows are pushed has the bins of one that LightGBM makes of the whole matrix at once.
/// </summary>
public sealed partial class PushedRowsTests
{
    private const int Width = 5;

    // More rows than LightGBM samples for its bins (200,000), and fewer.
    [NativeTheory]
    [InlineData(3_000, "")]
    [InlineData(230_000, "")]
    [InlineData(230_000, "seed=11")]
    [InlineData(20_000, "bin_construct_sample_cnt=1000 data_random_seed=5")]
    public void PushedRows_AreBinnedAsAWholeMatrixIs(int rows, string extra)
    {
        var random = new Random(3);
        var matrix = new float[rows * Width];
        var labels = new float[rows];
        for (int i = 0; i < rows; i++)
        {
            matrix[i * Width] = (float)random.NextDouble();
            matrix[i * Width + 1] = random.Next(10) == 0 ? float.NaN : (float)(random.NextDouble() * 100);
            matrix[i * Width + 2] = random.Next(5) == 0 ? (float)random.NextDouble() - 0.5f : 0; // mostly zero
            matrix[i * Width + 3] = random.Next(20);                                          // a category
            matrix[i * Width + 4] = i % 97 == 0 ? 1e-40f : random.Next(1000);                 // below what counts as 0
            labels[i] = matrix[i * Width] + matrix[i * Width + 2];
        }
        var options = new LightGbmOptions { NumberOfThreads = 1, CategoricalFeatureIndices = [3] };
        string parameters = $"{options.ToParameterString()} {extra}";
        using var threads = NativeThreads.Use(1);

        var data = Table.From(
            ("Features", ColumnData.From<float>(matrix, DataType.Vector(DataType.Float32, Width))),
            ("Label", ColumnData.From<float>(labels)));
        using var pushed = DatasetBuilder.Build(
            data, "Features", "Label", null, null, options.CategoricalFeatureIndices, options.Objective, parameters);
        using var whole = Whole(data.ReadFeatures("Features").Values, labels, parameters);

        Assert.Equal(Text(whole), Text(pushed));
    }

    private static SafeDatasetHandle Whole(float[] matrix, float[] labels, string parameters)
    {
        var pin = GCHandle.Alloc(matrix, GCHandleType.Pinned);
        var labelPin = GCHandle.Alloc(labels, GCHandleType.Pinned);
        try
        {
            NativeHelper.Check(CreateFromMat(pin.AddrOfPinnedObject(), 0, labels.Length, Width, 1, parameters, 0, out nint handle));
            NativeHelper.Check(LightGbmApi.DatasetSetField(handle, "label", labelPin.AddrOfPinnedObject(), labels.Length, 0));
            return new(handle);
        }
        finally
        {
            pin.Free();
            labelPin.Free();
        }
    }

    // All that LightGBM holds: the bins of each feature, and the bin of each value.
    private static string Text(SafeDatasetHandle dataset)
    {
        string file = Path.GetTempFileName();
        try
        {
            NativeHelper.Check(DumpText(dataset.Handle, file));
            return File.ReadAllText(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [LibraryImport("lib_lightgbm", EntryPoint = "LGBM_DatasetCreateFromMat")]
    private static partial int CreateFromMat(
        nint data, int dataType, int rows, int columns, int isRowMajor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string parameters, nint reference, out nint handle);

    [LibraryImport("lib_lightgbm", EntryPoint = "LGBM_DatasetDumpText")]
    private static partial int DumpText(nint handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string file);
}
