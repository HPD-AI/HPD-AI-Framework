using System.Buffers.Binary;
using System.Text;

namespace HPD.Media.LiveKit.Protocol;

/// <summary>
/// Reads the protobuf wire format from a <see cref="ReadOnlySpan{T}"/>. Every read is bounded by the
/// current limit (the end of the enclosing message); malformed input throws
/// <see cref="ProtoFormatException"/> and never reads past the input. Nested messages and groups
/// may be at most <see cref="MaxDepth"/> deep (64 by default). Strings must be valid UTF-8.
/// </summary>
internal ref struct ProtoReader
{
    /// <summary>The default nesting limit for messages and groups.</summary>
    public const int DefaultMaxDepth = 64;

    private const int MaxVarintLength = 10;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ReadOnlySpan<byte> _buffer;
    private readonly int _maxDepth;
    private int _position;
    private int _limit;
    private int _depth;
    private int _skippedFieldCount;

    /// <summary>Creates a reader over a complete message with the default depth limit.</summary>
    public ProtoReader(ReadOnlySpan<byte> data)
        : this(data, DefaultMaxDepth)
    {
    }

    /// <summary>Creates a reader over a complete message.</summary>
    public ProtoReader(ReadOnlySpan<byte> data, int maxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        _buffer = data;
        _maxDepth = maxDepth;
        _position = 0;
        _limit = data.Length;
        _depth = 0;
        _skippedFieldCount = 0;
    }

    /// <summary>The offset of the next byte to read.</summary>
    public readonly int Position => _position;

    /// <summary>The bytes left before the current limit.</summary>
    public readonly int Remaining => _limit - _position;

    /// <summary>True when the current limit (the end of the enclosing message) is reached.</summary>
    public readonly bool IsAtLimit => _position >= _limit;

    /// <summary>The current nesting depth: 0 in the outermost message.</summary>
    public readonly int Depth => _depth;

    /// <summary>The nesting limit.</summary>
    public readonly int MaxDepth => _maxDepth;

    /// <summary>The number of fields skipped by <see cref="SkipField"/> so far, at every depth.</summary>
    public readonly int SkippedFieldCount => _skippedFieldCount;

    /// <summary>Reads the next tag, or returns 0 at the current limit.</summary>
    public uint ReadTag()
    {
        if (_position >= _limit)
        {
            return 0;
        }

        int start = _position;
        ulong raw = ReadVarint64();
        if (raw > uint.MaxValue || (raw >> 3) == 0)
        {
            throw new ProtoFormatException(ProtoFormatError.InvalidTag, start, $"Tag {raw} has field number {raw >> 3}, outside 1 to 2^29 - 1");
        }

        uint tag = (uint)raw;
        if ((tag & 7) > (uint)ProtoWireType.Fixed32)
        {
            throw new ProtoFormatException(ProtoFormatError.InvalidWireType, start, $"Tag {tag} has wire type {tag & 7}");
        }

        return tag;
    }

    /// <summary>Reads a varint of up to 64 bits.</summary>
    public ulong ReadVarint64()
    {
        int start = _position;
        ulong result = 0;
        for (int index = 0; index < MaxVarintLength; index++)
        {
            if (_position >= _limit)
            {
                throw new ProtoFormatException(ProtoFormatError.Truncated, start, "The input ends inside a varint");
            }

            byte b = _buffer[_position++];
            if (index == MaxVarintLength - 1 && b > 1)
            {
                throw new ProtoFormatException(ProtoFormatError.MalformedVarint, start, "The varint overflows 64 bits");
            }

            result |= (ulong)(b & 0x7F) << (7 * index);
            if (b < 0x80)
            {
                return result;
            }
        }

        throw new ProtoFormatException(ProtoFormatError.MalformedVarint, start, "The varint is longer than ten bytes");
    }

    /// <summary>Reads an <c>int32</c> (a varint truncated to 32 bits).</summary>
    public int ReadInt32() => (int)ReadVarint64();

    /// <summary>Reads an <c>int64</c>.</summary>
    public long ReadInt64() => (long)ReadVarint64();

    /// <summary>Reads a <c>uint32</c> (a varint truncated to 32 bits).</summary>
    public uint ReadUInt32() => (uint)ReadVarint64();

    /// <summary>Reads a <c>uint64</c>.</summary>
    public ulong ReadUInt64() => ReadVarint64();

    /// <summary>Reads a <c>sint32</c> (ZigZag).</summary>
    public int ReadSInt32()
    {
        uint value = (uint)ReadVarint64();
        return (int)(value >> 1) ^ -(int)(value & 1);
    }

    /// <summary>Reads a <c>sint64</c> (ZigZag).</summary>
    public long ReadSInt64()
    {
        ulong value = ReadVarint64();
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    /// <summary>Reads a <c>bool</c>: any non-zero varint is true.</summary>
    public bool ReadBool() => ReadVarint64() != 0;

    /// <summary>Reads an enum value. Unknown values are kept as they are (proto3 enums are open).</summary>
    public int ReadEnum() => (int)ReadVarint64();

    /// <summary>Reads a <c>fixed32</c>.</summary>
    public uint ReadFixed32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    /// <summary>Reads a <c>fixed64</c>.</summary>
    public ulong ReadFixed64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    /// <summary>Reads an <c>sfixed32</c>.</summary>
    public int ReadSFixed32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    /// <summary>Reads an <c>sfixed64</c>.</summary>
    public long ReadSFixed64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    /// <summary>Reads a <c>float</c>.</summary>
    public float ReadFloat() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    /// <summary>Reads a <c>double</c>.</summary>
    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    /// <summary>Reads a length prefix and checks it against the rest of the enclosing message.</summary>
    public int ReadLength()
    {
        int start = _position;
        ulong length = ReadVarint64();
        if (length > int.MaxValue)
        {
            throw new ProtoFormatException(ProtoFormatError.LengthOutOfRange, start, $"Length {length} is larger than {int.MaxValue}");
        }

        if ((int)length > _limit - _position)
        {
            throw new ProtoFormatException(ProtoFormatError.LengthOutOfRange, start, $"Length {length} is longer than the {_limit - _position} bytes left in the message");
        }

        return (int)length;
    }

    /// <summary>Reads a length-prefixed UTF-8 string.</summary>
    public string ReadString()
    {
        int length = ReadLength();
        if (length == 0)
        {
            return "";
        }

        int start = _position;
        ReadOnlySpan<byte> bytes = _buffer.Slice(_position, length);
        _position += length;
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ProtoFormatException(ProtoFormatError.InvalidUtf8, start, "A string field is not valid UTF-8");
        }
    }

    /// <summary>Reads length-prefixed bytes into a new array (empty input allocates nothing).</summary>
    public ReadOnlyMemory<byte> ReadBytes()
    {
        int length = ReadLength();
        if (length == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        byte[] bytes = _buffer.Slice(_position, length).ToArray();
        _position += length;
        return bytes;
    }

    /// <summary>Reads a length-prefixed nested message into <paramref name="message"/>, merging.</summary>
    public void ReadMessage(IProtoMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        int saved = BeginNestedMessage();
        message.MergeFrom(ref this);
        EndNestedMessage(saved);
    }

    /// <summary>
    /// Reads a length prefix, enters one nesting level and limits reads to the nested message.
    /// Returns the enclosing limit for <see cref="EndNestedMessage"/>.
    /// </summary>
    public int BeginNestedMessage()
    {
        int start = _position;
        int length = ReadLength();
        if (_depth >= _maxDepth)
        {
            throw new ProtoFormatException(ProtoFormatError.RecursionLimitExceeded, start, $"Messages are nested deeper than {_maxDepth} levels");
        }

        _depth++;
        int saved = _limit;
        _limit = _position + length;
        return saved;
    }

    /// <summary>Leaves a nested message entered with <see cref="BeginNestedMessage"/>.</summary>
    public void EndNestedMessage(int savedLimit)
    {
        EndLengthDelimited(savedLimit);
        _depth--;
    }

    /// <summary>
    /// Reads a length prefix and limits reads to that many bytes (packed repeated fields). Returns the
    /// enclosing limit for <see cref="EndLengthDelimited"/>.
    /// </summary>
    public int BeginLengthDelimited()
    {
        int length = ReadLength();
        int saved = _limit;
        _limit = _position + length;
        return saved;
    }

    /// <summary>Restores the enclosing limit; the length-delimited value must have been read completely.</summary>
    public void EndLengthDelimited(int savedLimit)
    {
        if (_position != _limit)
        {
            throw new ProtoFormatException(ProtoFormatError.Truncated, _position, "A length-delimited value was not read to its end");
        }

        _limit = savedLimit;
    }

    /// <summary>Skips the value of a field whose tag was just read, including whole groups, and counts it.</summary>
    public void SkipField(uint tag)
    {
        SkipValue(tag, _position);
        _skippedFieldCount++;
    }

    private void SkipValue(uint tag, int start)
    {
        switch ((ProtoWireType)(tag & 7))
        {
            case ProtoWireType.Varint:
                ReadVarint64();
                break;
            case ProtoWireType.Fixed64:
                Take(8);
                break;
            case ProtoWireType.Fixed32:
                Take(4);
                break;
            case ProtoWireType.LengthDelimited:
                int length = ReadLength();
                _position += length;
                break;
            case ProtoWireType.StartGroup:
                SkipGroup(tag >> 3, start);
                break;
            case ProtoWireType.EndGroup:
                throw new ProtoFormatException(ProtoFormatError.UnexpectedEndGroup, start, $"End-group tag for field {tag >> 3} without a start-group tag");
            default:
                throw new ProtoFormatException(ProtoFormatError.InvalidWireType, start, $"Tag {tag} has wire type {tag & 7}");
        }
    }

    private void SkipGroup(uint fieldNumber, int start)
    {
        if (_depth >= _maxDepth)
        {
            throw new ProtoFormatException(ProtoFormatError.RecursionLimitExceeded, start, $"Groups are nested deeper than {_maxDepth} levels");
        }

        _depth++;
        while (true)
        {
            if (_position >= _limit)
            {
                throw new ProtoFormatException(ProtoFormatError.Truncated, start, $"The group of field {fieldNumber} is not closed");
            }

            int tagStart = _position;
            uint tag = ReadTag();
            if ((ProtoWireType)(tag & 7) == ProtoWireType.EndGroup)
            {
                if (tag >> 3 != fieldNumber)
                {
                    throw new ProtoFormatException(ProtoFormatError.MismatchedEndGroup, tagStart, $"End-group tag for field {tag >> 3} closes the group of field {fieldNumber}");
                }

                break;
            }

            SkipValue(tag, tagStart);
        }

        _depth--;
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (_limit - _position < count)
        {
            throw new ProtoFormatException(ProtoFormatError.Truncated, _position, $"The input ends inside a {count}-byte value");
        }

        ReadOnlySpan<byte> span = _buffer.Slice(_position, count);
        _position += count;
        return span;
    }
}
