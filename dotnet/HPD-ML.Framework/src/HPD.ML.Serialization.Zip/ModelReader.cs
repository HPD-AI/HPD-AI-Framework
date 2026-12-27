namespace HPD.ML.Serialization.Zip;

using System.Text;
using HPD.ML.Abstractions;

/// <summary>Reads what <see cref="ModelWriter"/> wrote, in the same order.</summary>
public sealed class ModelReader : BinaryReader
{
    private readonly ArchiveReader _archive;
    private readonly int _index;

    internal ModelReader(ArchiveReader archive, int index, byte[] data)
        : base(new MemoryStream(data, writable: false), Encoding.UTF8)
    {
        _archive = archive;
        _index = index;
    }

    public T ReadTransform<T>() where T : class, ITransform
        => As<T>(_archive.ReadTransform(ReadReference()));

    public ITransform ReadTransform() => ReadTransform<ITransform>();

    public T ReadParameters<T>() where T : class, ILearnedParameters
        => As<T>(_archive.ReadParameters(ReadReference()));

    public override string ReadString()
        => string.Create(ReadCount(sizeof(char)), this, static (chars, reader) =>
        {
            for (int i = 0; i < chars.Length; i++)
                chars[i] = (char)reader.ReadUInt16();
        });

    public string? ReadOptionalString() => ReadBoolean() ? ReadString() : null;

    public int[] ReadInt32Array()
    {
        var values = new int[ReadCount(sizeof(int))];
        for (int i = 0; i < values.Length; i++) values[i] = ReadInt32();
        return values;
    }

    public float[] ReadSingleArray()
    {
        var values = new float[ReadCount(sizeof(float))];
        for (int i = 0; i < values.Length; i++) values[i] = ReadSingle();
        return values;
    }

    public double[] ReadDoubleArray()
    {
        var values = new double[ReadCount(sizeof(double))];
        for (int i = 0; i < values.Length; i++) values[i] = ReadDouble();
        return values;
    }

    public string[] ReadStringArray()
    {
        var values = new string[ReadCount(sizeof(int))];
        for (int i = 0; i < values.Length; i++) values[i] = ReadString();
        return values;
    }

    /// <summary>
    /// Reads an element count, and throws if the remaining data is too short for that many elements
    /// of at least <paramref name="minimumElementSize"/> bytes.
    /// </summary>
    public int ReadCount(int minimumElementSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumElementSize);
        int count = ReadInt32();
        if (count < 0 || (long)count * minimumElementSize > BaseStream.Length - BaseStream.Position)
            throw new InvalidDataException($"The data is too short for {count} elements.");
        return count;
    }

    /// <summary>An archive never refers forwards, so a malformed one cannot send the reader in circles.</summary>
    private int ReadReference()
    {
        int index = ReadInt32();
        return index >= 0 && index < _index
            ? index
            : throw new InvalidDataException($"Invalid reference to component {index}.");
    }

    private static T As<T>(object value) where T : class
        => value as T ?? throw new InvalidDataException($"Expected '{typeof(T)}' but found '{value.GetType()}'.");
}
