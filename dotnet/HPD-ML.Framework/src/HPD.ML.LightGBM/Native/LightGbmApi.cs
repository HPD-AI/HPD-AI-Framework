namespace HPD.ML.LightGBM.Native;

using System.Runtime.InteropServices;

/// <summary>
/// P/Invoke bindings to LightGBM's C API (c_api.h).
/// Only the subset needed for training, evaluation, and model export.
/// </summary>
internal static partial class LightGbmApi
{
    private const string LibName = "lib_lightgbm";

    // ── Error ──

    /// <summary>
    /// The message of the last failed call on this thread. LightGBM owns the buffer, so it is not marshalled
    /// as a string: the marshaller would free it.
    /// </summary>
    [LibraryImport(LibName, EntryPoint = "LGBM_GetLastError")]
    internal static partial nint GetLastError();

    // ── Dataset ──

    [LibraryImport(LibName, EntryPoint = "LGBM_GetSampleCount")]
    internal static partial int GetSampleCount(
        int numTotalRow,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string parameters,
        out int sampleCount);

    [LibraryImport(LibName, EntryPoint = "LGBM_SampleIndices")]
    internal static unsafe partial int SampleIndices(
        int numTotalRow,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string parameters,
        int* indices,         // as many as GetSampleCount says
        out int length);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetCreateFromSampledColumn")]
    internal static unsafe partial int DatasetCreateFromSampledColumn(
        nint* sampleData,     // for each column, its sampled values that are not 0
        nint* sampleIndices,  // and their places in the sample
        int nCol,
        int* numPerColumn,
        int numSampleRow,
        int numLocalRow,
        long numDistRow,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string parameters,
        out nint handle);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetCreateByReference")]
    internal static partial int DatasetCreateByReference(nint reference, long numTotalRow, out nint handle);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetPushRows")]
    internal static unsafe partial int DatasetPushRows(
        nint dataset,
        float* data,          // float* row-major matrix
        int dataType,         // 0 = float32
        int nRow,
        int nCol,
        int startRow);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetSetField")]
    internal static partial int DatasetSetField(
        nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string fieldName,
        nint fieldData,
        int numElement,
        int type);            // 0 = float32, 2 = int32

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetFree")]
    internal static partial int DatasetFree(nint handle);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetGetNumData")]
    internal static partial int DatasetGetNumData(nint handle, out int numData);

    [LibraryImport(LibName, EntryPoint = "LGBM_DatasetGetNumFeature")]
    internal static partial int DatasetGetNumFeature(nint handle, out int numFeature);

    // ── Booster (training) ──

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterCreate")]
    internal static partial int BoosterCreate(
        nint trainData,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string parameters,
        out nint handle);

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterAddValidData")]
    internal static partial int BoosterAddValidData(
        nint handle,
        nint validData);

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterUpdateOneIter")]
    internal static partial int BoosterUpdateOneIter(
        nint handle,
        out int isFinished);

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterGetEvalCounts")]
    internal static partial int BoosterGetEvalCounts(
        nint handle,
        out int outLen);

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterGetEval")]
    internal static partial int BoosterGetEval(
        nint handle,
        int dataIdx,          // 0 = train, 1+ = validation
        out int outLen,
        nint outResult);      // double*

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterSaveModelToString")]
    internal static partial int BoosterSaveModelToString(
        nint handle,
        int startIteration,
        int numIteration,     // 0 = all
        int featureImportanceType,
        long bufferLen,
        out long outLen,
        nint outStr);         // char*

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterFree")]
    internal static partial int BoosterFree(nint handle);

    // ── Feature importance ──

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterFeatureImportance")]
    internal static partial int BoosterFeatureImportance(
        nint handle,
        int numIteration,     // 0 = all
        int importanceType,   // 0 = split, 1 = gain
        nint outResult);      // double*

    [LibraryImport(LibName, EntryPoint = "LGBM_BoosterGetNumFeature")]
    internal static partial int BoosterGetNumFeature(
        nint handle,
        out int outNum);
}
