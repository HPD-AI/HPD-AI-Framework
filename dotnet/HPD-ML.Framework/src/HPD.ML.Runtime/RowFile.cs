namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Rows as a <see cref="FileFeedbackStore"/> writes them.</summary>
internal static class RowFile
{
    private const int Format = 1;

    private sealed record Kind(
        Type Clr, Func<int, Array> Make, Action<BinaryWriter, Array, int> Write, Action<BinaryReader, Array, int> Read);

    private static Kind Of<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read)
        => new(typeof(T), count => new T[count], (w, a, i) => write(w, ((T[])a)[i]), (r, a, i) => ((T[])a)[i] = read(r));

    // The place of a kind here is how a file names it: add at the end only.
    private static readonly Kind[] Kinds =
    [
        Of<float>((w, x) => w.Write(x), r => r.ReadSingle()),
        Of<double>((w, x) => w.Write(x), r => r.ReadDouble()),
        Of<int>((w, x) => w.Write(x), r => r.ReadInt32()),
        Of<long>((w, x) => w.Write(x), r => r.ReadInt64()),
        Of<uint>((w, x) => w.Write(x), r => r.ReadUInt32()),
        Of<bool>((w, x) => w.Write(x), r => r.ReadBoolean()),
        Of<string?>((w, x) => Maybe(w, x, w.Write), r => r.ReadBoolean() ? r.ReadString() : null),
        Of<float[]?>((w, x) => Maybe(w, x, v => Many(w, v, w.Write)), r => Many(r, r.ReadSingle)),
        Of<double[]?>((w, x) => Maybe(w, x, v => Many(w, v, w.Write)), r => Many(r, r.ReadDouble)),
        Of<byte[]?>((w, x) => Maybe(w, x, v => Many(w, v, w.Write)), r => Many(r, r.ReadByte)),
        Of<DateTime>((w, x) => w.Write(x.ToBinary()), r => DateTime.FromBinary(r.ReadInt64())),
        Of<DateTimeOffset>(
            (w, x) => { w.Write(x.Ticks); w.Write(x.Offset.Ticks); },
            r => new DateTimeOffset(r.ReadInt64(), new TimeSpan(r.ReadInt64())))
    ];

    private static void Maybe<T>(BinaryWriter writer, T? value, Action<T> write) where T : class
    {
        writer.Write(value is not null);
        if (value is not null)
            write(value);
    }

    private static void Many<T>(BinaryWriter writer, T[] values, Action<T> write)
    {
        writer.Write(values.Length);
        foreach (var value in values)
            write(value);
    }

    private static T[]? Many<T>(BinaryReader reader, Func<T> read)
    {
        if (!reader.ReadBoolean())
            return null;
        var values = new T[Count(reader)];
        for (int i = 0; i < values.Length; i++)
            values[i] = read();
        return values;
    }

    /// <summary>A count, which cannot be more than the bytes left, so that a damaged file does not ask for memory.</summary>
    private static int Count(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        return count >= 0 && count <= reader.BaseStream.Length - reader.BaseStream.Position ? count : throw Damaged();
    }

    private static InvalidDataException Damaged() => new("A file of kept rows is damaged.");

    public static void Write(BinaryWriter writer, FeedbackRows kept)
    {
        var rows = Materializer.Read(kept.Rows);
        int count = (int)rows.RowCount!.Value;
        writer.Write(Format);
        writer.Write(kept.Id);
        writer.Write(kept.At.UtcTicks);
        writer.Write(count);
        writer.Write(rows.Schema.Columns.Count);
        foreach (var column in rows.Schema.Columns)
        {
            int kind = Array.FindIndex(Kinds, k => k.Clr == column.Type.ClrType);
            if (kind < 0)
                throw new NotSupportedException(
                    $"Column '{column.Name}' holds {column.Type.ClrType.Name}, which cannot be kept in a file.");
            writer.Write(column.Name);
            writer.Write((byte)kind);
            writer.Write(column.Type.IsVector);
            writer.Write(column.Type.Dimensions?.Count ?? -1);
            foreach (int dimension in column.Type.Dimensions ?? [])
                writer.Write(dimension);
            var values = rows.Column(column.Name);
            for (int i = 0; i < count; i++)
                Kinds[kind].Write(writer, values, i);
        }

        writer.Write(kept.Places?.Count ?? -1);
        foreach (int place in kept.Places ?? [])
            writer.Write(place);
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
        var schema = new List<IColumn>(columns);
        var values = new Dictionary<string, Array>(StringComparer.Ordinal);
        for (int c = 0; c < columns; c++)
        {
            string name = reader.ReadString();
            int kind = reader.ReadByte();
            if (kind >= Kinds.Length)
                throw Damaged();
            bool vector = reader.ReadBoolean();
            int dimensions = reader.ReadInt32();
            int[]? shape = null;
            if (dimensions >= 0)
            {
                shape = new int[Math.Min(dimensions, 16)];
                for (int i = 0; i < shape.Length; i++)
                    shape[i] = reader.ReadInt32();
            }

            var array = Kinds[kind].Make(count);
            for (int i = 0; i < count; i++)
                Kinds[kind].Read(reader, array, i);
            schema.Add(new Column(name, new FieldType(Kinds[kind].Clr, vector, shape)));
            values[name] = array;
        }

        int places = reader.ReadInt32();
        int[]? where = null;
        if (places >= 0)
        {
            where = new int[Math.Min(places, count)];
            for (int i = 0; i < where.Length; i++)
                where[i] = reader.ReadInt32();
        }

        return new(id, at, Materializer.Create(new Schema(schema), values, count), where);
    }
}
