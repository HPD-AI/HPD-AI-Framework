namespace HPD.ML.LightGBM.Tests;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.LightGBM.Native;

/// <summary>A booster kept alive after training, so that its own predictions can be compared with the managed ones.</summary>
internal sealed partial class NativeBooster : IDisposable
{
    private readonly SafeDatasetHandle _data;
    private readonly SafeBoosterHandle _booster;

    private NativeBooster(SafeDatasetHandle data, SafeBoosterHandle booster) => (_data, _booster) = (data, booster);

    /// <summary>Trains as LightGbmLearner does, with any extra LightGBM parameters.</summary>
    public static NativeBooster Train(
        IDataHandle train, LightGbmOptions options, string extraParameters = "")
    {
        string parameters = $"{options.ToParameterString()} {extraParameters}";
        using var threads = NativeThreads.Use(options.NumberOfThreads);
        var data = DatasetBuilder.Build(train, "Features", "Label", options.WeightColumn,
            options.Objective == LightGbmObjective.Ranking ? options.GroupColumn : null, options.CategoricalFeatureIndices, options.Objective, parameters);
        NativeHelper.Check(LightGbmApi.BoosterCreate(data.Handle, parameters, out nint handle));
        var booster = new SafeBoosterHandle(handle);
        for (int i = 0; i < options.NumberOfIterations; i++)
        {
            NativeHelper.Check(LightGbmApi.BoosterUpdateOneIter(booster.Handle, out int isFinished));
            if (isFinished != 0) break;
        }
        return new NativeBooster(data, booster);
    }

    public string ModelText() => NativeHelper.GetModelString(_booster);

    /// <summary>
    /// One array per row: the raw score, or the value after the objective's transformation. For a random forest
    /// LightGBM's raw score is the sum of the trees, though it transforms their average. This returns the average.
    /// </summary>
    public double[][] Predict(float[][] rows, bool raw, int iterations = -1)
    {
        int columns = rows[0].Length;
        float[] matrix = [.. rows.SelectMany(r => r)];
        var result = new double[rows.Length * 16];
        var matrixPin = GCHandle.Alloc(matrix, GCHandleType.Pinned);
        var resultPin = GCHandle.Alloc(result, GCHandleType.Pinned);
        try
        {
            // Predicting sets LightGBM's thread count too.
            using var threads = NativeThreads.Use(1);
            NativeHelper.Check(PredictForMat(_booster.Handle, matrixPin.AddrOfPinnedObject(), 0, rows.Length, columns, 1,
                raw ? 1 : 0, 0, iterations, "num_threads=1", out long length, resultPin.AddrOfPinnedObject()));
            double[][] predictions = [.. result.Take((int)length).Chunk((int)length / rows.Length)];
            string text = ModelText();
            if (raw && text.Contains("\naverage_output\n"))
            {
                int trees = text.Split("\nTree=").Length - 1;
                foreach (var row in predictions)
                    for (int c = 0; c < row.Length; c++)
                        row[c] /= trees / row.Length;
            }
            return predictions;
        }
        finally
        {
            matrixPin.Free();
            resultPin.Free();
        }
    }

    public void Dispose()
    {
        _booster.Dispose();
        _data.Dispose();
    }

    [LibraryImport("lib_lightgbm", EntryPoint = "LGBM_BoosterPredictForMat")]
    private static partial int PredictForMat(
        nint handle, nint data, int dataType, int nRow, int nCol, int isRowMajor, int predictType,
        int startIteration, int numIteration, [MarshalAs(UnmanagedType.LPUTF8Str)] string parameter,
        out long outLen, nint outResult);
}
