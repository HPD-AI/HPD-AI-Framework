namespace HPD.ML.NeuralNetworks;

using System.Buffers.Binary;
using System.Text.Json;

/// <summary>
/// The weights of a published network in the <c>safetensors</c> format: the length of a header, the header as JSON with
/// each tensor's name, type, sizes and place, and then the numbers.
/// </summary>
public sealed class SafeTensorsFile
{
    private readonly record struct Entry(string Type, int[] Shape, long Start, int Length);

    private readonly Dictionary<string, Entry> _entries = [];
    private readonly string _path;
    private readonly long _data;

    private SafeTensorsFile(string path)
    {
        _path = path;
        using var file = File.OpenRead(path);
        Span<byte> first = stackalloc byte[8];
        file.ReadExactly(first);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(first);
        if (size > (ulong)Math.Min(file.Length - 8, 100_000_000))
            throw Damaged("its header is longer than the file");
        byte[] header = new byte[(int)size];
        file.ReadExactly(header);
        _data = 8 + (long)size;

        try
        {
            using var json = JsonDocument.Parse(header);
            foreach (var tensor in json.RootElement.EnumerateObject())
            {
                if (tensor.Name == "__metadata__")
                    continue;
                string type = tensor.Value.GetProperty("dtype").GetString()!;
                int[] shape = [.. tensor.Value.GetProperty("shape").EnumerateArray().Select(s => s.GetInt32())];
                var offsets = tensor.Value.GetProperty("data_offsets");
                long start = offsets[0].GetInt64(), end = offsets[1].GetInt64();
                if (start < 0 || end < start || end > file.Length - _data || end - start > Array.MaxLength)
                    throw Damaged($"'{tensor.Name}' is outside the file");
                if (Width(type) is > 0 and var width
                    && shape.Aggregate((Int128)width, (all, s) => s < 0 ? -1 : all * s) != end - start)
                    throw Damaged($"'{tensor.Name}' does not have as many numbers as its sizes say");
                if (!_entries.TryAdd(tensor.Name, new(type, shape, start, (int)(end - start))))
                    throw Damaged($"'{tensor.Name}' is there twice");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
            or FormatException or IndexOutOfRangeException)
        {
            throw Damaged("its header cannot be read: " + error.Message);
        }
    }

    /// <summary>Reads the header. The numbers are read when asked for.</summary>
    public static SafeTensorsFile Open(string path) => new(path);

    /// <summary>The names of the tensors in the file.</summary>
    public IReadOnlyCollection<string> Names => _entries.Keys;

    /// <summary>The sizes of a tensor.</summary>
    public IReadOnlyList<int> Shape(string name) => Find(name).Shape;

    /// <summary>The numbers of a tensor as 32-bit floats, row after row. It may be stored in 32 or 16 bits.</summary>
    public float[] Read(string name)
    {
        var entry = Find(name);
        var numbers = GC.AllocateUninitializedArray<float>(entry.Length / WidthOf(name, entry));
        Read(name, numbers);
        return numbers;
    }

    /// <summary>The same into an array of the caller, which holds as many as the tensor.</summary>
    internal void Read(string name, Span<float> numbers)
    {
        var entry = Find(name);
        int width = WidthOf(name, entry);
        using var file = File.OpenRead(_path);
        file.Position = _data + entry.Start;

        // A piece at a time, so that reading a large tensor takes little memory beside its numbers.
        byte[] bytes = new byte[Math.Min(entry.Length, 1 << 20)];
        for (int at = 0, count; at < numbers.Length; at += count)
        {
            count = Math.Min(numbers.Length - at, bytes.Length / width);
            file.ReadExactly(bytes, 0, count * width);
            for (int i = 0; i < count; i++)
            {
                var one = bytes.AsSpan(i * width, width);
                numbers[at + i] = entry.Type switch
                {
                    "F32" => BinaryPrimitives.ReadSingleLittleEndian(one),
                    "F16" => (float)BinaryPrimitives.ReadHalfLittleEndian(one),
                    // BF16 is the upper half of a float.
                    _ => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadUInt16LittleEndian(one) << 16)
                };
            }
        }
    }

    private int WidthOf(string name, Entry entry)
        => Width(entry.Type) is > 0 and var width
            ? width
            : throw new InvalidDataException($"'{name}' in '{_path}' is stored as {entry.Type}; only F32, F16 and BF16 can be read.");

    private static int Width(string type) => type switch { "F32" => 4, "F16" or "BF16" => 2, _ => 0 };

    private Entry Find(string name)
        => _entries.TryGetValue(name, out var entry) ? entry : throw new InvalidDataException($"'{_path}' has no tensor '{name}'.");

    private InvalidDataException Damaged(string why) => new($"'{_path}' is not a safetensors file that can be read: {why}.");
}
