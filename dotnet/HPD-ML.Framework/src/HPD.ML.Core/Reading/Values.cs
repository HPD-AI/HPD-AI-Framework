namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>What reading numbers does with a missing one.</summary>
public enum MissingNumbers
{
    /// <summary>An error that names the column and the row.</summary>
    Refuse,
    /// <summary>NaN, for a learner that takes NaN to mean missing.</summary>
    NaN
}

/// <summary>The features of some rows as one block of floats, row after row.</summary>
public sealed class FeatureMatrix(float[] values, int rows, int width)
{
    public int Rows { get; } = rows;
    /// <summary>The number of values in a row.</summary>
    public int Width { get; } = width;
    public float[] Values { get; } = values;
    public ReadOnlySpan<float> this[int row] => Values.AsSpan(checked(row * Width), Width);
}

/// <summary>
/// Columns as arrays, converted from whatever type of number they hold. The forms on a handle pass over it once for each
/// column; to read several from a file, read them into a table first (ToTable). Errors name the row as it is numbered
/// where it came from.
/// </summary>
public static class ValueReading
{
    extension(ColumnBatch batch)
    {
        /// <summary>
        /// A column of numbers, or of vectors or lists of numbers, which must all be of one length. A single number is a
        /// row of width 1. Large values, such as pictures, are read.
        /// </summary>
        /// <param name="width">The width that the rows must have, if it is known.</param>
        public FeatureMatrix ReadFeatures(string column, MissingNumbers missing = MissingNumbers.Refuse, int? width = null)
        {
            var data = batch[column];
            var type = data.Type;
            int rows = batch.Rows;
            float[] values;
            int size;
            if (type.Kind == DataKind.Large)
                return Loaded(batch, column, width);
            if (type.IsNumber || type.Kind == DataKind.Vector && type.Element!.IsNumber)
            {
                size = type.Kind == DataKind.Vector ? type.Size : 1;
                values = new float[checked(rows * size)];
                Copy<float>(data, values);
                var there = type.Kind == DataKind.Vector ? ElementsOf(data) : data.Validity;
                var whole = data.Validity;
                if (!there.AllValid || !whole.AllValid)
                    for (int i = 0; i < values.Length; i++)
                        if (!whole[i / size] || !there[i])
                            values[i] = missing == MissingNumbers.NaN ? float.NaN
                                : throw Gap(batch, column, i / size, whole[i / size] && size > 1 ? i % size : null);
            }
            else if (type.Kind == DataKind.List && type.Element!.IsNumber)
            {
                var lists = data.List();
                size = width ?? (rows > 0 ? lists.Range(0).Count : 0);
                for (int row = 0; row < rows; row++)
                {
                    if (!lists.Validity[row])
                        throw Gap(batch, column, row, null);
                    if (lists.Range(row).Count != size)
                        throw Width(batch, column, row, lists.Range(row).Count, size);
                }
                var all = new float[lists.Child.Length];
                Copy<float>(lists.Child, all);
                var there = lists.Child.Validity;
                values = new float[checked(rows * size)];
                for (int row = 0; row < rows; row++)
                {
                    int from = lists.Range(row).Start;
                    for (int i = 0; i < size; i++)
                        values[row * size + i] = there[from + i] ? all[from + i]
                            : missing == MissingNumbers.NaN ? float.NaN : throw Gap(batch, column, row, i);
                }
            }
            else
                throw new InvalidOperationException(
                    $"Column '{column}' holds {type}, but features are numbers, or vectors or lists of numbers. " +
                    (type.Kind == DataKind.Sparse ? "This step does not read sparse vectors." : "Convert it first."));

            if (width is { } needed && size != needed && rows > 0)
                throw Width(batch, column, 0, size, needed);
            return new(values, rows, width ?? size);
        }

        /// <summary>A column of one number per row, as floats.</summary>
        public float[] ReadSingles(string column, MissingNumbers missing = MissingNumbers.Refuse)
            => Scalars(batch, column, missing, float.NaN);

        /// <summary>A column of one number per row, as doubles.</summary>
        public double[] ReadDoubles(string column, MissingNumbers missing = MissingNumbers.Refuse)
            => Scalars(batch, column, missing, double.NaN);

        /// <summary>A column of yes or no: true or false, or 1 or 0. Anything else is refused.</summary>
        public bool[] ReadYesNo(string column) => YesNo.Read(batch, column);

        /// <summary>The values as .NET objects, null for missing ones; see <see cref="ColumnData.GetValue"/>.</summary>
        public object?[] ReadValues(string column)
        {
            var data = batch[column];
            var values = new object?[batch.Rows];
            for (int row = 0; row < values.Length; row++)
                values[row] = data.GetValue(row);
            return values;
        }

        /// <summary>A column of text or categories; null is missing.</summary>
        public string?[] ReadTexts(string column)
        {
            var text = batch[column].Text();
            var values = new string?[batch.Rows];
            for (int row = 0; row < values.Length; row++)
                values[row] = text.GetString(row);
            return values;
        }
    }

    extension(IDataHandle data)
    {
        /// <inheritdoc cref="extension(ColumnBatch).ReadFeatures"/>
        public FeatureMatrix ReadFeatures(
            string column, MissingNumbers missing = MissingNumbers.Refuse, int? width = null, CancellationToken ct = default)
        {
            // Before any row, so that data without rows has the width too.
            var type = data.Schema[column].Type;
            var held = type.Kind == DataKind.Large ? type.Element! : type;
            width ??= held.Kind == DataKind.Vector ? held.Size : held.IsNumber ? 1 : null;
            var parts = new List<float[]>();
            int rows = 0;
            foreach (var batch in data.Batches(new() { Columns = [column] }, ct))
                using (batch)
                {
                    var part = batch.ReadFeatures(column, missing, width);
                    width ??= part.Width;
                    rows += part.Rows;
                    parts.Add(part.Values);
                }
            return new(Join(parts), rows, width ?? 0);
        }

        public float[] ReadSingles(string column, MissingNumbers missing = MissingNumbers.Refuse, CancellationToken ct = default)
            => Read(data, column, batch => batch.ReadSingles(column, missing), ct);

        public double[] ReadDoubles(string column, MissingNumbers missing = MissingNumbers.Refuse, CancellationToken ct = default)
            => Read(data, column, batch => batch.ReadDoubles(column, missing), ct);

        public bool[] ReadYesNo(string column, CancellationToken ct = default)
            => Read(data, column, batch => batch.ReadYesNo(column), ct);

        public object?[] ReadValues(string column, CancellationToken ct = default)
            => Read(data, column, batch => batch.ReadValues(column), ct);

        public string?[] ReadTexts(string column, CancellationToken ct = default)
            => Read(data, column, batch => batch.ReadTexts(column), ct);
    }

    private static FeatureMatrix Loaded(ColumnBatch batch, string column, int? width)
    {
        var large = batch[column].Large();
        var read = new object?[batch.Rows];
        for (int row = 0; row < read.Length; row++)
            read[row] = large[row]?.Read() ?? throw Gap(batch, column, row, null);
        int size = width ?? (read.Length > 0 ? (read[0] as Array)?.Length ?? 1 : 0);
        var values = new float[checked(read.Length * size)];
        for (int row = 0; row < read.Length; row++)
        {
            var numbers = read[row] as float[] ?? throw new InvalidOperationException(
                $"Column '{column}' holds {batch[column].Type}, whose values are not numbers that can be features.");
            if (numbers.Length != size)
                throw Width(batch, column, row, numbers.Length, size);
            numbers.CopyTo(values, row * size);
        }
        return new(values, read.Length, size);
    }

    private static T[] Read<T>(IDataHandle data, string column, Func<ColumnBatch, T[]> read, CancellationToken ct)
    {
        var parts = new List<T[]>();
        foreach (var batch in data.Batches(new() { Columns = [column] }, ct))
            using (batch)
                parts.Add(read(batch));
        return Join(parts);
    }

    private static T[] Join<T>(List<T[]> parts)
    {
        if (parts is [var only])
            return only;
        var all = new T[parts.Sum(p => (long)p.Length)];
        int at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(all, at);
            at += part.Length;
        }
        return all;
    }

    private static T[] Scalars<T>(ColumnBatch batch, string column, MissingNumbers missing, T gap) where T : unmanaged, INumber<T>
    {
        var data = batch[column];
        if (!data.Type.IsNumber)
            throw new InvalidOperationException($"Column '{column}' holds {data.Type}, not a number. Convert it first.");
        var values = new T[batch.Rows];
        Copy<T>(data, values);
        var there = data.Validity;
        if (!there.AllValid)
            for (int row = 0; row < values.Length; row++)
                if (!there[row])
                    values[row] = missing == MissingNumbers.NaN ? gap : throw Gap(batch, column, row, null);
        return values;
    }

    // Which values of a vector column are there.
    private static Validity ElementsOf(ColumnData data) => data.Type.Element!.Kind switch
    {
        DataKind.Bool => data.Column<bool>().ElementValidity,
        DataKind.Int8 => data.Column<sbyte>().ElementValidity,
        DataKind.Int16 => data.Column<short>().ElementValidity,
        DataKind.Int32 => data.Column<int>().ElementValidity,
        DataKind.Int64 => data.Column<long>().ElementValidity,
        DataKind.UInt8 => data.Column<byte>().ElementValidity,
        DataKind.UInt16 => data.Column<ushort>().ElementValidity,
        DataKind.UInt32 => data.Column<uint>().ElementValidity,
        DataKind.UInt64 => data.Column<ulong>().ElementValidity,
        DataKind.Float16 => data.Column<Half>().ElementValidity,
        DataKind.Float32 => data.Column<float>().ElementValidity,
        DataKind.Float64 => data.Column<double>().ElementValidity,
        _ => data.Column<Int128>().ElementValidity
    };

    /// <summary>All numbers of a column, or of a column of vectors, as another type. What is missing is 0.</summary>
    private static void Copy<T>(ColumnData data, Span<T> into) where T : unmanaged, INumber<T>
    {
        var type = data.Type.Kind == DataKind.Vector ? data.Type.Element! : data.Type;
        switch (type.Kind)
        {
            case DataKind.Bool:
                var flags = data.Column<bool>().Values;
                for (int i = 0; i < flags.Length; i++)
                    into[i] = flags[i] ? T.One : T.Zero;
                break;
            case DataKind.Int8: TensorPrimitives.ConvertTruncating(data.Column<sbyte>().Values, into); break;
            case DataKind.Int16: TensorPrimitives.ConvertTruncating(data.Column<short>().Values, into); break;
            case DataKind.Int32: TensorPrimitives.ConvertTruncating(data.Column<int>().Values, into); break;
            case DataKind.Int64: TensorPrimitives.ConvertTruncating(data.Column<long>().Values, into); break;
            case DataKind.UInt8: TensorPrimitives.ConvertTruncating(data.Column<byte>().Values, into); break;
            case DataKind.UInt16: TensorPrimitives.ConvertTruncating(data.Column<ushort>().Values, into); break;
            case DataKind.UInt32: TensorPrimitives.ConvertTruncating(data.Column<uint>().Values, into); break;
            case DataKind.UInt64: TensorPrimitives.ConvertTruncating(data.Column<ulong>().Values, into); break;
            case DataKind.Float16: TensorPrimitives.ConvertTruncating(data.Column<Half>().Values, into); break;
            case DataKind.Float32: TensorPrimitives.ConvertTruncating(data.Column<float>().Values, into); break;
            case DataKind.Float64: TensorPrimitives.ConvertTruncating(data.Column<double>().Values, into); break;
            case DataKind.Decimal when data.Type.Kind == DataKind.Decimal:
                var numbers = data.Typed<decimal>();
                var there = data.Validity;
                for (int i = 0; i < numbers.Length; i++)
                    into[i] = there[i] ? T.CreateTruncating(numbers[i]) : T.Zero;
                break;
            default:
                throw new InvalidOperationException($"A column of {data.Type} is not read as numbers. Convert it first.");
        }
    }

    private static InvalidOperationException Gap(ColumnBatch batch, string column, int row, int? element)
        => new($"Row {batch.Sources[row].Row} of '{column}' has no value{(element is { } at ? $" at place {at}" : "")}. " +
            $"Drop such rows or fill them first, as with ITransform.DropMissing(\"{column}\") or ITransform.ReplaceMissing(\"{column}\").");

    private static InvalidOperationException Width(ColumnBatch batch, string column, int row, int given, int needed)
        => new($"Row {batch.Sources[row].Row} of '{column}' has {given} values, but {needed} are needed. Every row must have as many.");
}
