namespace HPD.ML.DataSources;

/// <summary>
/// Thrift's compact protocol, as Parquet's footer and page headers are written. Every length is checked against the bytes
/// that are there, and nesting is bounded (the format's own structures nest a few deep), so damaged input ends in <see cref="InvalidDataException"/>.
/// </summary>
internal ref struct Thrift(ReadOnlySpan<byte> bytes, int maxDepth = 64)
{
    public const byte True = 1, False = 2, I8 = 3, I16 = 4, I32 = 5, I64 = 6, Double = 7, Binary = 8, List = 9, Set = 10, Map = 11, Struct = 12, Uuid = 13;

    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _depth;

    public int Position { get; private set; }

    private static InvalidDataException Early() => Bad("it ends early");

    public static InvalidDataException Bad(string what) => new($"The Parquet metadata is damaged: {what}.");

    public byte Byte() => Position < _bytes.Length ? _bytes[Position++] : throw Early();

    public ulong Varint()
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            byte next = Byte();
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80)
                return value;
        }
        throw Bad("a number is longer than 64 bits");
    }

    public long Long()
    {
        ulong value = Varint();
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    public int Int()
    {
        long value = Long();
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : throw Bad("a 32-bit number is out of range");
    }

    public ReadOnlySpan<byte> Bytes()
    {
        ulong length = Varint();
        if (length > (ulong)(_bytes.Length - Position))
            throw Early();
        var result = _bytes.Slice(Position, (int)length);
        Position += (int)length;
        return result;
    }

    public string Text() => System.Text.Encoding.UTF8.GetString(Bytes());

    /// <summary>Enters a struct. Call <see cref="Next"/> until it returns false.</summary>
    public int Begin()
    {
        if (++_depth > maxDepth)
            throw Bad($"structures nest more than {maxDepth} deep");
        return 0;
    }

    /// <summary>The next field of the struct, or false at its end.</summary>
    public bool Next(ref int id, out byte type)
    {
        byte header = Byte();
        type = (byte)(header & 0x0F);
        if (header == 0)
        {
            _depth--;
            return false;
        }
        int delta = header >> 4;
        id = delta == 0 ? Int() : id + delta;
        return true;
    }

    /// <summary>The number of elements of a list, which is at most the bytes that are left.</summary>
    public int Count(byte expected)
    {
        byte header = Byte();
        ulong count = (ulong)(header >> 4);
        if (count == 15)
            count = Varint();
        int type = header & 0x0F;
        if (type != expected && count != 0)
            throw Bad($"a list holds elements of kind {type}, not {expected}");
        return count <= (ulong)(_bytes.Length - Position) ? (int)count : throw Early();
    }

    public void Expect(byte type, byte expected)
    {
        if (type != expected)
            throw Bad($"a field is of kind {type}, not {expected}");
    }

    public void Skip(byte type, bool inList = false)
    {
        switch (type)
        {
            case True or False:
                if (inList)
                    Byte();
                break;
            case I8: Byte(); break;
            case I16 or I32 or I64: Varint(); break;
            case Double: Advance(8); break;
            case Uuid: Advance(16); break;
            case Binary: Bytes(); break;
            case List or Set:
            {
                byte header = Byte();
                ulong count = (ulong)(header >> 4);
                if (count == 15)
                    count = Varint();
                Nest();
                for (ulong i = 0; i < count; i++)
                    Skip((byte)(header & 0x0F), true);
                _depth--;
                break;
            }
            case Map:
            {
                ulong count = Varint();
                if (count == 0)
                    break;
                byte kinds = Byte();
                Nest();
                for (ulong i = 0; i < count; i++)
                {
                    Skip((byte)(kinds >> 4), true);
                    Skip((byte)(kinds & 0x0F), true);
                }
                _depth--;
                break;
            }
            case Struct:
            {
                int id = Begin();
                while (Next(ref id, out byte field))
                    Skip(field);
                break;
            }
            default:
                throw Bad($"there is no kind of value {type}");
        }
    }

    private void Nest()
    {
        if (++_depth > maxDepth)
            throw Bad($"structures nest more than {maxDepth} deep");
    }

    private void Advance(int count)
    {
        if (count > _bytes.Length - Position)
            throw Early();
        Position += count;
    }
}

