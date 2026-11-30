namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>
/// A set of parsed files with one symbol table. Names resolve with protobuf scoping: a relative name
/// is looked up from the innermost enclosing scope outwards; a leading dot makes it fully qualified.
/// <c>google.protobuf.Duration</c>, <c>Timestamp</c> and <c>Empty</c> are built in.
/// </summary>
public sealed class ProtoSchema
{
    /// <summary>The well-known types the generator supports, by full name.</summary>
    public static readonly IReadOnlyList<string> WellKnownTypeNames = ["google.protobuf.Duration", "google.protobuf.Empty", "google.protobuf.Timestamp"];

    private static readonly (string Path, string Source)[] WellKnownFiles =
    [
        ("google/protobuf/duration.proto", "syntax = \"proto3\"; package google.protobuf; message Duration { int64 seconds = 1; int32 nanos = 2; }"),
        ("google/protobuf/empty.proto", "syntax = \"proto3\"; package google.protobuf; message Empty { }"),
        ("google/protobuf/timestamp.proto", "syntax = \"proto3\"; package google.protobuf; message Timestamp { int64 seconds = 1; int32 nanos = 2; }"),
    ];

    private readonly Dictionary<string, ProtoType> _types = new(StringComparer.Ordinal);
    private readonly HashSet<string> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProtoService> _services = new(StringComparer.Ordinal);

    public ProtoSchema(IEnumerable<ProtoFile> files)
    {
        var all = new List<ProtoFile>();
        foreach ((string path, string source) in WellKnownFiles)
        {
            all.Add(ProtoParser.Parse(source, path, isWellKnown: true));
        }

        foreach (ProtoFile file in files)
        {
            if (all.Any(existing => existing.Path == file.Path))
            {
                throw new ProtoParseException($"{file.Path}: the file is given twice or replaces a built-in file");
            }

            all.Add(file);
        }

        Files = all;
        foreach (ProtoFile file in all)
        {
            string package = file.Package;
            while (package.Length > 0)
            {
                _packages.Add(package);
                int dot = package.LastIndexOf('.');
                package = dot < 0 ? "" : package[..dot];
            }

            foreach (ProtoMessage message in file.Messages)
            {
                Register(message);
            }

            foreach (ProtoEnum protoEnum in file.Enums)
            {
                Register(protoEnum);
            }

            foreach (ProtoService service in file.Services)
            {
                if (_types.ContainsKey(service.FullName) || !_services.TryAdd(service.FullName, service))
                {
                    throw new ProtoParseException($"{file.Path}: '{service.FullName}' is already defined");
                }
            }
        }
    }

    /// <summary>The built-in well-known files followed by the given files.</summary>
    public IReadOnlyList<ProtoFile> Files { get; }

    public IReadOnlyDictionary<string, ProtoType> Types => _types;

    public IReadOnlyDictionary<string, ProtoService> Services => _services;

    /// <summary>
    /// Resolves <paramref name="name"/> as written inside <paramref name="scope"/> (a message, or a package
    /// when null). Returns the full names that were tried, for a skip list or an error message.
    /// </summary>
    public ProtoType? Resolve(string name, ProtoMessage? scope, string package, out IReadOnlyList<string> candidates)
    {
        if (name.StartsWith('.'))
        {
            string full = name[1..];
            candidates = [full];
            return _types.GetValueOrDefault(full);
        }

        // protoc: find the innermost scope that defines the first component, then require the rest there.
        string first = name.Split('.')[0];
        var tried = new List<string>();
        foreach (string prefix in Scopes(scope, package))
        {
            string firstCandidate = prefix.Length == 0 ? first : prefix + "." + first;
            string fullCandidate = prefix.Length == 0 ? name : prefix + "." + name;
            tried.Add(fullCandidate);
            if (_types.ContainsKey(firstCandidate) || _packages.Contains(firstCandidate))
            {
                if (_types.TryGetValue(fullCandidate, out ProtoType? type))
                {
                    candidates = tried;
                    return type;
                }

                // A package or type of that name exists here but the rest does not: protoc stops here.
                if (name.Contains('.'))
                {
                    candidates = tried;
                    return null;
                }
            }
        }

        candidates = tried;
        return null;
    }

    /// <summary>Resolves a type reference in place; throws when it does not resolve.</summary>
    public ProtoType ResolveOrThrow(ProtoTypeReference reference, ProtoMessage? scope, ProtoFile file)
    {
        if (reference.Resolved is not null)
        {
            return reference.Resolved;
        }

        ProtoType? type = Resolve(reference.Name!, scope, file.Package, out IReadOnlyList<string> candidates);
        if (type is null)
        {
            throw new ProtoParseException($"{file.Path}: type '{reference.Name}' is not defined (looked for {string.Join(", ", candidates)})");
        }

        reference.Resolved = type;
        return type;
    }

    private static IEnumerable<string> Scopes(ProtoMessage? scope, string package)
    {
        for (ProtoMessage? current = scope; current is not null; current = current.Parent)
        {
            yield return current.FullName;
        }

        string remaining = package;
        while (remaining.Length > 0)
        {
            yield return remaining;
            int dot = remaining.LastIndexOf('.');
            remaining = dot < 0 ? "" : remaining[..dot];
        }

        yield return "";
    }

    private void Register(ProtoType type)
    {
        if (!_types.TryAdd(type.FullName, type))
        {
            throw new ProtoParseException($"{type.File.Path}: '{type.FullName}' is already defined");
        }

        if (type is ProtoMessage message)
        {
            foreach (ProtoMessage nested in message.NestedMessages)
            {
                Register(nested);
            }

            foreach (ProtoEnum nested in message.NestedEnums)
            {
                Register(nested);
            }
        }
    }
}
