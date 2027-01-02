namespace HPD.ML.Core;

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

// A sort compares rows by words of 64 bits that are made from their keys: the words of two rows are in the order of the
// rows. Each column takes only the bytes that its values need, which is learnt from the rows as they come: a column of a
// hundred different numbers takes one byte. Where the words cannot hold a whole key, such as a long text, equal words
// are settled by comparing the values themselves.

/// <summary>What the values of one key column are like, over the rows seen so far.</summary>
internal sealed class KeyStats(DataType type)
{
    private const int MostText = 31;            // longer texts, past what all of them begin with, are compared

    private UInt128 _min = UInt128.MaxValue, _max = UInt128.MinValue;
    private byte[]? _prefix;                    // the first text, of which _common bytes begin all of them
    private int _common, _longest;
    private bool _missing, _zero;

    public DataType Type => type;
    public bool IsText => type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical;
    public bool IsFloat => type.Kind is DataKind.Float16 or DataKind.Float32 or DataKind.Float64;
    public bool Signed => type.Kind is DataKind.Int8 or DataKind.Int16 or DataKind.Int32 or DataKind.Int64 or DataKind.Date
        or DataKind.Time or DataKind.Timestamp or DataKind.Decimal;
    public UInt128 Min => _min;
    public UInt128 Max => _max;
    public bool HasMissing => _missing;
    public bool HasValue => _min <= _max;
    public int Common => _common;

    /// <summary>The bytes of a text past the common beginning, or -1 where texts must be compared as they are.</summary>
    public int Rest => _zero || _longest - _common > MostText ? -1 : _longest - _common;

    public int Longest => _longest - _common;

    public void Add(ColumnData column) => Add(column, 0, column.Length);

    /// <summary>Takes in some rows of a column.</summary>
    public void Add(ColumnData column, int first, int rows)
    {
        var valid = column.Validity;
        bool all = valid.AllValid;
        if (IsText)
        {
            for (int row = first; row < first + rows; row++)
            {
                if (!all && !valid[row])
                {
                    _missing = true;
                    continue;
                }
                var text = column.Utf8(row);
                if (_prefix is null)
                {
                    _prefix = text.ToArray();
                    _common = text.Length;
                }
                else if (_common > 0)
                    _common = _prefix.AsSpan(0, _common).CommonPrefixLength(text);
                _longest = Math.Max(_longest, text.Length);
                _zero = _zero || text.Contains((byte)0);
            }
            return;
        }
        if (IsFloat)
        {
            for (int row = first; !all && !_missing && row < first + rows; row++)
                _missing = !valid[row];
            return;
        }
        var bytes = column.AllBytes();
        int end = first + rows;
        switch (type.Kind)
        {
            case DataKind.Bool or DataKind.UInt8: Narrow<byte>(bytes, valid, false, first, end); break;
            case DataKind.Int8: Narrow<sbyte>(bytes, valid, true, first, end); break;
            case DataKind.Int16: Narrow<short>(bytes, valid, true, first, end); break;
            case DataKind.UInt16: Narrow<ushort>(bytes, valid, false, first, end); break;
            case DataKind.Int32 or DataKind.Date: Narrow<int>(bytes, valid, true, first, end); break;
            case DataKind.UInt32: Narrow<uint>(bytes, valid, false, first, end); break;
            case DataKind.Int64 or DataKind.Time or DataKind.Timestamp: Narrow<long>(bytes, valid, true, first, end); break;
            case DataKind.UInt64: Narrow<ulong>(bytes, valid, false, first, end); break;
            default:
                var wide = MemoryMarshal.Cast<byte, UInt128>(bytes);
                for (int row = first; row < end; row++)
                    if (all || valid[row])
                        Seen(Signed ? wide[row] ^ ((UInt128)1 << 127) : wide[row]);
                    else
                        _missing = true;
                break;
        }
    }

    private void Seen(UInt128 ordinal)
    {
        if (ordinal < _min)
            _min = ordinal;
        if (ordinal > _max)
            _max = ordinal;
    }

    private void Narrow<T>(ReadOnlySpan<byte> bytes, Validity valid, bool signed, int first, int end) where T : unmanaged, IBinaryInteger<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(bytes);
        ulong flip = signed ? 1UL << 63 : 0, min = ulong.MaxValue, max = 0;
        bool all = valid.AllValid, any = false;
        for (int row = first; row < end; row++)
        {
            if (!all && !valid[row])
            {
                _missing = true;
                continue;
            }
            ulong ordinal = ulong.CreateTruncating(values[row]) ^ flip;
            min = Math.Min(min, ordinal);
            max = Math.Max(max, ordinal);
            any = true;
        }
        if (any)
        {
            Seen(min);
            Seen(max);
        }
    }

    /// <summary>Takes in what another has seen of the same column.</summary>
    public void Add(KeyStats other)
    {
        _missing |= other._missing;
        _zero |= other._zero;
        if (other.HasValue)
        {
            Seen(other._min);
            Seen(other._max);
        }
        if (other._prefix is null)
            return;
        if (_prefix is null)
            (_prefix, _common) = (other._prefix, other._common);
        else
            _common = _prefix.AsSpan(0, _common).CommonPrefixLength(other._prefix.AsSpan(0, other._common));
        _longest = Math.Max(_longest, other._longest);
    }
}

/// <summary>Where each column is in the words of a key. Made from the stats of all rows that are to be compared.</summary>
internal sealed class KeyLayout
{
    public const int MostWords = 4;

    private readonly SortColumn[] _by;
    private readonly Part[] _parts;

    private readonly record struct Part(int At, int Width, bool Mark, UInt128 Min, UInt128 Max, int Common);

    /// <summary>How many words of 64 bits a key takes.</summary>
    public int Words { get; }

    /// <summary>The first column that the words do not hold whole, from which rows of equal words are compared.</summary>
    public int From { get; }

    public bool Exact => From == _by.Length;

    /// <param name="start">The first column that takes room: rows to be ordered are equal in those before it.</param>
    /// <param name="most">The most words, or exactly that many where <paramref name="start"/> is given.</param>
    public KeyLayout(SortColumn[] by, KeyStats[] stats, int start = 0, int most = MostWords)
    {
        _by = by;
        _parts = new Part[by.Length];
        int at = 0;
        int? cut = null;
        for (int c = start; c < by.Length && cut is null; c++)
        {
            var column = stats[c];
            int width;
            bool mark = false;
            if (column.IsFloat)
                width = column.Type.ByteWidth;      // NaN and missing are among the values
            else if (column.IsText)
            {
                mark = column.HasMissing;
                width = column.Rest;
                if (width < 0)
                {
                    // Enough of its beginning to tell most texts apart, to the end of a word.
                    int end = Math.Min((at + (mark ? 1 : 0) + Math.Min(column.Longest, 16) + 7) / 8 * 8, most * 8);
                    width = Math.Max(end - at - (mark ? 1 : 0), 0);
                    cut = c;
                }
                width += mark ? 1 : 0;
            }
            else
            {
                UInt128 range = column.HasValue ? column.Max - column.Min : 0;
                if (range == UInt128.MaxValue)
                    (width, mark) = (17, true);
                else
                {
                    // One more than the range stands for a missing value.
                    UInt128 codes = range + (column.HasMissing && column.HasValue ? 1u : 0u);
                    width = (128 - (int)UInt128.LeadingZeroCount(codes) + 7) / 8;
                }
            }
            _parts[c] = new(at, width, mark, column.HasValue ? column.Min : 0, column.HasValue ? column.Max : 0, column.Common);
            at += width;
        }
        Words = Math.Clamp((at + 7) / 8, 1, most);
        int from = cut ?? by.Length;
        for (int c = start; c < from; c++)
            if (_parts[c].At + _parts[c].Width > Words * 8)
                from = c;
        From = from;
    }

    /// <summary>
    /// Adds the key of each row of a batch to words that are zero. The words of row r start at r times
    /// <paramref name="stride"/>.
    /// </summary>
    public void Encode(ColumnData[] columns, int first, int rows, Span<ulong> words, int stride)
    {
        for (int c = 0; c < _by.Length; c++)
        {
            var part = _parts[c];
            if (part.Width == 0 || part.At >= Words * 8)
                continue;
            var column = columns[c];
            switch (column.Type.Kind)
            {
                case DataKind.Text or DataKind.Bytes or DataKind.Categorical:
                    Texts(column, part, _by[c].Descending, first, rows, words, stride);
                    break;
                case DataKind.Float64:
                    Floats<double>(column, part, _by[c].Descending, first, rows, words, stride);
                    break;
                case DataKind.Float32:
                    Floats<float>(column, part, _by[c].Descending, first, rows, words, stride);
                    break;
                case DataKind.Float16:
                    Floats<Half>(column, part, _by[c].Descending, first, rows, words, stride);
                    break;
                case DataKind.Bool or DataKind.UInt8:
                    Narrow<byte>(column, part, _by[c].Descending, 0, first, rows, words, stride);
                    break;
                case DataKind.Int8:
                    Narrow<sbyte>(column, part, _by[c].Descending, 1UL << 63, first, rows, words, stride);
                    break;
                case DataKind.Int16:
                    Narrow<short>(column, part, _by[c].Descending, 1UL << 63, first, rows, words, stride);
                    break;
                case DataKind.UInt16:
                    Narrow<ushort>(column, part, _by[c].Descending, 0, first, rows, words, stride);
                    break;
                case DataKind.Int32 or DataKind.Date:
                    Narrow<int>(column, part, _by[c].Descending, 1UL << 63, first, rows, words, stride);
                    break;
                case DataKind.UInt32:
                    Narrow<uint>(column, part, _by[c].Descending, 0, first, rows, words, stride);
                    break;
                case DataKind.Int64 or DataKind.Time or DataKind.Timestamp:
                    Narrow<long>(column, part, _by[c].Descending, 1UL << 63, first, rows, words, stride);
                    break;
                case DataKind.UInt64:
                    Narrow<ulong>(column, part, _by[c].Descending, 0, first, rows, words, stride);
                    break;
                default:
                    Wide(column, part, _by[c].Descending, first, rows, words, stride);
                    break;
            }
        }
    }

    // A number of at most 8 bytes at a byte of the key; what is past the last word is left out.
    private void Put(Span<ulong> key, int at, int width, ulong value)
    {
        int word = at >> 3, end = (at & 7) + width;
        if (width == 0 || word >= Words)
            return;
        if (end <= 8)
            key[word] |= value << (64 - 8 * end);
        else
        {
            key[word] |= value >> (8 * (end - 8));
            if (word + 1 < Words)
                key[word + 1] |= value << (64 - 8 * (end - 8));
        }
    }

    private void Narrow<T>(ColumnData column, Part part, bool descending, ulong flip, int first, int rows,
        Span<ulong> words, int stride) where T : unmanaged, IBinaryInteger<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(column.AllBytes()).Slice(first, rows);
        var valid = column.Validity;
        bool all = valid.AllValid;
        ulong min = (ulong)part.Min, max = (ulong)part.Max;
        for (int row = 0; row < values.Length; row++)
        {
            ulong code;
            if (all || valid[first + row])
            {
                ulong ordinal = ulong.CreateTruncating(values[row]) ^ flip;
                code = descending ? max - ordinal : ordinal - min;
            }
            else
                code = max - min + 1;
            var key = words[(row * stride)..];
            if (part.Mark)
            {
                // The whole range of 64 bits: a byte before it says whether the value is missing.
                bool there = all || valid[first + row];
                Put(key, part.At, 1, there ? 0UL : 1UL);
                Put(key, part.At + 1, part.Width - 9, 0);
                Put(key, part.At + part.Width - 8, 8, there ? code : 0);
            }
            else if (part.Width <= 8)
                Put(key, part.At, part.Width, code);
            else
            {
                // A missing value where the range takes all 8 bytes: one above it takes a ninth.
                bool over = !(all || valid[first + row]) && max - min == ulong.MaxValue;
                Put(key, part.At, part.Width - 8, over ? 1UL : 0);
                Put(key, part.At + part.Width - 8, 8, code);
            }
        }
    }

    private void Wide(ColumnData column, Part part, bool descending, int first, int rows, Span<ulong> words, int stride)
    {
        var values = MemoryMarshal.Cast<byte, UInt128>(column.AllBytes()).Slice(first, rows);
        var valid = column.Validity;
        bool signed = column.Type.Kind == DataKind.Decimal;
        for (int row = 0; row < values.Length; row++)
        {
            bool there = valid[first + row];
            UInt128 ordinal = signed ? values[row] ^ ((UInt128)1 << 127) : values[row];
            UInt128 code = there ? descending ? part.Max - ordinal : ordinal - part.Min : part.Mark ? 0 : part.Max - part.Min + 1;
            var key = words[(row * stride)..];
            int at = part.At, width = part.Width;
            if (part.Mark)
            {
                Put(key, at, 1, there ? 0UL : 1UL);
                (at, width) = (at + 1, width - 1);
            }
            if (width > 8)
            {
                Put(key, at, width - 8, (ulong)(code >> 64));
                (at, width) = (at + width - 8, 8);
            }
            Put(key, at, width, (ulong)code);
        }
    }

    // Numbers as their bits, so that they are in order: a negative one turned over whole. NaN and missing are the two
    // largest, which no number becomes, whichever the direction.
    private void Floats<T>(ColumnData column, Part part, bool descending, int first, int rows, Span<ulong> words, int stride)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        var values = MemoryMarshal.Cast<byte, T>(column.AllBytes()).Slice(first, rows);
        var valid = column.Validity;
        bool all = valid.AllValid;
        int width = part.Width;
        ulong mask = ulong.MaxValue >> (64 - 8 * width), sign = 1UL << (8 * width - 1);
        for (int row = 0; row < values.Length; row++)
        {
            ulong code = mask;
            if (all || valid[first + row])
            {
                T value = values[row];
                if (T.IsNaN(value))
                    code = mask - 1;
                else
                {
                    if (value == T.Zero)
                        value = T.Zero;         // -0 is 0
                    ulong bits = Bits(value);
                    code = (bits & sign) != 0 ? ~bits & mask : bits | sign;
                    if (descending)
                        code = ~code & mask;
                }
            }
            Put(words[(row * stride)..], part.At, width, code);
        }

        static ulong Bits(T value)
            => typeof(T) == typeof(double) ? BitConverter.DoubleToUInt64Bits((double)(object)value)
            : typeof(T) == typeof(float) ? BitConverter.SingleToUInt32Bits((float)(object)value)
            : BitConverter.HalfToUInt16Bits((Half)(object)value);
    }

    private void Texts(ColumnData column, Part part, bool descending, int first, int rows, Span<ulong> words, int stride)
    {
        var valid = column.Validity;
        bool all = valid.AllValid;
        int mark = part.Mark ? 1 : 0, length = Math.Min(part.Width - mark, Words * 8);
        Span<byte> chunk = stackalloc byte[8];
        for (int row = 0; row < rows; row++)
        {
            var key = words[(row * stride)..];
            if (!all && !valid[first + row])
            {
                Put(key, part.At, mark, 1);
                continue;
            }
            var text = column.Utf8(first + row);
            text = text[Math.Min(part.Common, text.Length)..];
            for (int done = 0; done < length; done += 8)
            {
                int take = Math.Min(8, length - done);
                chunk.Clear();
                if (done < text.Length)
                    text.Slice(done, Math.Min(take, text.Length - done)).CopyTo(chunk);
                ulong value = BinaryPrimitives.ReadUInt64BigEndian(chunk);
                if (descending)
                    value = ~value;
                Put(key, part.At + mark + done, take, value >> (64 - 8 * take));
            }
        }
    }

    /// <summary>The order of two rows by the columns from one of them on: numbers, then NaN, then missing values.</summary>
    public static int Compare(SortColumn[] by, int from, ColumnData[] left, int leftRow, ColumnData[] right, int rightRow)
    {
        for (int c = from; c < by.Length; c++)
        {
            ColumnData a = left[c], b = right[c];
            int x = Class(a, leftRow), y = Class(b, rightRow);
            if (x != y)
                return x - y;
            if (x != 0)
                continue;
            int order = a.Type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical
                ? a.Utf8(leftRow).SequenceCompareTo(b.Utf8(rightRow))
                : Keys.Compare(a, leftRow, b, rightRow);
            if (order != 0)
                return by[c].Descending ? -Math.Sign(order) : Math.Sign(order);
        }
        return 0;

        static int Class(ColumnData column, int row)
        {
            if (column.IsMissing(row))
                return 2;
            return column.Type.Kind switch
            {
                DataKind.Float64 => double.IsNaN(column.Fixed<double>()[row]) ? 1 : 0,
                DataKind.Float32 => float.IsNaN(column.Fixed<float>()[row]) ? 1 : 0,
                DataKind.Float16 => Half.IsNaN(column.Fixed<Half>()[row]) ? 1 : 0,
                _ => 0
            };
        }
    }
}
