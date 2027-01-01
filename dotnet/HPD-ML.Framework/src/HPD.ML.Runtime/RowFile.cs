namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Rows as a <see cref="FileFeedbackStore"/> writes them.</summary>
internal static class RowFile
{
    private const int Format = 2;
    private const int MostNested = 8;

    /// <returns>How many rows there were.</returns>
    public static int Write(BinaryWriter writer, FeedbackRows kept)
    {
        using var rows = kept.Rows.ToTable();
        int count = (int)rows.RowCount!.Value;
        writer.Write(Format);
        writer.Write(kept.Id);
        writer.Write(kept.At.UtcTicks);
        writer.Write(count);
        writer.Write(rows.Schema.Count);
        for (int c = 0; c < rows.Schema.Count; c++)
        {
            var field = rows.Schema[c];
            writer.Write(field.Name);
            WriteType(writer, field.Name, field.Type);
            foreach (var batch in rows.Batches)
                for (int row = 0; row < batch.Rows; row++)
                    WriteValue(writer, batch[c].GetValue(row), field.Type);
        }

        writer.Write(kept.Places?.Count ?? -1);
        foreach (int place in kept.Places ?? [])
            writer.Write(place);
        return count;
    }

    public static (string Id, DateTimeOffset At, int Rows) ReadHeader(BinaryReader reader)
    {
        if (reader.ReadInt32() != Format)
            throw Damaged();
        var id = reader.ReadString();
        var at = new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero);
        return (id, at, Count(reader));
    }

    public static FeedbackRows Read(BinaryReader reader)
    {
        var (id, at, count) = ReadHeader(reader);
        int columns = Count(reader);
        var fields = new DataField[columns];
        var data = new ColumnData[columns];
        try
        {
            for (int c = 0; c < columns; c++)
            {
                string name = reader.ReadString();
                var type = ReadType(reader, 0);
                var values = new object?[count];
                for (int i = 0; i < count; i++)
                    values[i] = ReadValue(reader, type);
                (fields[c], data[c]) = (new(name, type), ColumnData.FromArray(values, type));
            }

            int places = reader.ReadInt32();
            int[]? where = null;
            if (places >= 0)
            {
                where = new int[Math.Min(places, count)];
                for (int i = 0; i < where.Length; i++)
                    where[i] = reader.ReadInt32();
            }

            var schema = new DataSchema(fields);
            var table = Table.From(schema, [new ColumnBatch(schema, data, count)]);
            data = [];
            return new(id, at, table, where);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            throw Damaged();
        }
        finally
        {
            foreach (var column in data)
                column?.Dispose();
        }
    }

    // A kind is written by its number in DataKind, to which new ones are added at the end.
    private static void WriteType(BinaryWriter writer, string column, DataType type)
    {
        writer.Write((byte)type.Kind);
        switch (type.Kind)
        {
            case DataKind.Time:
                writer.Write((byte)type.Unit);
                break;
            case DataKind.Timestamp:
                writer.Write((byte)type.Unit);
                writer.Write(type.TimeZone ?? "");
                break;
            case DataKind.Decimal:
                writer.Write(type.Precision);
                writer.Write(type.Scale);
                break;
            case DataKind.Categorical:
                writer.Write(type.Categories!.Count);
                for (int i = 0; i < type.Categories.Count; i++)
                    writer.Write(type.Categories[i]);
                break;
            case DataKind.Vector:
                writer.Write(type.Shape.Count);
                foreach (int length in type.Shape)
                    writer.Write(length);
                WriteType(writer, column, type.Element!);
                break;
            case DataKind.List:
                WriteType(writer, column, type.Element!);
                break;
            case DataKind.Sparse or DataKind.Struct or DataKind.Map or DataKind.Large:
                throw new NotSupportedException($"Column '{column}' holds {type}, which cannot be kept.");
        }
    }

    private static DataType ReadType(BinaryReader reader, int depth)
    {
        if (depth > MostNested)
            throw Damaged();
        var kind = (DataKind)reader.ReadByte();
        switch (kind)
        {
            case DataKind.Bool: return DataType.Bool;
            case DataKind.Int8: return DataType.Int8;
            case DataKind.Int16: return DataType.Int16;
            case DataKind.Int32: return DataType.Int32;
            case DataKind.Int64: return DataType.Int64;
            case DataKind.UInt8: return DataType.UInt8;
            case DataKind.UInt16: return DataType.UInt16;
            case DataKind.UInt32: return DataType.UInt32;
            case DataKind.UInt64: return DataType.UInt64;
            case DataKind.Float16: return DataType.Float16;
            case DataKind.Float32: return DataType.Float32;
            case DataKind.Float64: return DataType.Float64;
            case DataKind.Date: return DataType.Date;
            case DataKind.Uuid: return DataType.Uuid;
            case DataKind.Text: return DataType.Text;
            case DataKind.Bytes: return DataType.Bytes;
            case DataKind.Time: return DataType.Time((TimeUnit)reader.ReadByte());
            case DataKind.Timestamp:
                var unit = (TimeUnit)reader.ReadByte();
                var zone = reader.ReadString();
                return DataType.Timestamp(unit, zone.Length == 0 ? null : zone);
            case DataKind.Decimal: return DataType.Decimal(reader.ReadInt32(), reader.ReadInt32());
            case DataKind.Categorical:
                var values = new string[Count(reader)];
                for (int i = 0; i < values.Length; i++)
                    values[i] = reader.ReadString();
                return DataType.Categorical(new CategoryMap(values));
            case DataKind.Vector:
                var shape = new int[Math.Min(Count(reader), 16)];
                for (int i = 0; i < shape.Length; i++)
                    shape[i] = reader.ReadInt32();
                return DataType.Vector(ReadType(reader, depth + 1), shape);
            case DataKind.List: return DataType.List(ReadType(reader, depth + 1));
            default: throw Damaged();
        }
    }

    // Whether it is there, and then what it holds.
    private static void WriteValue(BinaryWriter writer, object? value, DataType type)
    {
        writer.Write(value is not null);
        switch (value)
        {
            case null: break;
            case bool v: writer.Write(v); break;
            case sbyte v: writer.Write(v); break;
            case short v: writer.Write(v); break;
            case int v: writer.Write(v); break;
            case long v: writer.Write(v); break;
            case byte v: writer.Write(v); break;
            case ushort v: writer.Write(v); break;
            case uint v: writer.Write(v); break;
            case ulong v: writer.Write(v); break;
            case Half v: writer.Write(v); break;
            case float v: writer.Write(v); break;
            case double v: writer.Write(v); break;
            case decimal v: writer.Write(v); break;
            case string v: writer.Write(v); break;
            case Guid v: writer.Write(v.ToByteArray()); break;
            case DateOnly v: writer.Write(v.DayNumber); break;
            case TimeOnly v: writer.Write(v.Ticks); break;
            case DateTime v: writer.Write(v.ToBinary()); break;
            case byte[] v when type.Kind == DataKind.Bytes:
                writer.Write(v.Length);
                writer.Write(v);
                break;
            case Array v:
                writer.Write(v.Length);
                foreach (var item in v)
                    WriteValue(writer, item, type.Element!);
                break;
        }
    }

    private static object? ReadValue(BinaryReader reader, DataType type)
    {
        if (!reader.ReadBoolean())
            return null;
        switch (type.Kind)
        {
            case DataKind.Bool: return reader.ReadBoolean();
            case DataKind.Int8: return reader.ReadSByte();
            case DataKind.Int16: return reader.ReadInt16();
            case DataKind.Int32: return reader.ReadInt32();
            case DataKind.Int64: return reader.ReadInt64();
            case DataKind.UInt8: return reader.ReadByte();
            case DataKind.UInt16: return reader.ReadUInt16();
            case DataKind.UInt32: return reader.ReadUInt32();
            case DataKind.UInt64: return reader.ReadUInt64();
            case DataKind.Float16: return reader.ReadHalf();
            case DataKind.Float32: return reader.ReadSingle();
            case DataKind.Float64: return reader.ReadDouble();
            case DataKind.Decimal: return reader.ReadDecimal();
            case DataKind.Text or DataKind.Categorical: return reader.ReadString();
            case DataKind.Uuid: return new Guid(reader.ReadBytes(16));
            case DataKind.Date: return DateOnly.FromDayNumber(reader.ReadInt32());
            case DataKind.Time: return new TimeOnly(reader.ReadInt64());
            case DataKind.Timestamp: return DateTime.FromBinary(reader.ReadInt64());
            case DataKind.Bytes: return reader.ReadBytes(Count(reader));
            default:
                var items = new object?[Count(reader)];
                for (int i = 0; i < items.Length; i++)
                    items[i] = ReadValue(reader, type.Element!);
                return items;
        }
    }

    /// <summary>A count, which cannot be more than the bytes left, so that a damaged file does not ask for memory.</summary>
    private static int Count(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        return count >= 0 && count <= reader.BaseStream.Length - reader.BaseStream.Position ? count : throw Damaged();
    }

    private static InvalidDataException Damaged() => new("A file of kept rows is damaged.");
}
