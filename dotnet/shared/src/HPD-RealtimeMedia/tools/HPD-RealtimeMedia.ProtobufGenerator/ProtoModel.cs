namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>The proto3 scalar value types.</summary>
public enum ProtoScalar
{
    Double,
    Float,
    Int32,
    Int64,
    UInt32,
    UInt64,
    SInt32,
    SInt64,
    Fixed32,
    Fixed64,
    SFixed32,
    SFixed64,
    Bool,
    String,
    Bytes,
}

/// <summary>How a field is labelled in proto3.</summary>
public enum FieldLabel
{
    /// <summary>No label: implicit presence, the default value is not written.</summary>
    Implicit,

    /// <summary><c>optional</c>: explicit presence.</summary>
    Optional,

    /// <summary><c>repeated</c>.</summary>
    Repeated,
}

/// <summary>The protobuf wire types.</summary>
public enum WireType
{
    Varint = 0,
    Fixed64 = 1,
    LengthDelimited = 2,
    StartGroup = 3,
    EndGroup = 4,
    Fixed32 = 5,
}

/// <summary>One parsed <c>.proto</c> file.</summary>
public sealed class ProtoFile
{
    public ProtoFile(string path) => Path = path;

    /// <summary>The path the file is known by in <c>import</c> statements, for example <c>livekit_rtc.proto</c>.</summary>
    public string Path { get; }

    public string Package { get; set; } = "";

    public string? CSharpNamespace { get; set; }

    public List<string> Imports { get; } = [];

    public List<ProtoMessage> Messages { get; } = [];

    public List<ProtoEnum> Enums { get; } = [];

    public List<ProtoService> Services { get; } = [];

    /// <summary>True for the built-in well-known types (<c>google/protobuf/*.proto</c>).</summary>
    public bool IsWellKnown { get; init; }
}

/// <summary>A message or enum declaration.</summary>
public abstract class ProtoType
{
    protected ProtoType(string name, ProtoFile file, ProtoMessage? parent)
    {
        Name = name;
        File = file;
        Parent = parent;
        FullName = parent is not null
            ? parent.FullName + "." + name
            : file.Package.Length == 0 ? name : file.Package + "." + name;
    }

    public string Name { get; }

    /// <summary>The package-qualified name without a leading dot, for example <c>livekit.LeaveRequest.Action</c>.</summary>
    public string FullName { get; }

    public ProtoFile File { get; }

    public ProtoMessage? Parent { get; }

    public string? Comment { get; set; }

    public bool Deprecated { get; set; }
}

/// <summary>A message declaration.</summary>
public sealed class ProtoMessage : ProtoType
{
    public ProtoMessage(string name, ProtoFile file, ProtoMessage? parent)
        : base(name, file, parent)
    {
    }

    /// <summary>Fields in declaration order, including <c>oneof</c> members.</summary>
    public List<ProtoField> Fields { get; } = [];

    public List<ProtoOneof> Oneofs { get; } = [];

    public List<ProtoMessage> NestedMessages { get; } = [];

    public List<ProtoEnum> NestedEnums { get; } = [];

    public List<(int Start, int End)> ReservedNumbers { get; } = [];

    public List<string> ReservedNames { get; } = [];
}

/// <summary>A <c>oneof</c> group.</summary>
public sealed class ProtoOneof
{
    public ProtoOneof(string name) => Name = name;

    public string Name { get; }

    public string? Comment { get; set; }

    public List<ProtoField> Fields { get; } = [];
}

/// <summary>A reference to a field's type: a scalar or a named message or enum.</summary>
public sealed class ProtoTypeReference
{
    private ProtoTypeReference(ProtoScalar? scalar, string? name)
    {
        Scalar = scalar;
        Name = name;
    }

    public ProtoScalar? Scalar { get; }

    /// <summary>The name as written in the file (possibly relative, possibly with a leading dot).</summary>
    public string? Name { get; }

    /// <summary>The message or enum the name resolves to; set by <see cref="ProtoSchema"/>.</summary>
    public ProtoType? Resolved { get; internal set; }

    public bool IsScalar => Scalar is not null;

    public bool IsEnum => Resolved is ProtoEnum;

    public bool IsMessage => Resolved is ProtoMessage;

    public static ProtoTypeReference ForScalar(ProtoScalar scalar) => new(scalar, null);

    public static ProtoTypeReference ForName(string name) => new(null, name);

    public override string ToString() => Scalar?.ToString().ToLowerInvariant() ?? Name!;
}

/// <summary>A message field. Map fields carry <see cref="MapKey"/>; <see cref="Type"/> is then the value type.</summary>
public sealed class ProtoField
{
    public ProtoField(ProtoMessage owner, string name, int number, FieldLabel label, ProtoTypeReference type)
    {
        Owner = owner;
        Name = name;
        Number = number;
        Label = label;
        Type = type;
    }

    public ProtoMessage Owner { get; }

    public string Name { get; }

    public int Number { get; }

    public FieldLabel Label { get; }

    public ProtoTypeReference Type { get; }

    public ProtoScalar? MapKey { get; init; }

    public bool IsMap => MapKey is not null;

    public ProtoOneof? Oneof { get; init; }

    public bool Deprecated { get; set; }

    /// <summary>The <c>packed</c> option when the file states it; proto3 packs repeated scalars by default.</summary>
    public bool? PackedOption { get; set; }

    /// <summary>The <c>json_name</c> option when the file states it.</summary>
    public string? JsonNameOption { get; set; }

    public string? Comment { get; set; }

    public bool IsRepeated => Label == FieldLabel.Repeated;

    /// <summary>True when the field tracks presence: <c>optional</c>, a <c>oneof</c> member, or a singular message.</summary>
    public bool HasPresence => Label == FieldLabel.Optional || Oneof is not null || (Label == FieldLabel.Implicit && !IsMap && Type.IsMessage);

    /// <summary>True when the field is written packed: repeated numeric scalars and enums, unless <c>[packed = false]</c>.</summary>
    public bool IsPacked => IsRepeated && !IsMap && PackedOption != false && IsPackable(Type);

    public static bool IsPackable(ProtoTypeReference type) =>
        type.IsEnum || (type.Scalar is { } scalar && scalar is not (ProtoScalar.String or ProtoScalar.Bytes));
}

/// <summary>An enum declaration.</summary>
public sealed class ProtoEnum : ProtoType
{
    public ProtoEnum(string name, ProtoFile file, ProtoMessage? parent)
        : base(name, file, parent)
    {
    }

    public bool AllowAlias { get; set; }

    public List<ProtoEnumValue> Values { get; } = [];

    public List<(int Start, int End)> ReservedNumbers { get; } = [];

    public List<string> ReservedNames { get; } = [];
}

/// <summary>An enum value.</summary>
public sealed class ProtoEnumValue
{
    public ProtoEnumValue(string name, int number)
    {
        Name = name;
        Number = number;
    }

    public string Name { get; }

    public int Number { get; }

    public bool Deprecated { get; set; }

    public string? Comment { get; set; }
}

/// <summary>A service declaration.</summary>
public sealed class ProtoService
{
    public ProtoService(string name, string fullName)
    {
        Name = name;
        FullName = fullName;
    }

    public string Name { get; }

    public string FullName { get; }

    public List<ProtoRpc> Methods { get; } = [];
}

/// <summary>An <c>rpc</c> of a service.</summary>
public sealed class ProtoRpc
{
    public ProtoRpc(string name, ProtoTypeReference request, ProtoTypeReference response, bool clientStreaming, bool serverStreaming)
    {
        Name = name;
        Request = request;
        Response = response;
        ClientStreaming = clientStreaming;
        ServerStreaming = serverStreaming;
    }

    public string Name { get; }

    public ProtoTypeReference Request { get; }

    public ProtoTypeReference Response { get; }

    public bool ClientStreaming { get; }

    public bool ServerStreaming { get; }
}

/// <summary>A problem in a <c>.proto</c> file or the manifest, with its location.</summary>
public sealed class ProtoParseException : Exception
{
    public ProtoParseException(string message)
        : base(message)
    {
    }
}
