namespace HPD.ML.DataSources;

using System.Text.Json;
using HPD.ML.Abstractions;

/// <summary>
/// What our own writer says in a file's metadata about a column that the format has no way to say: that a list is a
/// vector and of which shape, and a timestamp's time zone. Others ignore it. A column is named by its place in the
/// tree: its number, then the numbers of the fields or elements below it.
/// </summary>
internal sealed record Note(int[] Path, int[]? Shape, string? Zone)
{
    public const string Key = "hpd.ml";
    /// <summary>The key of what a file made by CacheTo was made of.</summary>
    public const string CacheKey = "hpd.ml.cache";

    public static string Write(IReadOnlyList<Note> notes)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var note in notes)
            {
                json.WriteStartObject();
                Numbers("path", note.Path);
                if (note.Shape is not null)
                    Numbers("shape", note.Shape);
                if (note.Zone is not null)
                    json.WriteString("zone", note.Zone);
                json.WriteEndObject();
            }
            json.WriteEndArray();

            void Numbers(string name, int[] numbers)
            {
                json.WriteStartArray(name);
                foreach (int number in numbers)
                    json.WriteNumberValue(number);
                json.WriteEndArray();
            }
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Changes the types of the columns that the note speaks of. What does not fit the file is left as it is.</summary>
    public static void Apply(string text, IReadOnlyList<Node> columns)
    {
        bool changed = false;
        try
        {
            using var json = JsonDocument.Parse(text);
            foreach (var entry in json.RootElement.EnumerateArray())
            {
                int[] path = [.. entry.GetProperty("path").EnumerateArray().Select(n => n.GetInt32())];
                Node? node = null;
                var below = columns;
                foreach (int at in path)
                {
                    node = (uint)at < (uint)below.Count ? below[at] : null;
                    below = node?.Children ?? [];
                }
                if (node is null)
                    continue;
                if (entry.TryGetProperty("shape", out var dimensions))
                {
                    int[] shape = [.. dimensions.EnumerateArray().Select(n => n.GetInt32())];
                    long size = 1;
                    foreach (int length in shape)
                        size = length > 0 && size * length <= 1 << 24 ? size * length : 0;
                    if (shape.Length > 0 && size > 0 && node is { Kind: NodeKind.List, Problem: null, Children: [{ Kind: NodeKind.Leaf } leaf] }
                        && leaf.Type.Kind is not (DataKind.Text or DataKind.Bytes))
                    {
                        (node.VectorSize, node.Type) = ((int)size, DataType.Vector(leaf.Type, shape));
                        changed = true;
                    }
                }
                else if (entry.TryGetProperty("zone", out var zone) && zone.GetString() is { } name
                    && node.Type is { Kind: DataKind.Timestamp, TimeZone: "UTC" } time)
                {
                    node.Type = DataType.Timestamp(time.Unit, name);
                    changed = true;
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // A note that is not ours, or is damaged, says nothing.
        }
        if (changed)
            foreach (var column in columns)
                Retype(column);
    }

    // The types of what holds a column that changed.
    private static void Retype(Node node)
    {
        foreach (var child in node.Children)
            Retype(child);
        node.Type = node.Kind switch
        {
            NodeKind.List when node.VectorSize == 0 => DataType.List(node.Children[0].Type),
            NodeKind.Struct => DataType.Struct([.. node.Children.Select(c => new DataField(c.Name, c.Type))]),
            NodeKind.Map when node.Children[0] is { Kind: NodeKind.Struct } entry
                => DataType.Map(entry.Children[0].Type, entry.Children[1].Type),
            _ => node.Type
        };
    }
}
