namespace HPD.ML.Recommendation;

using System.Collections;
using System.Numerics;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The users or the items of a model, each once, in the order in which the training data first named them. They are text
/// or whole numbers, and all of one type.
/// </summary>
public abstract class IdList : IReadOnlyList<object>
{
    /// <summary>Makes a list of string[], int[], long[] or an array of any other whole numbers. The array is copied.</summary>
    /// <exception cref="ArgumentException">The type cannot be an id, or an id is missing or there twice.</exception>
    public static IdList Of(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return For(values.GetType().GetElementType()!)?.With(values)
            ?? throw new ArgumentException($"Ids are text or whole numbers, not {values.GetType().GetElementType()!.Name}.", nameof(values));
    }

    /// <summary>The type of the ids, such as string.</summary>
    public abstract Type Type { get; }

    public abstract int Count { get; }

    public abstract object this[int index] { get; }

    /// <summary>
    /// The place of an id, or -1 if it is not in the list. Any type of whole number will do, so 7 finds the long 7.
    /// </summary>
    /// <exception cref="ArgumentException">The id is a number and the list holds text, or the other way round.</exception>
    public abstract int IndexOf(object id);

    public IEnumerator<object> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The place of the id of each row of a batch. A missing one is -1, like any id that is not in the list.</summary>
    internal abstract int[] Find(ColumnBatch batch, string column);

    /// <summary>The items of these, as an array of the type of the list.</summary>
    internal abstract Array ItemsOf(IReadOnlyList<RecommendedItem> items);

    /// <summary>The type of a column of these ids.</summary>
    internal DataType DataType => DataType.From(Type);

    /// <summary>These arrays of items, as a column that holds one of them in each row.</summary>
    internal ColumnData ColumnOf(Array[] rows) => ColumnData.FromArray(rows, DataType.List(DataType));

    private protected abstract IdList With(Array values);

    /// <summary>
    /// Gives the place in the list for each row of a training batch, and adds the ids that are new.
    /// </summary>
    /// <param name="batch">The rows.</param>
    /// <param name="column">The column with the ids.</param>
    /// <param name="leaveOut">The rows whose id is not added. Their place is -1.</param>
    internal abstract int[] Add(ColumnBatch batch, string column, bool[]? leaveOut);

    /// <summary>Collects the ids of a column of rows in memory, and gives the place in the list for each row.</summary>
    internal static (IdList Ids, int[] Places) Collect(Table rows, string column)
    {
        var ids = For(rows.Schema, column);
        return (ids, [.. rows.Batches.SelectMany(batch => ids.Add(batch, column, null))]);
    }

    /// <summary>An empty list for the ids of a training column.</summary>
    /// <param name="schema">The training data's columns.</param>
    /// <param name="column">A column with text or whole numbers.</param>
    internal static IdList For(DataSchema schema, string column)
    {
        var declared = schema[column].Type;
        var type = declared.Kind switch
        {
            DataKind.Text or DataKind.Categorical => typeof(string),
            DataKind.Int8 => typeof(sbyte),
            DataKind.Int16 => typeof(short),
            DataKind.Int32 => typeof(int),
            DataKind.Int64 => typeof(long),
            DataKind.UInt8 => typeof(byte),
            DataKind.UInt16 => typeof(ushort),
            DataKind.UInt32 => typeof(uint),
            DataKind.UInt64 => typeof(ulong),
            _ => null
        };
        return (type is null ? null : For(type)) ?? throw new InvalidOperationException(
            $"Column '{column}' holds {declared}, but users and items are named by text or whole numbers. " +
            $"Convert it before this step, as in ITransform.ConvertType(\"{column}\", typeof(long)).");
    }

    private static IdList? For(Type type)
        => type == typeof(string) ? new Text()
            : type == typeof(int) ? new Whole<int>()
            : type == typeof(long) ? new Whole<long>()
            : type == typeof(uint) ? new Whole<uint>()
            : type == typeof(ulong) ? new Whole<ulong>()
            : type == typeof(short) ? new Whole<short>()
            : type == typeof(ushort) ? new Whole<ushort>()
            : type == typeof(byte) ? new Whole<byte>()
            : type == typeof(sbyte) ? new Whole<sbyte>()
            : null;

    /// <summary>A whole number of any type, or null if it is something else.</summary>
    private static Int128? AsWhole(object id) => id is Enum ? null : id switch
    {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        ulong v => v,
        _ => null
    };

    private abstract class Typed<T> : IdList where T : notnull
    {
        private readonly Dictionary<T, int> _places = [];
        private readonly List<T> _ids = [];

        public override Type Type => typeof(T);
        public override int Count => _ids.Count;
        public override object this[int index] => _ids[index];

        /// <summary>The id in a row of a column of this type. False if it is missing.</summary>
        private protected abstract bool TryRead(ColumnData data, int row, out T id);

        /// <summary>An id of another .NET type as one of this list. False if it cannot be one.</summary>
        private protected abstract bool TryConvert(object id, out T value);

        private protected override IdList With(Array values)
        {
            _ids.EnsureCapacity(values.Length);
            _places.EnsureCapacity(values.Length);
            foreach (var id in (T?[])values)
            {
                if (id is null or "")
                    throw new ArgumentException($"Id {_ids.Count} is missing.", nameof(values));
                if (!_places.TryAdd(id, _ids.Count))
                    throw new ArgumentException($"The id {id} is there twice.", nameof(values));
                _ids.Add(id);
            }
            return this;
        }

        internal override int[] Add(ColumnBatch batch, string column, bool[]? leaveOut)
        {
            var places = new int[batch.Rows];
            var data = batch[column];
            for (int row = 0; row < places.Length; row++)
            {
                if (leaveOut?[row] is true)
                {
                    places[row] = -1;
                    continue;
                }
                if (!TryRead(data, row, out var id))
                    throw new InvalidOperationException(
                        $"Row {batch.Sources[row].Row} of '{column}' is missing. Drop such rows before Fit: ITransform.DropMissing(\"{column}\").Apply(data).");

                ref int place = ref CollectionsMarshal.GetValueRefOrAddDefault(_places, id, out bool known);
                if (!known)
                {
                    place = _ids.Count;
                    _ids.Add(id);
                }
                places[row] = place;
            }
            return places;
        }

        internal override Array ItemsOf(IReadOnlyList<RecommendedItem> items)
        {
            var ids = new T[items.Count];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = (T)items[i].Item;
            return ids;
        }

        public override int IndexOf(object id)
        {
            ArgumentNullException.ThrowIfNull(id);
            return TryConvert(id, out var value) ? Place(value)
                : AsWhole(id) is not null && typeof(T) != typeof(string) ? -1 // too great for the type of the list
                : throw new ArgumentException(OfAnotherKind(id) + " Ask with an id as it is in the training data.", nameof(id));
        }

        internal override int[] Find(ColumnBatch batch, string column)
        {
            var data = batch[column];
            bool same = data.Type.Equals(DataType) || typeof(T) == typeof(string) && data.Type.Kind == DataKind.Categorical;
            var places = new int[batch.Rows];
            for (int row = 0; row < places.Length; row++)
            {
                if (same)
                    places[row] = TryRead(data, row, out var value) ? Place(value) : -1;
                else if (data.GetValue(row) is not { } id)
                    places[row] = -1;
                else if (TryConvert(id, out var value))
                    places[row] = Place(value);
                else if (AsWhole(id) is not null && typeof(T) != typeof(string))
                    places[row] = -1;
                else
                    throw new InvalidOperationException($"Column '{column}': {OfAnotherKind(id)} Prepare the data as for training.");
            }
            return places;
        }

        private int Place(T id) => _places.TryGetValue(id, out int place) ? place : -1;

        private static string OfAnotherKind(object id)
            => $"{(id is string ? $"the text '{id}'" : $"{id} ({id.GetType().Name})")} cannot be an id here, because the model was trained on {typeof(T).Name} ids.";
    }

    private sealed class Text : Typed<string>
    {
        /// <summary>An empty text names nobody, so it is missing too.</summary>
        private protected override bool TryRead(ColumnData data, int row, out string id)
        {
            id = data.Text().GetString(row) ?? "";
            return id.Length > 0;
        }

        private protected override bool TryConvert(object id, out string value)
        {
            value = id as string ?? "";
            return id is string;
        }
    }

    private sealed class Whole<T> : Typed<T> where T : unmanaged, IBinaryInteger<T>
    {
        private protected override bool TryRead(ColumnData data, int row, out T id)
        {
            id = data.Column<T>()[row];
            return !data.IsMissing(row);
        }

        private protected override bool TryConvert(object id, out T value)
        {
            var number = AsWhole(id);
            value = T.CreateTruncating(number ?? 0);
            return number is { } n && Int128.CreateTruncating(value) == n;
        }
    }
}
