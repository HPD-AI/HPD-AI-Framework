namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>
/// The generator's input list (<c>messages.txt</c>). One statement per line; <c>#</c> starts a comment.
/// <list type="bullet">
/// <item><c>source &lt;text&gt;</c>: provenance written into every generated header (required, once).</item>
/// <item><c>namespace &lt;C# namespace&gt;</c>: namespace of the generated types (required, once).</item>
/// <item><c>&lt;package.Message&gt;</c>: a root message; the generator emits it and its transitive closure.</item>
/// <item><c>skip &lt;package.Type&gt;</c>: a type left out of the closure. Fields of that type are not generated and
/// are skipped (and counted as unknown) when read. Every skip must be reached, so none goes stale.</item>
/// </list>
/// </summary>
public sealed class GeneratorManifest
{
    public required string Source { get; init; }

    public required string Namespace { get; init; }

    public required IReadOnlyList<string> Roots { get; init; }

    public required IReadOnlyList<string> Skips { get; init; }

    public static GeneratorManifest Parse(string text, string path = "messages.txt")
    {
        string? source = null;
        string? ns = null;
        var roots = new List<string>();
        var skips = new List<string>();
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            int hash = line.IndexOf('#');
            if (hash >= 0)
            {
                line = line[..hash];
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            string[] parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            switch (parts[0])
            {
                case "source":
                    source = source is null ? Argument(parts, path, index) : throw Error(path, index, "'source' is given twice");
                    break;
                case "namespace":
                    ns = ns is null ? Argument(parts, path, index) : throw Error(path, index, "'namespace' is given twice");
                    if (ns.Split('.').Any(static part => part.Length == 0 || !CSharpNames.IsIdentifier(part)))
                    {
                        throw Error(path, index, $"'{ns}' is not a C# namespace");
                    }

                    break;
                case "skip":
                    string skip = TypeName(Argument(parts, path, index), path, index);
                    if (skips.Contains(skip, StringComparer.Ordinal))
                    {
                        throw Error(path, index, $"'{skip}' is skipped twice");
                    }

                    skips.Add(skip);
                    break;
                default:
                    if (parts.Length != 1)
                    {
                        throw Error(path, index, $"unknown statement '{parts[0]}'");
                    }

                    string root = TypeName(parts[0], path, index);
                    if (roots.Contains(root, StringComparer.Ordinal))
                    {
                        throw Error(path, index, $"'{root}' is listed twice");
                    }

                    roots.Add(root);
                    break;
            }
        }

        if (source is null)
        {
            throw new ProtoParseException($"{path}: missing 'source' statement");
        }

        if (ns is null)
        {
            throw new ProtoParseException($"{path}: missing 'namespace' statement");
        }

        if (roots.Count == 0)
        {
            throw new ProtoParseException($"{path}: no root messages");
        }

        foreach (string skip in skips)
        {
            if (roots.Contains(skip, StringComparer.Ordinal))
            {
                throw new ProtoParseException($"{path}: '{skip}' is both a root and skipped");
            }
        }

        return new GeneratorManifest { Source = source, Namespace = ns, Roots = roots, Skips = skips };
    }

    private static string Argument(string[] parts, string path, int index)
    {
        if (parts.Length != 2 || parts[1].Length == 0)
        {
            throw Error(path, index, $"'{parts[0]}' needs a value");
        }

        return parts[1];
    }

    private static string TypeName(string name, string path, int index)
    {
        string trimmed = name.TrimStart('.');
        if (trimmed.Split('.').Any(static part => part.Length == 0 || !CSharpNames.IsIdentifier(part)) || !trimmed.Contains('.'))
        {
            throw Error(path, index, $"'{name}' is not a package-qualified type name");
        }

        return trimmed;
    }

    private static ProtoParseException Error(string path, int index, string message) => new($"{path}({index + 1}): {message}");
}
