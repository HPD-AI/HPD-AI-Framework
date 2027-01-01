namespace HPD.ML.DataSources.Tests;

using System.Globalization;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The files in Parquet/Fixtures, which pyarrow wrote (see make_fixtures.py), and what pyarrow reads from them.</summary>
internal static class Fixtures
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Parquet", "Fixtures", name);

    public static IDataHandle Open(string name, ParquetOptions? options = null) => ParquetDataHandle.Create(Path(name), options);

    public static Dictionary<string, JsonElement[]> Expected(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path(name)));
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.Clone()).ToArray());
    }

    /// <summary>Every column of the data, row by row, against the values of the rows of these numbers.</summary>
    public static void Matches(IDataHandle data, Dictionary<string, JsonElement[]> expected, ReadOptions? options = null, long[]? rows = null)
    {
        options ??= new();
        int row = 0;
        foreach (var batch in data.Batches(options))
            using (batch)
            {
                for (int c = 0; c < batch.Schema.Count; c++)
                    for (int i = 0; i < batch.Rows; i++)
                        Same(expected[batch.Schema[c].Name][rows?[row + i] ?? row + i], batch[c], i, $"{batch.Schema[c].Name}[{row + i}]");
                row += batch.Rows;
            }
        Assert.Equal(rows?.Length ?? expected.Values.First().Length, row);
    }

    private static void Same(JsonElement expected, ColumnData column, int row, string where)
    {
        bool missing = column.IsMissing(row);
        Assert.True(missing == (expected.ValueKind == JsonValueKind.Null), $"{where}: expected {expected}, missing is {missing}");
        if (missing)
            return;
        var type = column.Type;
        switch (type.Kind)
        {
            case DataKind.Text:
                Assert.Equal(expected.GetString(), column.Text().GetString(row));
                break;
            case DataKind.Bytes:
                Assert.Equal(expected.GetString(), Hex(column.Text()[row]));
                break;
            case DataKind.List:
            {
                var list = column.List();
                var (start, count) = list.Range(row);
                Assert.True(expected.GetArrayLength() == count, $"{where}: expected {expected}, got {count} values");
                for (int k = 0; k < count; k++)
                    Same(expected[k], list.Child, start + k, $"{where}[{k}]");
                break;
            }
            case DataKind.Map:
            {
                var list = column.List();
                var (start, count) = list.Range(row);
                Assert.True(expected.GetArrayLength() == count, $"{where}: expected {expected}, got {count} entries");
                for (int k = 0; k < count; k++)
                    Same(expected[k], list.Child, start + k, $"{where}[{k}]");
                break;
            }
            case DataKind.Struct:
            {
                var fields = column.Struct();
                for (int f = 0; f < fields.Fields.Count; f++)
                    Same(expected.GetProperty(fields.Fields[f].Name), fields[f], row, $"{where}.{fields.Fields[f].Name}");
                break;
            }
            case DataKind.Vector:
            {
                var vector = column.Column<float>();
                Assert.Equal(expected.GetArrayLength(), vector.Width);
                for (int k = 0; k < vector.Width; k++)
                {
                    bool there = vector.ElementValidity[row * vector.Width + k];
                    Assert.Equal(expected[k].ValueKind != JsonValueKind.Null, there);
                    if (there)
                        Assert.Equal(Number(expected[k]), (double)vector.Row(row)[k]);
                }
                break;
            }
            case DataKind.Bool: Assert.Equal(expected.GetBoolean(), column.Column<bool>()[row]); break;
            case DataKind.Int8: Assert.Equal(expected.GetSByte(), column.Column<sbyte>()[row]); break;
            case DataKind.Int16: Assert.Equal(expected.GetInt16(), column.Column<short>()[row]); break;
            case DataKind.Int32 or DataKind.Date: Assert.Equal(expected.GetInt32(), column.Column<int>()[row]); break;
            case DataKind.Int64 or DataKind.Time or DataKind.Timestamp: Assert.Equal(expected.GetInt64(), column.Column<long>()[row]); break;
            case DataKind.UInt8: Assert.Equal(expected.GetByte(), column.Column<byte>()[row]); break;
            case DataKind.UInt16: Assert.Equal(expected.GetUInt16(), column.Column<ushort>()[row]); break;
            case DataKind.UInt32: Assert.Equal(expected.GetUInt32(), column.Column<uint>()[row]); break;
            case DataKind.UInt64: Assert.Equal(ulong.Parse(expected.GetString()!, CultureInfo.InvariantCulture), column.Column<ulong>()[row]); break;
            case DataKind.Float16: Assert.Equal(Number(expected), (double)column.Column<Half>()[row]); break;
            case DataKind.Float32: Assert.Equal(Number(expected), (double)column.Column<float>()[row]); break;
            case DataKind.Float64: Assert.Equal(Number(expected), column.Column<double>()[row]); break;
            case DataKind.Decimal: Assert.Equal(Int128.Parse(expected.GetString()!, CultureInfo.InvariantCulture), column.Column<Int128>()[row]); break;
            case DataKind.Uuid: Assert.Equal(expected.GetString(), column.Column<UInt128>()[row].ToString("x32")); break;
            default: Assert.Fail($"{where}: no comparison for {type}"); break;
        }
    }

    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    private static double Number(JsonElement e) => e.ValueKind != JsonValueKind.String ? e.GetDouble() : e.GetString() switch
    {
        "NaN" => double.NaN,
        "Infinity" => double.PositiveInfinity,
        _ => double.NegativeInfinity
    };
}
