namespace HPD.ML.Serialization.Zip;

/// <summary>
/// Stores a scalar type, or a value of one, by its <see cref="TypeCode"/>, whose numbers .NET keeps stable.
/// </summary>
internal static class ScalarCodec
{
    public static void WriteScalarType(this ModelWriter writer, Type type) => writer.Write((byte)CodeOf(type));

    public static Type ReadScalarType(this ModelReader reader)
    {
        var code = (TypeCode)reader.ReadByte();
        return TypeOf(code) ?? throw new InvalidDataException($"{(int)code} is not a known scalar type.");
    }

    public static void WriteScalar(this ModelWriter writer, object value)
    {
        writer.WriteScalarType(value.GetType());
        switch (value)
        {
            case bool v: writer.Write(v); break;
            case char v: writer.Write((ushort)v); break;
            case sbyte v: writer.Write(v); break;
            case byte v: writer.Write(v); break;
            case short v: writer.Write(v); break;
            case ushort v: writer.Write(v); break;
            case int v: writer.Write(v); break;
            case uint v: writer.Write(v); break;
            case long v: writer.Write(v); break;
            case ulong v: writer.Write(v); break;
            case float v: writer.Write(v); break;
            case double v: writer.Write(v); break;
            case decimal v: writer.Write(v); break;
            case DateTime v: writer.Write(v.Ticks); writer.Write((int)v.Kind); break;
            case string v: writer.Write(v); break;
            default: throw NotSupported(value.GetType());
        }
    }

    public static object ReadScalar(this ModelReader reader)
    {
        var type = reader.ReadScalarType();
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => reader.ReadBoolean(),
            TypeCode.Char => (char)reader.ReadUInt16(),
            TypeCode.SByte => reader.ReadSByte(),
            TypeCode.Byte => reader.ReadByte(),
            TypeCode.Int16 => reader.ReadInt16(),
            TypeCode.UInt16 => reader.ReadUInt16(),
            TypeCode.Int32 => reader.ReadInt32(),
            TypeCode.UInt32 => reader.ReadUInt32(),
            TypeCode.Int64 => reader.ReadInt64(),
            TypeCode.UInt64 => reader.ReadUInt64(),
            TypeCode.Single => reader.ReadSingle(),
            TypeCode.Double => reader.ReadDouble(),
            TypeCode.Decimal => reader.ReadDecimal(),
            TypeCode.DateTime => new DateTime(reader.ReadInt64(), reader.ReadEnum<DateTimeKind>()),
            TypeCode.String => reader.ReadString(),
            _ => throw new InvalidDataException($"There is no scalar value of type '{type}'.")
        };
    }

    private static TypeCode CodeOf(Type type)
    {
        var code = Type.GetTypeCode(type);
        return TypeOf(code) == type ? code : throw NotSupported(type); // an enum has its underlying type's code
    }

    private static Type? TypeOf(TypeCode code) => code switch
    {
        TypeCode.Object => typeof(object),
        TypeCode.Boolean => typeof(bool),
        TypeCode.Char => typeof(char),
        TypeCode.SByte => typeof(sbyte),
        TypeCode.Byte => typeof(byte),
        TypeCode.Int16 => typeof(short),
        TypeCode.UInt16 => typeof(ushort),
        TypeCode.Int32 => typeof(int),
        TypeCode.UInt32 => typeof(uint),
        TypeCode.Int64 => typeof(long),
        TypeCode.UInt64 => typeof(ulong),
        TypeCode.Single => typeof(float),
        TypeCode.Double => typeof(double),
        TypeCode.Decimal => typeof(decimal),
        TypeCode.DateTime => typeof(DateTime),
        TypeCode.String => typeof(string),
        _ => null
    };

    private static InvalidOperationException NotSupported(Type type)
        => new($"Cannot save a value of type '{type}': only primitive types, decimal, DateTime and string can be saved here.");
}
