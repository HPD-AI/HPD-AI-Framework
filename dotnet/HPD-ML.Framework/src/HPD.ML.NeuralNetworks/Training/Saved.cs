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
