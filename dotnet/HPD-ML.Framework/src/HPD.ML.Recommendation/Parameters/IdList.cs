namespace HPD.ML.Recommendation;

using System.Collections;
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

    /// <summary>The place of the id in a row. A missing one is -1, like any id that is not in the list.</summary>
    internal abstract int Find(IRow row, string column);

    /// <summary>The items of these, as an array of the type of the list.</summary>
    internal abstract Array ItemsOf(IReadOnlyList<RecommendedItem> items);

    /// <summary>These arrays of items, as a column that holds one of them in each row.</summary>
    internal abstract Array ColumnOf(List<Array> rows);

    private protected abstract IdList With(Array values);

    private protected abstract int[] Add(InMemoryDataHandle rows, string column, bool[]? leaveOut);

    /// <summary>Collects the ids of a training column, and gives the place in the list for each row.</summary>
    /// <param name="rows">The training rows.</param>
    /// <param name="column">A column with text or whole numbers.</param>
    /// <param name="leaveOut">The rows whose id is not added. Their place is -1.</param>
    internal static (IdList Ids, int[] Places) Collect(InMemoryDataHandle rows, string column, bool[]? leaveOut = null)
    {
        var declared = Materializer.ValueType(Materializer.TypeOf(rows.Schema, column));
        // Values of any type may be in a column of objects, so the first one tells.
        var type = declared != typeof(object)
            ? Nullable.GetUnderlyingType(declared) ?? declared
            : rows.Column(column).Cast<object?>().FirstOrDefault(v => v is not null)?.GetType() ?? typeof(string);
        var ids = For(type) ?? throw new InvalidOperationException(
            $"Column '{column}' holds {type.Name}, but users and items are named by text or whole numbers. " +
            $"Convert it before this step, as in ITransform.ConvertType(\"{column}\", typeof(long)).");
        return (ids, ids.Add(rows, column, leaveOut));
    }

    private static IdList? For(Type type)
        => type == typeof(string) ? new Typed<string>()
            : type == typeof(int) ? new Typed<int>()
            : type == typeof(long) ? new Typed<long>()
            : type == typeof(uint) ? new Typed<uint>()
            : type == typeof(ulong) ? new Typed<ulong>()
            : type == typeof(short) ? new Typed<short>()
            : type == typeof(ushort) ? new Typed<ushort>()
            : type == typeof(byte) ? new Typed<byte>()
            : type == typeof(sbyte) ? new Typed<sbyte>()
            : null;

    private sealed class Typed<T> : IdList where T : notnull
    {
        private readonly Dictionary<T, int> _places = [];
        private readonly List<T> _ids = [];

        public override Type Type => typeof(T);
        public override int Count => _ids.Count;
        public override object this[int index] => _ids[index];

        private protected override IdList With(Array values)
        {
            _ids.EnsureCapacity(values.Length);
            _places.EnsureCapacity(values.Length);
            foreach (var id in (T?[])values)
            {
                if (IsMissing(id))
                    throw new ArgumentException($"Id {_ids.Count} is missing.", nameof(values));
                if (!_places.TryAdd(id!, _ids.Count))
                    throw new ArgumentException($"The id {id} is there twice.", nameof(values));
                _ids.Add(id!);
            }
            return this;
        }

        private protected override int[] Add(InMemoryDataHandle rows, string column, bool[]? leaveOut)
        {
            var places = new int[checked((int)rows.RowCount!.Value)];
            var stored = rows.Column(column);
            // By the exact type: the runtime also lets int[] pass for uint[].
            var plain = stored.GetType() == typeof(T[]) ? (T?[])stored : null;
            var row = plain is null && places.Length > 0 ? rows.Row(0) : null;
            for (int i = 0; i < places.Length; i++)
            {
                if (leaveOut?[i] is true)
                {
                    places[i] = -1;
                    continue;
                }

                T? id;
                bool isThere = true;
                if (plain is not null)
                {
                    id = plain[i];
                }
                else
                {
                    row!.MoveTo(i);
                    isThere = row.TryGetValue(column, out id);
                    if (!isThere && row.GetValue<object?>(column) is { } other)
                        throw new InvalidOperationException(
                            $"Row {i} of '{column}' is a {other.GetType().Name}, but other rows are {typeof(T).Name}. All must be of one type.");
                }
                if (!isThere || IsMissing(id))
                    throw new InvalidOperationException(
                        $"Row {i} of '{column}' is missing. Drop such rows before Fit: ITransform.DropMissing(\"{column}\").Apply(data).");

                ref int place = ref CollectionsMarshal.GetValueRefOrAddDefault(_places, id!, out bool known);
                if (!known)
                {
                    place = _ids.Count;
                    _ids.Add(id!);
                }
                places[i] = place;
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

        internal override Array ColumnOf(List<Array> rows) => rows.Cast<T[]>().ToArray();

        public override int IndexOf(object id)
        {
            ArgumentNullException.ThrowIfNull(id);
            return RowValue.TryConvert<T>(id, out var value) && value is not null ? Place(value)
                : IsWholeNumber(id) && typeof(T) != typeof(string) ? -1 // too great for the type of the list
                : throw new ArgumentException(OfAnotherKind(id) + " Ask with an id as it is in the training data.", nameof(id));
        }

        internal override int Find(IRow row, string column)
        {
            if (row.TryGetValue<T>(column, out var value))
                return value is null ? -1 : Place(value);
            var id = row.GetValue<object?>(column);
            return id is null || (IsWholeNumber(id) && typeof(T) != typeof(string)) ? -1
                : throw new InvalidOperationException($"Column '{column}': {OfAnotherKind(id)} Prepare the data as for training.");
        }

        private int Place(T id) => _places.TryGetValue(id, out int place) ? place : -1;

        private static string OfAnotherKind(object id)
            => $"{(id is string ? $"the text '{id}'" : $"{id} ({id.GetType().Name})")} cannot be an id here, because the model was trained on {typeof(T).Name} ids.";

        /// <summary>Text files and PredictOne give an empty text for a missing one.</summary>
        private static bool IsMissing(T? id) => id is null || id is "";

        private static bool IsWholeNumber(object id)
            => id is not Enum && Type.GetTypeCode(id.GetType()) is >= TypeCode.SByte and <= TypeCode.UInt64;
    }
}
