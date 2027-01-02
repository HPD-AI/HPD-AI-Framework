namespace HPD.ML.DataSources.Tests;

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Random tables of every type that Parquet is written from, and their values in one plain form.</summary>
public static class RandomTables
{
    public static Table Make(int seed, int rows, int batchRows = 4096)
    {
        var random = new Random(seed);
        var fields = new List<DataField>();
        int columns = random.Next(1, 9);
        for (int i = 0; i < columns; i++)
            fields.Add(new($"c{i}", TypeOf(random, 0)));
        var schema = new DataSchema(fields);
        double gaps = random.Next(3) switch { 0 => 0, 1 => 0.1, _ => 0.6 };
        var batches = new List<ColumnBatch>();
        for (int start = 0; start < rows; start += batchRows)
        {
            int count = Math.Min(batchRows, rows - start);
            batches.Add(new(schema, [.. fields.Select(f => Column(random, f.Type, count, gaps))], count));
        }
        return Table.From(schema, batches, batchRows);
    }

    private static TimeUnit Unit(Random r) => (TimeUnit)r.Next(1, 4);

    public static DataType TypeOf(Random r, int depth)
    {
        switch (r.Next(depth < 2 ? 28 : 24))
        {
            case 0: return DataType.Bool;
            case 1: return DataType.Int8;
            case 2: return DataType.Int16;
            case 3: return DataType.Int32;
            case 4: return DataType.Int64;
            case 5: return DataType.UInt8;
            case 6: return DataType.UInt16;
            case 7: return DataType.UInt32;
            case 8: return DataType.UInt64;
            case 9: return DataType.Float16;
            case 10: return DataType.Float32;
            case 11: return DataType.Float64;
            case 12: return DataType.Date;
            case 13: return DataType.Time(Unit(r));
            case 14: return DataType.Timestamp(Unit(r), r.Next(3) switch { 0 => null, 1 => "UTC", _ => "Europe/Paris" });
            case 15:
            case 16:
                int precision = r.Next(1, 39);
                return DataType.Decimal(precision, r.Next(0, precision + 1));
            case 17: return DataType.Uuid;
            case 18:
            case 19: return DataType.Text;
            case 20: return DataType.Bytes;
            case 21: return DataType.Categorical(new CategoryMap("a", "b", "", "ünï", new string('x', 90)));
            case 22:
            case 23:
                var element = r.Next(4) switch { 0 => DataType.Float32, 1 => DataType.Float64, 2 => DataType.Int32, _ => DataType.Bool };
                return r.Next(3) == 0 ? DataType.Vector(element, 2, 3) : DataType.Vector(element, r.Next(1, 9));
            case 24: return DataType.List(TypeOf(r, depth + 1));
            case 25:
                return DataType.Struct([.. Enumerable.Range(0, r.Next(1, 4)).Select(i => new DataField($"f{i}", TypeOf(r, depth + 1)))]);
            case 26: return DataType.Map(r.Next(2) == 0 ? DataType.Text : DataType.Int32, TypeOf(r, depth + 1));
            default: return DataType.List(DataType.List(TypeOf(r, 2)));
        }
    }

    public static ColumnData Column(Random r, DataType type, int rows, double gaps, bool required = false)
    {
        bool Gap() => !required && r.NextDouble() < gaps;
        // Few distinct values make dictionaries; many make plain pages.
        bool few = r.Next(2) == 0;
        long Whole(long low, long high) => few ? (low > 0 ? low : 0) + r.Next(5) : r.NextInt64(low, high);

        ColumnData Fixed<T>(Func<T> next) where T : unmanaged
        {
            using var writer = new ColumnWriter<T>(type, rows);
            for (int i = 0; i < rows; i++)
                if (Gap())
                    writer.AppendMissing();
                else
                    writer.Append(next());
            return writer.Finish();
        }

        switch (type.Kind)
        {
            case DataKind.Bool: return Fixed(() => r.Next(2) == 0);
            case DataKind.Int8: return Fixed(() => (sbyte)Whole(sbyte.MinValue, sbyte.MaxValue + 1));
            case DataKind.Int16: return Fixed(() => (short)Whole(short.MinValue, short.MaxValue + 1));
            case DataKind.Int32: return Fixed(() => (int)Whole(int.MinValue, int.MaxValue + 1L));
            case DataKind.Int64: return Fixed(() => Whole(long.MinValue, long.MaxValue));
            case DataKind.UInt8: return Fixed(() => (byte)Whole(0, 256));
            case DataKind.UInt16: return Fixed(() => (ushort)Whole(0, 65536));
            case DataKind.UInt32: return Fixed(() => unchecked((uint)Whole(int.MinValue, int.MaxValue)));
            case DataKind.UInt64: return Fixed(() => unchecked((ulong)Whole(long.MinValue, long.MaxValue)));
            case DataKind.Float16: return Fixed(() => (Half)Real());
            case DataKind.Float32: return Fixed(() => (float)Real());
            case DataKind.Float64: return Fixed(Real);
            case DataKind.Date: return Fixed(() => (int)Whole(-100_000, 100_000));
            case DataKind.Time:
                long day = type.Unit == TimeUnit.Millisecond ? 86_400_000L : type.Unit == TimeUnit.Microsecond ? 86_400_000_000L : 86_400_000_000_000L;
                return Fixed(() => Whole(0, day));
            case DataKind.Timestamp:
                long per = type.Unit == TimeUnit.Millisecond ? 1000L : type.Unit == TimeUnit.Microsecond ? 1_000_000L : 1_000_000_000L;
                return Fixed(() => Whole(-5_000_000_000L * per, 7_000_000_000L * per));
            case DataKind.Decimal:
                var most = BigInteger.Pow(10, type.Precision) - 1;
                return Fixed(() =>
                {
                    var bytes = new byte[20];
                    r.NextBytes(bytes);
                    var value = new BigInteger(bytes, isUnsigned: true) % (few ? BigInteger.Min(3, most + 1) : most + 1);
                    return (Int128)(r.Next(2) == 0 ? -value : value);
                });
            case DataKind.Uuid:
                return Fixed(() => few ? (UInt128)r.Next(3) : new UInt128((ulong)r.NextInt64() * 3, (ulong)r.NextInt64() * 5));
            case DataKind.Text or DataKind.Bytes:
            {
                using var text = new TextBuilder(type);
                for (int i = 0; i < rows; i++)
                    if (Gap())
                        text.AppendMissing();
                    else if (type.Kind == DataKind.Text)
                        text.Append(Word());
                    else
                    {
                        var bytes = new byte[few ? r.Next(3) : r.Next(100)];
                        r.NextBytes(bytes);
                        if (r.Next(10) == 0)
                            Array.Fill(bytes, (byte)0xFF);
                        text.Append((ReadOnlySpan<byte>)bytes);
                    }
                return text.Finish();
            }
            case DataKind.Categorical:
                using (var codes = new ColumnWriter<int>(capacity: rows))
                {
                    for (int i = 0; i < rows; i++)
                        if (Gap())
                            codes.AppendMissing();
                        else
                            codes.Append(r.Next(type.Categories!.Count));
                    return ColumnData.Categorical(codes.Finish(), type.Categories!);
                }
            case DataKind.Vector:
                return type.Element!.Kind switch
                {
                    DataKind.Float32 => Vectors(() => (float)Real()),
                    DataKind.Float64 => Vectors(Real),
                    DataKind.Int32 => Vectors(() => r.Next()),
                    _ => Vectors(() => r.Next(2) == 0)
                };
            case DataKind.List or DataKind.Map:
            {
                using var lists = new ListBuilder();
                int total = 0;
                for (int i = 0; i < rows; i++)
                    if (Gap())
                        lists.AppendMissing();
                    else
                    {
                        int count = r.Next(4) == 0 ? 0 : r.Next(1, 5);
                        lists.Append(count);
                        total += count;
                    }
                var child = type.Kind == DataKind.List ? Column(r, type.Element!, total, gaps)
                    : ColumnData.Struct(
                        [("key", Column(r, type.Element!.Fields[0].Type, total, 0, required: true)),
                         ("value", Column(r, type.Element.Fields[1].Type, total, gaps))]);
                return lists.Finish(child, type);
            }
            default:
            {
                var fields = type.Fields.Select(f => (f.Name, Column(r, f.Type, rows, gaps))).ToArray();
                return ColumnData.Struct(fields, Enumerable.Range(0, rows).Where(_ => Gap()).ToArray());
            }
        }

        double Real() => r.Next(12) switch
        {
            0 => double.NaN,
            1 => double.PositiveInfinity,
            2 => double.NegativeInfinity,
            3 => 0.0,
            4 => -0.0,
            _ => few ? r.Next(4) : (r.NextDouble() - 0.5) * 1000
        };

        string Word() => (few ? r.Next(3) : r.Next(9)) switch
        {
            0 => "",
            1 => "a",
            2 => "héllo 😀",
            3 => new string('z', r.Next(60, 200)),
            4 => string.Concat(Enumerable.Repeat("é", r.Next(30, 60))),
            _ => r.Next().ToString(CultureInfo.InvariantCulture)
        };

        ColumnData Vectors<T>(Func<T> next) where T : unmanaged
        {
            using var writer = new ColumnWriter<T>(type, rows);
            for (int i = 0; i < rows; i++)
                if (Gap())
                    writer.AppendMissingRow();
                else
                    for (int k = 0; k < type.Size; k++)
                        if (r.NextDouble() < gaps / 3)
                            writer.AppendMissing();
                        else
                            writer.Append(next());
            return writer.Finish();
        }
    }

    /// <summary>
    /// A value as JSON: numbers as text (floating ones as the bits of a double, all NaN alike), times in their unit,
    /// decimals unscaled, bytes and UUIDs in hex, and structs and map entries as pairs.
    /// </summary>
    public static JsonNode? Value(ColumnData column, int row)
    {
        if (!column.Validity[row])
            return null;
        var type = column.Type;
        switch (type.Kind)
        {
            case DataKind.Text or DataKind.Categorical: return column.Text().GetString(row);
            case DataKind.Bytes: return Convert.ToHexString(column.Text()[row]);
            case DataKind.Struct:
                var pairs = new JsonArray();
                for (int i = 0; i < type.Fields.Count; i++)
                    pairs.Add((JsonNode)new JsonArray(type.Fields[i].Name, Value(column.Struct()[i], row)));
                return pairs;
            case DataKind.List or DataKind.Map:
                var lists = column.List();
                var (start, count) = lists.Range(row);
                var items = new JsonArray();
                for (int k = start; k < start + count; k++)
                    items.Add((JsonNode?)(type.Kind == DataKind.List ? Value(lists.Child, k)
                        : new JsonArray(Value(lists.Child.Struct()[0], k), Value(lists.Child.Struct()[1], k))));
                return items;
            case DataKind.Vector:
                var values = new JsonArray();
                for (int k = 0; k < type.Size; k++)
                    values.Add((JsonNode?)Element(column, type.Element!.Kind, row * type.Size + k, vector: true));
                return values;
            default: return Element(column, type.Kind, row, vector: false);
        }
    }

    private static JsonNode? Element(ColumnData column, DataKind kind, int at, bool vector)
    {
        JsonNode? Of<T>(Func<T, string> text) where T : unmanaged
        {
            var typed = column.Column<T>();
            return (vector ? typed.ElementValidity : typed.Validity)[at] ? JsonValue.Create(text(typed.Values[at])) : null;
        }

        static string Bits(double value) => double.IsNaN(value) ? "nan" : BitConverter.DoubleToInt64Bits(value).ToString("x16");

        return kind switch
        {
            DataKind.Bool => Of<bool>(v => v ? "1" : "0"),
            DataKind.Int8 => Of<sbyte>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.Int16 => Of<short>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.Int32 or DataKind.Date => Of<int>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.Int64 or DataKind.Time or DataKind.Timestamp => Of<long>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.UInt8 => Of<byte>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.UInt16 => Of<ushort>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.UInt32 => Of<uint>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.UInt64 => Of<ulong>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.Float16 => Of<Half>(v => Bits((double)v)),
            DataKind.Float32 => Of<float>(v => Bits(v)),
            DataKind.Float64 => Of<double>(Bits),
            DataKind.Decimal => Of<Int128>(v => v.ToString(CultureInfo.InvariantCulture)),
            DataKind.Uuid => Of<UInt128>(v => v.ToString("x32")),
            _ => throw new NotSupportedException(kind.ToString())
        };
    }

    /// <summary>The rows of data, each an array of its columns' values as text.</summary>
    public static List<string> Rows(IDataHandle data, ReadOptions? options = null)
    {
        var rows = new List<string>();
        foreach (var batch in data.Batches(options))
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                    rows.Add(new JsonArray([.. Enumerable.Range(0, batch.Schema.Count).Select(c => Value(batch[c], row))]).ToJsonString());
        return rows;
    }
}
