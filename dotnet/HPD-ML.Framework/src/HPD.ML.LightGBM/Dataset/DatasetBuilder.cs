namespace HPD.ML.LightGBM;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM.Native;

/// <summary>
/// Converts an IDataHandle into a native LightGBM Dataset. The rows are pushed into it in stretches, so that the
/// features are never held as a whole. The bins are found on the rows that LightGBM would sample from a whole matrix,
/// so they are the ones it would find there.
/// </summary>
internal static class DatasetBuilder
{
    private const double Zero = 1e-35f; // LightGBM's kZeroThreshold: values nearer 0 are not listed in a sample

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
        bool isTraining = reference is null;
        var classes = new Classes(labelColumn, objective);
        using var rows = LightGbmRows.Read(
            data, featureColumn, labelColumn, weightColumn, groupColumn,
            (block, labels) =>
            {
                CheckCategories(block, categoricalFeatures ?? [], featureColumn);
                classes.Add(labels, block.First);
            },
            ct);
        if (isTraining)
            classes.CheckSeveral();

        if (reference is not null)
        {
            // LightGBM does not check this. It would read beyond the end of a narrower matrix.
            NativeHelper.Check(LightGbmApi.DatasetGetNumFeature(reference.Handle, out int expected));
            if (rows.Width != expected)
                throw new InvalidOperationException(
                    $"'{featureColumn}' has {rows.Width} values per row in the validation data, but {expected} in the training data.");
        }

        nint handle;
        if (reference is null)
            handle = FromSample(rows, parameterString);
        else
            NativeHelper.Check(LightGbmApi.DatasetCreateByReference(reference.Handle, rows.Rows, out handle));

        var dataset = new SafeDatasetHandle(handle);
        try
        {
            Push(dataset, rows, ct);
            SetFloatField(dataset, "label", rows.Labels);

            if (rows.Weights is not null)
                SetFloatField(dataset, "weight", rows.Weights);

            if (rows.Groups is not null)
                SetIntField(dataset, "group", rows.Groups);

            return dataset;
        }
        catch
        {
            dataset.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The rows of the data, checked. <c>var (matrix, labels, weights, groups, rows, width) = …</c> gives all of it at once.
    /// </summary>
    internal static LightGbmRows Materialize(
        IDataHandle data,
        string featureColumn,
        string labelColumn,
        string? weightColumn,
        string? groupColumn,
        CancellationToken ct = default)
        => LightGbmRows.Read(data, featureColumn, labelColumn, weightColumn, groupColumn, null, ct);

    /// <summary>
    /// An empty dataset of the size of the rows, with its bins found on a sample of them: the rows that LightGBM itself
    /// samples, and of each feature the values that are not 0, with their places in the sample.
    /// </summary>
    private static unsafe nint FromSample(LightGbmRows rows, string parameterString)
    {
        NativeHelper.Check(LightGbmApi.GetSampleCount(rows.Rows, parameterString, out int most));
        var places = new int[most];
        int count;
        fixed (int* at = places)
            NativeHelper.Check(LightGbmApi.SampleIndices(rows.Rows, parameterString, at, out count));
        var sample = rows.Gather(places.AsSpan(0, count));

        int width = rows.Width;
        var lengths = new int[width];
        for (int i = 0; i < sample.Length; i++)
            if (Listed(sample[i]))
                lengths[i % width]++;

        // One block for all features, each from where the one before it ends.
        long total = lengths.Sum(l => (long)l);
        var values = GC.AllocateUninitializedArray<double>(checked((int)total), pinned: true);
        var indices = GC.AllocateUninitializedArray<int>(values.Length, pinned: true);
        var valueStarts = new nint[width];
        var indexStarts = new nint[width];
        var next = new int[width];
        for (int f = 0, from = 0; f < width; from += lengths[f++])
        {
            next[f] = from;
            valueStarts[f] = (nint)Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(values), from));
            indexStarts[f] = (nint)Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(indices), from));
        }
        for (int row = 0, i = 0; row < count; row++)
            for (int f = 0; f < width; f++, i++)
                if (Listed(sample[i]))
                {
                    int to = next[f]++;
                    values[to] = sample[i];
                    indices[to] = row;
                }

        fixed (nint* value = valueStarts, index = indexStarts)
        fixed (int* length = lengths)
        {
            NativeHelper.Check(LightGbmApi.DatasetCreateFromSampledColumn(
                value, index, width, length, count, rows.Rows, rows.Rows, parameterString, out nint handle));
            GC.KeepAlive(values);
            GC.KeepAlive(indices);
            return handle;
        }

        static bool Listed(float value) => Math.Abs((double)value) > Zero || float.IsNaN(value);
    }

    private static unsafe void Push(SafeDatasetHandle dataset, LightGbmRows rows, CancellationToken ct)
    {
        foreach (var block in rows.Features())
        {
            ct.ThrowIfCancellationRequested();
            fixed (float* values = block.Values)
                NativeHelper.Check(LightGbmApi.DatasetPushRows(
                    dataset.Handle, values, dataType: 0, block.Count, block.Width, block.First));
        }
    }

    /// <summary>
    /// LightGBM cuts fractions off, so that different values would become one category. It takes negative ones as missing.
    /// </summary>
    private static void CheckCategories(RowBlock<byte> block, IReadOnlyList<int> categoricalFeatures, string featureColumn)
    {
        const float largest = 1 << 24; // above this, float cannot hold every whole number

        var matrix = block.Values;
        int width = block.Width;
        foreach (int feature in categoricalFeatures)
        {
            if (feature < 0 || feature >= width)
                throw new InvalidOperationException(
                    $"There is no categorical feature {feature}: '{featureColumn}' has {width} values per row, counted from 0.");
            for (int i = feature; i < matrix.Length; i += width)
            {
                float value = matrix[i];
                if (!float.IsNaN(value) && !(MathF.Abs(value) <= largest && value == MathF.Truncate(value)))
                    throw new InvalidOperationException(
                        $"Row {block.First + i / width} of '{featureColumn}' has {value} for categorical feature {feature}. " +
                        "A category must be a whole number up to 16777216, or NaN or negative if it is missing.");
            }
        }
    }

    /// <summary>
    /// What a classification needs of the labels. LightGBM cuts fractions off, and trains on rows of a single class
    /// without a word. It reports a class outside its range by itself. It takes every number above 0 as yes, and all
    /// others and NaN as no.
    /// </summary>
    private sealed class Classes(string labelColumn, LightGbmObjective objective)
    {
        private float? _first;
        private bool _several;

        public void Add(float[] labels, int firstRow)
        {
            if (objective == LightGbmObjective.Multiclass)
            {
                for (int i = 0; i < labels.Length; i++)
                    if (!float.IsInteger(labels[i]))
                        throw new InvalidOperationException(FormattableString.Invariant(
                            $"Row {firstRow + i} of the label '{labelColumn}' is {labels[i]}, but a class is a whole number from 0. ") +
                            "Use ValueToKey to number the classes, or LightGbmRegression if the label is an amount.");
            }
            else if (objective == LightGbmObjective.Binary)
            {
                if (labels.AsSpan().IndexOfAnyExcept(0, 1) is >= 0 and var wrong)
                    throw YesNo.Wrong(firstRow + wrong, labelColumn, labels[wrong]);
            }
            else
                return;
            if (labels.Length > 0)
            {
                _first ??= labels[0];
                _several |= labels.AsSpan().ContainsAnyExcept(_first.Value);
            }
        }

        public void CheckSeveral()
        {
            if (_several || _first is not { } only)
                return;
            throw objective == LightGbmObjective.Binary
                ? YesNo.OnlyOneKind(only == 1, labelColumn)
                : new InvalidOperationException(
                    $"Every row of the label '{labelColumn}' has class {only}. There must be rows of at least two classes to learn what tells them apart.");
        }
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
