namespace HPD.ML.Serialization.Zip;

using System.Collections.Frozen;
using System.Collections.Immutable;
using HPD.ML.Abstractions;

/// <summary>What the built-in codecs share.</summary>
internal static class CodecHelpers
{
    private sealed class DelegateCodec<T>(
        string typeId, int version, Action<T, ModelWriter> write, Func<ModelReader, T> read) : IModelCodec<T> where T : class
    {
        public string TypeId => typeId;
        public int Version => version;
        public void Write(T value, ModelWriter writer) => write(value, writer);
        public T Read(ModelReader reader) => read(reader);
    }

    public static void Transform<T>(
        this ZipSerializer serializer, string typeId, Action<T, ModelWriter> write, Func<ModelReader, T> read, int version = 1)
        where T : class, ITransform
        => serializer.RegisterTransformCodec(new DelegateCodec<T>(typeId, version, write, read));

    public static void Parameters<T>(
        this ZipSerializer serializer, string typeId, Action<T, ModelWriter> write, Func<ModelReader, T> read, int version = 1)
        where T : class, ILearnedParameters
        => serializer.RegisterParameterCodec(new DelegateCodec<T>(typeId, version, write, read));

    // Enums are stored as their numeric value, so those values are part of the file format.
    public static T ReadEnum<T>(this ModelReader reader) where T : struct, Enum
    {
        int number = reader.ReadInt32();
        var value = (T)Enum.ToObject(typeof(T), number);
        return Enum.IsDefined(value)
            ? value
            : throw new InvalidDataException($"{number} is not a value of '{typeof(T)}'.");
    }

    public static void WriteMap(this ModelWriter writer, IReadOnlyDictionary<string, int> map)
        => WriteMap(writer, map, writer.Write);

    public static void WriteMap(this ModelWriter writer, IReadOnlyDictionary<string, double> map)
        => WriteMap(writer, map, writer.Write);

    public static void WriteMap(this ModelWriter writer, IReadOnlyDictionary<string, string> map)
        => WriteMap(writer, map, writer.Write);

    public static Dictionary<string, int> ReadInt32Map(this ModelReader reader)
        => ReadMap(reader, reader.ReadInt32);

    public static Dictionary<string, double> ReadDoubleMap(this ModelReader reader)
        => ReadMap(reader, reader.ReadDouble);

    public static Dictionary<string, string> ReadStringMap(this ModelReader reader)
        => ReadMap(reader, reader.ReadString);

    private static void WriteMap<TValue>(
        ModelWriter writer, IReadOnlyDictionary<string, TValue> map, Action<TValue> writeValue)
    {
        // Another comparer finds other keys, so a map restored without it would predict differently.
        var comparer = map switch
        {
            Dictionary<string, TValue> d => d.Comparer,
            FrozenDictionary<string, TValue> d => d.Comparer,
            ImmutableDictionary<string, TValue> d => d.KeyComparer,
            _ => StringComparer.Ordinal
        };
        if (!comparer.Equals(EqualityComparer<string>.Default) && !comparer.Equals(StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"Cannot save a dictionary that compares its keys with '{comparer.GetType()}'. Use an ordinal one.");

        writer.Write(map.Count);
        foreach (var (key, value) in map)
        {
            writer.Write(key);
            writeValue(value);
        }
    }

    private static Dictionary<string, TValue> ReadMap<TValue>(ModelReader reader, Func<TValue> readValue)
    {
        int count = reader.ReadCount(sizeof(int));
        var map = new Dictionary<string, TValue>(count);
        for (int i = 0; i < count; i++)
            map.Add(reader.ReadString(), readValue());
        return map;
    }
}
