namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// One feature in the rows of one batch. A row's numbers are a span of the column's own memory where it holds floats, so
/// that they are copied once, into what the engine gets. The batch must outlive it.
/// </summary>
internal sealed class FeatureColumn
{
    private readonly ColumnData _column;
    private readonly float[]? _converted; // all numbers of the batch, where the column holds other ones
    private readonly float[]?[]? _read;   // large values that have been read
    private readonly int? _lines;
    private readonly bool _readable;

    public FeatureColumn(Feature feature, ColumnBatch batch, int? lines)
    {
        (Feature, _lines) = (feature, lines);
        _column = batch[feature.Name];
        var type = _column.Type;
        var held = Feature.Held(type);
        _readable = feature.IsWords ? Feature.IsWordList(held)
            : Feature.IsList(held) ? Feature.IsFloat(held.Element!)
            : held.IsNumber;
        if (type.Kind == DataKind.Large)
            _read = new float[]?[batch.Rows];
        else if (_readable && type.Kind == DataKind.List)
            _converted = Converted(_column.List().Child);
        else if (_readable && (type.Kind == DataKind.Vector ? type.Element! : type).Kind != DataKind.Float32)
            _converted = batch.ReadFeatures(feature.Name, MissingNumbers.NaN).Values;
    }

    public Feature Feature { get; }

    /// <summary>Whether a row's numbers must be read with <see cref="Load"/> first.</summary>
    public bool IsLarge => _read is not null;

    /// <summary>
    /// Finds what is wrong with a row. Of a large value it only asks whether it can be read, if <paramref name="checkLarge"/>.
    /// </summary>
    public void Check(int row, RowPlace place, bool checkSize, bool checkLarge)
    {
        if (_column.IsMissing(row))
            throw Feature.Missing(place);
        if (!_readable)
            throw Feature.Unreadable(_column.Type, place);
        if (IsLarge)
        {
            if (checkLarge)
                Late(place, value => { value.Check(); return true; }, row);
            return;
        }
        if (HasMissingElement(row))
            throw Feature.Missing(place);
        Check(Row(row), place, checkSize);
    }

    /// <summary>
    /// Reads and checks a large value, unless it is still here from before. Several threads may load different rows.
    /// </summary>
    public void Load(int row, RowPlace place, bool checkSize)
    {
        if (!IsLarge || _read![row] is not null)
            return;
        var value = Late(place, late => late.Read(), row);
        float[] numbers = value switch
        {
            int[] words when Feature.IsWords => Array.ConvertAll(words, w => (float)w),
            float[] list when !Feature.IsWords => list,
            double[] list when !Feature.IsWords => Array.ConvertAll(list, n => (float)n),
            IConvertible number when !Feature.IsWords => [number.ToSingle(null)],
            _ => throw Feature.Unreadable("a " + value.GetType().Name, place)
        };
        Check(numbers, place, checkSize);
        _read[row] = numbers;
    }

    /// <summary>Puts back what <see cref="Load"/> gave for a row before.</summary>
    public void Put(int row, float[] numbers) => _read![row] = numbers;

    public void Unload(int row)
    {
        if (IsLarge)
            _read![row] = null;
    }

    public ReadOnlySpan<float> Row(int row)
    {
        if (IsLarge)
            return _read![row];
        switch (_column.Type.Kind)
        {
            case DataKind.List:
                var (start, count) = _column.List().Range(row);
                return (_converted is null ? _column.List().Child.Column<float>().Values : _converted).Slice(start, count);
            case DataKind.Vector:
                int width = _column.Type.Size;
                return (_converted is null ? _column.Column<float>().Values : _converted).Slice(row * width, width);
            default:
                return (_converted is null ? _column.Column<float>().Values : _converted).Slice(row, 1);
        }
    }

    private void Check(ReadOnlySpan<float> numbers, RowPlace place, bool checkSize)
    {
        Feature.Check(numbers, place, _lines);
        if (checkSize && !Feature.IsWords && _lines is null)
            Feature.CheckSize(numbers, place);
    }

    // Elsewhere numbers that were converted are NaN where they are missing, which is found with them.
    private bool HasMissingElement(int row)
    {
        Validity there;
        int start, count;
        var type = _column.Type;
        if (type.Kind == DataKind.List)
        {
            (start, count) = _column.List().Range(row);
            there = _column.List().Child.Validity;
        }
        else if (type.Kind == DataKind.Vector && type.Element!.Kind is DataKind.Float32 or DataKind.Int32)
        {
            count = type.Size;
            start = row * count;
            there = type.Element.Kind == DataKind.Float32
                ? _column.Column<float>().ElementValidity : _column.Column<int>().ElementValidity;
        }
        else
            return false;
        if (!there.AllValid)
            for (int i = start; i < start + count; i++)
                if (!there[i])
                    return true;
        return false;
    }

    private static float[]? Converted(ColumnData numbers)
    {
        if (numbers.Type.Kind == DataKind.Float32)
            return null;
        var converted = new float[numbers.Length];
        switch (numbers.Type.Kind)
        {
            case DataKind.Int32: TensorPrimitives.ConvertTruncating(numbers.Column<int>().Values, converted.AsSpan()); break;
            case DataKind.Float16: TensorPrimitives.ConvertToSingle(numbers.Column<Half>().Values, converted); break;
            default: TensorPrimitives.ConvertTruncating(numbers.Column<double>().Values, converted.AsSpan()); break;
        }
        var there = numbers.Validity;
        if (!there.AllValid)
            for (int i = 0; i < converted.Length; i++)
                if (!there[i])
                    converted[i] = float.NaN;
        return converted;
    }

    private T Late<T>(RowPlace place, Func<LargeValue, T> use, int row)
    {
        try
        {
            return use(_column.Large()[row]!);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"'{Feature.Name}' cannot be read in {place}: {error.Message}", error);
        }
    }
}
