namespace HPD.RealtimeMedia.ProtobufGenerator;

/// <summary>Per-type code fragments shared by the emitters: C# types, wire types, sizes, reads, writes.</summary>
internal sealed class FieldCode
{
    private readonly GeneratorModel _model;
    private readonly string _runtime;

    public FieldCode(GeneratorModel model)
    {
        _model = model;
        _runtime = "global::" + model.Manifest.Namespace + ".";
    }

    public string Writer => _runtime + "ProtoWriter";

    public string Reader => _runtime + "ProtoReader";

    public string WireTypeEnum => _runtime + "ProtoWireType";

    public string Runtime(string name) => _runtime + name;

    public static WireType WireTypeOf(ProtoTypeReference type) => type.Scalar switch
    {
        null when type.IsEnum => WireType.Varint,
        null => WireType.LengthDelimited,
        ProtoScalar.Double or ProtoScalar.Fixed64 or ProtoScalar.SFixed64 => WireType.Fixed64,
        ProtoScalar.Float or ProtoScalar.Fixed32 or ProtoScalar.SFixed32 => WireType.Fixed32,
        ProtoScalar.String or ProtoScalar.Bytes => WireType.LengthDelimited,
        _ => WireType.Varint,
    };

    public static WireType WireTypeOf(ProtoScalar scalar) => WireTypeOf(ProtoTypeReference.ForScalar(scalar));

    public static uint Tag(int number, WireType wireType) => ((uint)number << 3) | (uint)wireType;

    public static int TagSize(int number) => VarintSize((uint)number << 3);

    public static int VarintSize(uint value)
    {
        int size = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            size++;
        }

        return size;
    }

    public string WireTypeName(WireType wireType) => WireTypeEnum + "." + wireType switch
    {
        WireType.Varint => "Varint",
        WireType.Fixed64 => "Fixed64",
        WireType.LengthDelimited => "LengthDelimited",
        WireType.Fixed32 => "Fixed32",
        WireType.StartGroup => "StartGroup",
        _ => "EndGroup",
    };

    /// <summary>The C# type of one value (not the collection).</summary>
    public string ValueType(ProtoTypeReference type) => type.Scalar switch
    {
        ProtoScalar.Double => "double",
        ProtoScalar.Float => "float",
        ProtoScalar.Int32 or ProtoScalar.SInt32 or ProtoScalar.SFixed32 => "int",
        ProtoScalar.Int64 or ProtoScalar.SInt64 or ProtoScalar.SFixed64 => "long",
        ProtoScalar.UInt32 or ProtoScalar.Fixed32 => "uint",
        ProtoScalar.UInt64 or ProtoScalar.Fixed64 => "ulong",
        ProtoScalar.Bool => "bool",
        ProtoScalar.String => "string",
        ProtoScalar.Bytes => "global::System.ReadOnlyMemory<byte>",
        _ => _model.CSharpTypeName(type.Resolved!),
    };

    public string ValueType(ProtoScalar scalar) => ValueType(ProtoTypeReference.ForScalar(scalar));

    public static bool IsValueType(ProtoTypeReference type) => type.IsEnum || (type.Scalar is { } scalar && scalar != ProtoScalar.String);

    /// <summary>The default value expression of an implicit-presence field.</summary>
    public string DefaultValue(ProtoTypeReference type) => type.Scalar switch
    {
        ProtoScalar.String => "\"\"",
        ProtoScalar.Bytes => "global::System.ReadOnlyMemory<byte>.Empty",
        ProtoScalar.Bool => "false",
        null when type.IsEnum => "default",
        null => "new " + ValueType(type) + "()",
        _ => "0",
    };

    /// <summary>The condition under which an implicit-presence scalar is written (it differs from its default).</summary>
    public static string IsNotDefault(ProtoTypeReference type, string value) => type.Scalar switch
    {
        ProtoScalar.String => value + ".Length != 0",
        ProtoScalar.Bytes => "!" + value + ".IsEmpty",
        ProtoScalar.Bool => value,
        ProtoScalar.Float => "global::System.BitConverter.SingleToInt32Bits(" + value + ") != 0",
        ProtoScalar.Double => "global::System.BitConverter.DoubleToInt64Bits(" + value + ") != 0",
        null => "(int)" + value + " != 0",
        _ => value + " != 0",
    };

    /// <summary>The encoded size of one value without its tag (length prefix included).</summary>
    public string SizeOf(ProtoTypeReference type, string value) => type.Scalar switch
    {
        ProtoScalar.Double or ProtoScalar.Fixed64 or ProtoScalar.SFixed64 => "8",
        ProtoScalar.Float or ProtoScalar.Fixed32 or ProtoScalar.SFixed32 => "4",
        ProtoScalar.Bool => "1",
        ProtoScalar.Int32 => Writer + ".ComputeInt32Size(" + value + ")",
        ProtoScalar.Int64 => Writer + ".ComputeInt64Size(" + value + ")",
        ProtoScalar.UInt32 => Writer + ".ComputeUInt32Size(" + value + ")",
        ProtoScalar.UInt64 => Writer + ".ComputeUInt64Size(" + value + ")",
        ProtoScalar.SInt32 => Writer + ".ComputeSInt32Size(" + value + ")",
        ProtoScalar.SInt64 => Writer + ".ComputeSInt64Size(" + value + ")",
        ProtoScalar.String => Writer + ".ComputeStringSize(" + value + ")",
        ProtoScalar.Bytes => Writer + ".ComputeBytesSize(" + value + ".Span)",
        null when type.IsEnum => Writer + ".ComputeEnumSize((int)" + value + ")",
        _ => Writer + ".ComputeMessageSize(" + value + ")",
    };

    public static int? FixedSize(ProtoTypeReference type) => type.Scalar switch
    {
        ProtoScalar.Double or ProtoScalar.Fixed64 or ProtoScalar.SFixed64 => 8,
        ProtoScalar.Float or ProtoScalar.Fixed32 or ProtoScalar.SFixed32 => 4,
        ProtoScalar.Bool => 1,
        _ => null,
    };

    /// <summary>The statement that writes one value (without its tag).</summary>
    public static string Write(ProtoTypeReference type, string value) => type.Scalar switch
    {
        ProtoScalar.Bytes => "writer.WriteBytes(" + value + ".Span);",
        null when type.IsEnum => "writer.WriteEnum((int)" + value + ");",
        null => "writer.WriteMessage(" + value + ");",
        { } scalar => "writer.Write" + MethodSuffix(scalar) + "(" + value + ");",
    };

    /// <summary>The expression that reads one scalar or enum value.</summary>
    public string Read(ProtoTypeReference type) => type.Scalar switch
    {
        null when type.IsEnum => "(" + ValueType(type) + ")reader.ReadEnum()",
        null => throw new InvalidOperationException("messages are read with ReadMessage"),
        { } scalar => "reader.Read" + MethodSuffix(scalar) + "()",
    };

    public static string MethodSuffix(ProtoScalar scalar) => scalar switch
    {
        ProtoScalar.Double => "Double",
        ProtoScalar.Float => "Float",
        ProtoScalar.Int32 => "Int32",
        ProtoScalar.Int64 => "Int64",
        ProtoScalar.UInt32 => "UInt32",
        ProtoScalar.UInt64 => "UInt64",
        ProtoScalar.SInt32 => "SInt32",
        ProtoScalar.SInt64 => "SInt64",
        ProtoScalar.Fixed32 => "Fixed32",
        ProtoScalar.Fixed64 => "Fixed64",
        ProtoScalar.SFixed32 => "SFixed32",
        ProtoScalar.SFixed64 => "SFixed64",
        ProtoScalar.Bool => "Bool",
        ProtoScalar.String => "String",
        _ => "Bytes",
    };

    public static string ProtoTypeName(ProtoField field)
    {
        string value = field.Type.Scalar is { } scalar ? scalar.ToString().ToLowerInvariant() : field.Type.Resolved?.FullName ?? field.Type.Name!;
        if (field.IsMap)
        {
            return $"map<{field.MapKey!.Value.ToString().ToLowerInvariant()}, {value}>";
        }

        return field.Label switch
        {
            FieldLabel.Repeated => "repeated " + value,
            FieldLabel.Optional => "optional " + value,
            _ => value,
        };
    }
}
