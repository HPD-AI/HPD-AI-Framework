namespace HPD.ML.LightGBM;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM.Native;

/// <summary>
/// Converts an IDataHandle into a native LightGBM Dataset.
/// Features are one row-major float matrix, in which a missing value is NaN, as LightGBM takes it.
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
        // One pass over the data for all columns.
        string?[] wanted = [featureColumn, labelColumn, weightColumn, groupColumn];
        using var table = data.ToTable(new() { Columns = [.. wanted.OfType<string>().Distinct()] }, ct);
        if (table.RowCount == 0)
            throw new InvalidOperationException("LightGBM cannot train or validate on data with no rows.");

        var features = table.ReadFeatures(featureColumn, MissingNumbers.NaN, ct: ct);
        var labels = table.ReadSingles(labelColumn, ct: ct);
        var weights = weightColumn is null ? null : table.ReadSingles(weightColumn, ct: ct);
        if (weights is not null)
        {
            int bad = Array.FindIndex(weights, w => !(w >= 0 && float.IsFinite(w)));
            if (bad >= 0)
                throw new InvalidOperationException(
                    $"Row {bad} of the weight column '{weightColumn}' is {weights[bad]}. A weight must be 0 or more, and finite.");
            if (weights.All(w => w == 0))
                throw new InvalidOperationException($"Every weight in '{weightColumn}' is 0, so there is nothing to learn from.");
        }
        var groups = groupColumn is null ? null : GroupSizes(table.ReadValues(groupColumn, ct), groupColumn);

        return (features.Values, labels, weights, groups, features.Rows, features.Width);
    }

    /// <summary>The number of rows of each group, whose rows must follow each other.</summary>
    private static int[] GroupSizes(object?[] column, string name)
    {
        var sizes = new List<int>();
        var seen = new HashSet<object>();
        for (int row = 0, start = 0; row < column.Length; row++)
        {
            var group = column[row]
                ?? throw new InvalidOperationException($"Row {row} of the group column '{name}' has no value.");
            if (row == start && !seen.Add(group))
                throw new InvalidOperationException(
                    $"The rows of group {group} in '{name}' do not follow each other: it starts again at " +
                    $"row {row}. Sort the data by group.");
            if (row + 1 == column.Length || !Equals(group, column[row + 1]))
            {
                sizes.Add(row + 1 - start);
                start = row + 1;
            }
        }
        return [.. sizes];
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
            throw YesNo.Wrong(wrong, labelColumn, labels[wrong]);
        if (isTraining && !labels.AsSpan().ContainsAnyExcept(labels[0]))
            throw YesNo.OnlyOneKind(labels[0] == 1, labelColumn);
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
