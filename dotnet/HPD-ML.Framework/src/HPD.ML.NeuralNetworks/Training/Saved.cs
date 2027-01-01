namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;

/// <summary>Named numbers as a checkpoint holds them.</summary>
internal sealed record Saved(string Name, int[] Shape, float[] Data)
{
    public void Write(BinaryWriter writer)
    {
        writer.Write(Name);
        writer.Write((byte)ElementType.Float32);
        writer.Write(Shape.Length);
        foreach (int size in Shape)
            writer.Write(size);
        writer.Write(Data.Length);
        writer.Write(MemoryMarshal.AsBytes(Data.AsSpan()));
    }

    public static Saved Read(BinaryReader reader)
    {
        string name = reader.ReadString();
        if ((ElementType)reader.ReadByte() is var format && format != ElementType.Float32)
            throw new InvalidDataException($"'{name}' is saved as {format} numbers, which this version does not read.");
        var shape = new int[reader.ReadInt32()];
        for (int i = 0; i < shape.Length; i++)
            shape[i] = reader.ReadInt32();
        var data = new float[reader.ReadInt32()];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
        return new(name, shape, data);
    }
}

/// <summary>What an optimizer remembers about one weight, as a checkpoint holds it.</summary>
/// <param name="Weight">The name the weight is saved under.</param>
/// <param name="Optimizer">What changes it and with which settings.</param>
internal sealed record Remembered(string Weight, string Optimizer, List<Saved> Saved)
{
    public void Write(BinaryWriter writer)
    {
        writer.Write(Weight);
        writer.Write(Optimizer);
        writer.Write(Saved.Count);
        foreach (var one in Saved)
            one.Write(writer);
    }

    public static Remembered Read(BinaryReader reader)
    {
        string weight = reader.ReadString(), optimizer = reader.ReadString();
        var saved = new List<Saved>();
        for (int i = reader.ReadInt32(); i > 0; i--)
            saved.Add(NeuralNetworks.Saved.Read(reader));
        return new(weight, optimizer, saved);
    }
}
