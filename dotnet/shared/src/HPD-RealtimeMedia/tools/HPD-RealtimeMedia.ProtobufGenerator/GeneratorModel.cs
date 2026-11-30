namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>A field left out because its type is skipped in the manifest.</summary>
public sealed record OmittedField(ProtoField Field, string SkippedType);

/// <summary>The C# names of one generated message's members.</summary>
public sealed class MessageNames
{
    public required IReadOnlyDictionary<ProtoField, string> Properties { get; init; }

    public required IReadOnlyDictionary<ProtoOneof, OneofNames> Oneofs { get; init; }
}

/// <summary>The C# names generated for one <c>oneof</c>.</summary>
public sealed record OneofNames(string CaseEnum, string CaseProperty, string ClearMethod, string Storage, string CaseStorage);

/// <summary>
/// The transitive closure of the manifest's roots over the schema, with C# names assigned. Type
/// references of every included field are resolved; fields of skipped types are listed in
/// <see cref="Omitted"/> and are not generated.
/// </summary>
public sealed class GeneratorModel
{
    private static readonly HashSet<string> ReservedMemberNames = new(StringComparer.Ordinal)
    {
        "Types", "WriteTo", "CalculateSize", "MergeFrom", "ReadFrom", "Parse", "UnknownFieldCount",
        "Equals", "GetHashCode", "ToString", "GetType", "MemberwiseClone", "Finalize", "ReferenceEquals",
    };

    private readonly HashSet<ProtoType> _included = [];
    private readonly Dictionary<ProtoField, OmittedField> _omitted = [];
    private readonly Dictionary<ProtoMessage, MessageNames> _names = [];

    public GeneratorModel(ProtoSchema schema, GeneratorManifest manifest)
    {
        Schema = schema;
        Manifest = manifest;
        var skips = new HashSet<string>(manifest.Skips, StringComparer.Ordinal);
        var usedSkips = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<ProtoMessage>();

        void Include(ProtoType type)
        {
            if (!_included.Add(type))
            {
                return;
            }

            if (type is ProtoMessage message)
            {
                queue.Enqueue(message);
            }

            if (type.Parent is not null)
            {
                Include(type.Parent);
            }
        }

        foreach (string root in manifest.Roots)
        {
            if (!schema.Types.TryGetValue(root, out ProtoType? type))
            {
                throw new ProtoParseException($"messages.txt: root '{root}' is not defined in the .proto files");
            }

            if (type is not ProtoMessage)
            {
                throw new ProtoParseException($"messages.txt: root '{root}' is an enum; list messages only");
            }

            Include(type);
        }

        while (queue.Count > 0)
        {
            ProtoMessage message = queue.Dequeue();
            foreach (ProtoField field in message.Fields)
            {
                if (field.Type.IsScalar)
                {
                    continue;
                }

                ProtoType? resolved = schema.Resolve(field.Type.Name!, message, message.File.Package, out IReadOnlyList<string> candidates);
                string? skipped = resolved is not null
                    ? (skips.Contains(resolved.FullName) ? resolved.FullName : null)
                    : candidates.FirstOrDefault(skips.Contains);
                if (skipped is not null)
                {
                    _omitted[field] = new OmittedField(field, skipped);
                    usedSkips.Add(skipped);
                    continue;
                }

                if (resolved is null)
                {
                    throw new ProtoParseException(
                        $"{message.File.Path}: field '{message.FullName}.{field.Name}' has type '{field.Type.Name}', which is not defined " +
                        $"(looked for {string.Join(", ", candidates)}). Add its .proto file or 'skip' the type in messages.txt.");
                }

                if (field.IsMap && resolved is not (ProtoMessage or ProtoEnum))
                {
                    throw new ProtoParseException($"{message.File.Path}: map value type of '{message.FullName}.{field.Name}' is invalid");
                }

                field.Type.Resolved = resolved;
                Include(resolved);
            }
        }

        foreach (string skip in manifest.Skips)
        {
            if (!usedSkips.Contains(skip))
            {
                throw new ProtoParseException($"messages.txt: 'skip {skip}' is not reached by any included field; remove it");
            }
        }

        foreach (ProtoType type in _included)
        {
            if (type is ProtoMessage message)
            {
                ValidateTypeName(message);
                _names[message] = AssignNames(message);
            }
            else
            {
                ValidateTypeName(type);
                ValidateEnumNames((ProtoEnum)type);
            }
        }

        Omitted = _omitted.Values
            .OrderBy(static omitted => omitted.Field.Owner.FullName, StringComparer.Ordinal)
            .ThenBy(static omitted => omitted.Field.Number)
            .ToArray();
    }

    public ProtoSchema Schema { get; }

    public GeneratorManifest Manifest { get; }

    public IReadOnlyCollection<ProtoType> Included => _included;

    public IReadOnlyList<OmittedField> Omitted { get; }

    /// <summary>Every included message, ordered by full name.</summary>
    public IEnumerable<ProtoMessage> Messages => _included.OfType<ProtoMessage>().OrderBy(static m => m.FullName, StringComparer.Ordinal);

    /// <summary>Every included enum, ordered by full name.</summary>
    public IEnumerable<ProtoEnum> Enums => _included.OfType<ProtoEnum>().OrderBy(static e => e.FullName, StringComparer.Ordinal);

    public bool IsIncluded(ProtoType type) => _included.Contains(type);

    public bool IsOmitted(ProtoField field) => _omitted.ContainsKey(field);

    public OmittedField? GetOmitted(ProtoField field) => _omitted.GetValueOrDefault(field);

    public MessageNames NamesOf(ProtoMessage message) => _names[message];

    /// <summary>The generated fields of a message in field-number order (the canonical write order).</summary>
    public IEnumerable<ProtoField> FieldsInNumberOrder(ProtoMessage message) =>
        message.Fields.Where(field => !IsOmitted(field)).OrderBy(static field => field.Number);

    /// <summary>The <c>oneof</c>s of a message that keep at least one generated member.</summary>
    public IEnumerable<ProtoOneof> OneofsOf(ProtoMessage message) =>
        message.Oneofs.Where(oneof => oneof.Fields.Any(field => !IsOmitted(field)));

    /// <summary>The fully qualified C# name of a generated type.</summary>
    public string CSharpTypeName(ProtoType type)
    {
        string name = CSharpNames.Escape(type.Name);
        if (type.Parent is not null)
        {
            return CSharpTypeName(type.Parent) + ".Types." + name;
        }

        return "global::" + NamespaceOf(type) + "." + name;
    }

    /// <summary>The C# namespace of a top-level generated type.</summary>
    public string NamespaceOf(ProtoType type) => type.File.IsWellKnown ? Manifest.Namespace + ".WellKnownTypes" : Manifest.Namespace;

    /// <summary>The name of the C# enum member for an enum value.</summary>
    public static string EnumMemberName(ProtoEnum protoEnum, ProtoEnumValue value) => CSharpNames.ToEnumValueName(protoEnum.Name, value.Name);

    private static void ValidateTypeName(ProtoType type)
    {
        if (!CSharpNames.IsIdentifier(type.Name))
        {
            throw new ProtoParseException($"{type.File.Path}: '{type.FullName}' is not a valid C# type name");
        }

        if (type.Parent is not null && type.Name == "Types")
        {
            throw new ProtoParseException($"{type.File.Path}: nested type '{type.FullName}' collides with the generated 'Types' class");
        }
    }

    private static void ValidateEnumNames(ProtoEnum protoEnum)
    {
        var names = new Dictionary<string, ProtoEnumValue>(StringComparer.Ordinal);
        foreach (ProtoEnumValue value in protoEnum.Values)
        {
            string name = EnumMemberName(protoEnum, value);
            if (names.TryGetValue(name, out ProtoEnumValue? other))
            {
                throw new ProtoParseException($"{protoEnum.File.Path}: enum '{protoEnum.FullName}' values '{other.Name}' and '{value.Name}' both become '{name}' in C#");
            }

            names[name] = value;
        }
    }

    private MessageNames AssignNames(ProtoMessage message)
    {
        var used = new HashSet<string>(ReservedMemberNames, StringComparer.Ordinal) { message.Name };
        string Unique(string candidate)
        {
            while (!used.Add(candidate))
            {
                candidate += "_";
            }

            return candidate;
        }

        var properties = new Dictionary<ProtoField, string>();
        foreach (ProtoField field in message.Fields)
        {
            if (!IsOmitted(field))
            {
                properties[field] = Unique(CSharpNames.ToPascalCase(field.Name));
            }
        }

        var oneofs = new Dictionary<ProtoOneof, OneofNames>();
        foreach (ProtoOneof oneof in OneofsOf(message))
        {
            string pascal = CSharpNames.ToPascalCase(oneof.Name);
            oneofs[oneof] = new OneofNames(
                Unique(pascal + "OneofCase"),
                Unique(pascal + "Case"),
                Unique("Clear" + pascal),
                "_" + char.ToLowerInvariant(pascal[0]) + pascal[1..] + "Value",
                "_" + char.ToLowerInvariant(pascal[0]) + pascal[1..] + "Case");
        }

        return new MessageNames { Properties = properties, Oneofs = oneofs };
    }
}
