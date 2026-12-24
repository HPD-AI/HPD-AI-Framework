namespace HPD.ML.LightGBM;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.LightGBM.Native;

/// <summary>
/// Converts an IDataHandle into a native LightGBM Dataset.
/// Materializes features as a row-major float[] matrix and sets label/weight/group fields.
/// </summary>
internal static class DatasetBuilder
{
    internal static SafeDatasetHandle Build(
        IDataHandle data,
        string featureColumn,
        string labelColumn,
        string? weightColumn,
        string? groupColumn,
        IReadOnlyList<int>? categoricalFeatures,
        LightGbmObjective objective,
        string parameterString,
        SafeDatasetHandle? reference = null,
        CancellationToken ct = default)
    {
        var (matrix, labels, weights, groups, nRows, nCols) =
            Materialize(data, featureColumn, labelColumn, weightColumn, groupColumn, ct);
        CheckCategories(matrix, nCols, categoricalFeatures ?? [], featureColumn);
        if (objective == LightGbmObjective.Multiclass)
            CheckClasses(labels, labelColumn, isTraining: reference is null);
        else if (objective == LightGbmObjective.Binary)
            CheckYesNo(labels, labelColumn, isTraining: reference is null);

        if (reference is not null)
        {
            // LightGBM does not check this. It would read beyond the end of a narrower matrix.
            NativeHelper.Check(LightGbmApi.DatasetGetNumFeature(reference.Handle, out int expected));
            if (nCols != expected)
                throw new InvalidOperationException(
                    $"'{featureColumn}' has {nCols} values per row in the validation data, but {expected} in the training data.");
        }

        var matrixPin = GCHandle.Alloc(matrix, GCHandleType.Pinned);
        try
        {
            NativeHelper.Check(LightGbmApi.DatasetCreateFromMat(
                matrixPin.AddrOfPinnedObject(),
                dataType: 0,  // float32
                nRow: nRows,
                nCol: nCols,
                isRowMajor: 1,
                parameters: parameterString,
                reference: reference?.Handle ?? nint.Zero,
                out var handle));

            var dataset = new SafeDatasetHandle(handle);
            try
            {
                SetFloatField(dataset, "label", labels);

                if (weights is not null)
                    SetFloatField(dataset, "weight", weights);

                if (groups is not null)
                    SetIntField(dataset, "group", groups);

                return dataset;
            }
            catch
            {
                dataset.Dispose();
                throw;
            }
        }
        finally
        {
            matrixPin.Free();
        }
    }

    internal static (float[] matrix, float[] labels, float[]? weights, int[]? groups,
                     int nRows, int nCols) Materialize(
        IDataHandle data,
        string featureColumn,
        string labelColumn,
        string? weightColumn,
        string? groupColumn,
        CancellationToken ct = default)
    {
        var featureRows = new List<float[]>();
        var labelList = new List<float>();
        var weightList = weightColumn is not null ? new List<float>() : null;
        var groupList = groupColumn is not null ? new List<int>() : null;
        var groups = new HashSet<object>();

        // Determine needed columns
        var columns = new List<string> { featureColumn, labelColumn };
        if (weightColumn is not null) columns.Add(weightColumn);
        if (groupColumn is not null) columns.Add(groupColumn);

        using var cursor = data.GetCursor(columns);
        object? lastGroup = null;
        int currentGroupSize = 0;

        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var row = cursor.Current;

            // Extract features — try float[] first, then single scalar
            if (row.TryGetValue<float[]>(featureColumn, out var featureArray))
                featureRows.Add(featureArray);
            else
                featureRows.Add([row.GetValue<float>(featureColumn)]);

            if (featureRows[^1].Length != featureRows[0].Length)
                throw new InvalidOperationException(
                    $"Row {featureRows.Count - 1} of '{featureColumn}' has {featureRows[^1].Length} values, " +
                    $"but the first row has {featureRows[0].Length}.");

            labelList.Add(row.GetValue<float>(labelColumn));

            if (weightList is not null)
            {
                float weight = row.GetValue<float>(weightColumn!);
                if (!(weight >= 0 && float.IsFinite(weight)))
                    throw new InvalidOperationException(
                        $"Row {weightList.Count} of the weight column '{weightColumn}' is {weight}. A weight must be 0 or more, and finite.");
                weightList.Add(weight);
            }

            if (groupList is not null)
            {
                var group = row.GetValue<object?>(groupColumn!) ?? throw new InvalidOperationException(
                    $"Row {labelList.Count - 1} of the group column '{groupColumn}' has no value.");
                if (!Equals(group, lastGroup))
                {
                    if (!groups.Add(group))
                        throw new InvalidOperationException(
                            $"The rows of group {group} in '{groupColumn}' do not follow each other: it starts again at " +
                            $"row {labelList.Count - 1}. Sort the data by group.");
                    if (currentGroupSize > 0)
                        groupList.Add(currentGroupSize);
                    currentGroupSize = 1;
                    lastGroup = group;
                }
                else
                {
                    currentGroupSize++;
                }
            }
        }

        if (groupList is not null && currentGroupSize > 0)
            groupList.Add(currentGroupSize);

        int nRows = featureRows.Count;
        if (nRows == 0)
            throw new InvalidOperationException("LightGBM cannot train or validate on data with no rows.");
        if (weightList is not null && weightList.All(w => w == 0))
            throw new InvalidOperationException($"Every weight in '{weightColumn}' is 0, so there is nothing to learn from.");
        int nCols = featureRows[0].Length;

        // Flatten to row-major
        var matrix = new float[checked(nRows * nCols)];
        for (int i = 0; i < nRows; i++)
            Array.Copy(featureRows[i], 0, matrix, i * nCols, nCols);

        return (matrix, labelList.ToArray(), weightList?.ToArray(),
                groupList?.ToArray(), nRows, nCols);
    }

    /// <summary>
    /// LightGBM cuts fractions off, so that different values would become one category. It takes negative ones as missing.
    /// </summary>
    private static void CheckCategories(float[] matrix, int nCols, IReadOnlyList<int> categoricalFeatures, string featureColumn)
    {
        const float largest = 1 << 24; // above this, float cannot hold every whole number

        foreach (int feature in categoricalFeatures)
        {
            if (feature < 0 || feature >= nCols)
                throw new InvalidOperationException(
                    $"There is no categorical feature {feature}: '{featureColumn}' has {nCols} values per row, counted from 0.");
            for (int i = feature; i < matrix.Length; i += nCols)
            {
                float value = matrix[i];
                if (!float.IsNaN(value) && !(MathF.Abs(value) <= largest && value == MathF.Truncate(value)))
                    throw new InvalidOperationException(
                        $"Row {i / nCols} of '{featureColumn}' has {value} for categorical feature {feature}. " +
                        "A category must be a whole number up to 16777216, or NaN or negative if it is missing.");
            }
        }
    }

    /// <summary>
    /// LightGBM cuts fractions off, and trains on rows of a single class without a word. It reports a class outside its
    /// range by itself.
    /// </summary>
    private static void CheckClasses(float[] labels, string labelColumn, bool isTraining)
    {
        for (int i = 0; i < labels.Length; i++)
            if (!float.IsInteger(labels[i]))
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Row {i} of the label '{labelColumn}' is {labels[i]}, but a class is a whole number from 0. ") +
                    "Use ValueToKey to number the classes, or LightGbmRegression if the label is an amount.");
        if (isTraining && !labels.AsSpan().ContainsAnyExcept(labels[0]))
            throw new InvalidOperationException(
                $"Every row of the label '{labelColumn}' has class {labels[0]}. There must be rows of at least two classes to learn what tells them apart.");
    }

    /// <summary>LightGBM takes every number above 0 as yes, and all others and NaN as no.</summary>
    private static void CheckYesNo(float[] labels, string labelColumn, bool isTraining)
    {
        if (labels.AsSpan().IndexOfAnyExcept(0, 1) is >= 0 and var wrong)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"Row {wrong} of the label '{labelColumn}' is {labels[wrong]}, but a yes/no label is true or false, or 1 or 0. ") +
                "Convert the column or drop such rows first. For more than two classes use LightGbmMulticlass.");
        if (isTraining && !labels.AsSpan().ContainsAnyExcept(labels[0]))
            throw new InvalidOperationException(
                $"Every row of the label '{labelColumn}' is {(labels[0] == 1 ? "yes" : "no")}. There must be rows of both kinds to learn what tells them apart.");
    }

    private static void SetFloatField(SafeDatasetHandle handle, string name, float[] values)
    {
        var pinned = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            NativeHelper.Check(LightGbmApi.DatasetSetField(
                handle.Handle, name, pinned.AddrOfPinnedObject(), values.Length, type: 0));
        }
        finally { pinned.Free(); }
    }

    private static void SetIntField(SafeDatasetHandle handle, string name, int[] values)
    {
        var pinned = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            NativeHelper.Check(LightGbmApi.DatasetSetField(
                handle.Handle, name, pinned.AddrOfPinnedObject(), values.Length, type: 2));
        }
        finally { pinned.Free(); }
    }
}
