using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace HPD.Media.LiveKit.Protocol;

/// <summary>
/// Writes the protobuf wire format into an <see cref="IBufferWriter{T}"/>. Values are buffered in
/// the span the output hands out; <see cref="Flush"/> commits them, so call it when done. Nested
/// messages are length-prefixed with their precomputed size (<see cref="IProtoMessage.CalculateSize"/>).
/// Strings are written as UTF-8 and must be valid UTF-16 (no lone surrogates).
/// </summary>
internal ref struct ProtoWriter
{
    /// <summary>The largest field number protobuf allows (2^29 - 1).</summary>
    public const int MaxFieldNumber = (1 << 29) - 1;

    private const int MaxVarintLength = 10;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IBufferWriter<byte> _output;
    private Span<byte> _span;
    private int _buffered;
    private long _committed;

    /// <summary>Creates a writer over <paramref name="output"/>.</summary>
    public ProtoWriter(IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _span = default;
        _buffered = 0;
        _committed = 0;
    }

    /// <summary>The number of bytes written so far, committed or buffered.</summary>
    public readonly long BytesWritten => _committed + _buffered;

    /// <summary>Commits buffered bytes to the output.</summary>
    public void Flush()
    {
        if (_buffered > 0)
        {
            _output.Advance(_buffered);
            _committed += _buffered;
            _buffered = 0;
        }

        _span = default;
    }

    /// <summary>Writes a field tag.</summary>
    public void WriteTag(int fieldNumber, ProtoWireType wireType)
    {
        if ((uint)(fieldNumber - 1) >= MaxFieldNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(fieldNumber), fieldNumber, "Field numbers are 1 to 2^29 - 1.");
        }

        if ((uint)wireType > (uint)ProtoWireType.Fixed32)
        {
            throw new ArgumentOutOfRangeException(nameof(wireType), wireType, "Unknown wire type.");
        }

        WriteVarint32(((uint)fieldNumber << 3) | (uint)wireType);
    }

    /// <summary>Writes a length prefix.</summary>
    public void WriteLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        WriteVarint32((uint)length);
    }

    /// <summary>Writes an unsigned 32-bit varint.</summary>
    public void WriteVarint32(uint value)
    {
        Span<byte> span = Reserve(ComputeVarint32Size(value));
        int index = 0;
        while (value >= 0x80)
        {
            span[index++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[index++] = (byte)value;
        _buffered += index;
    }

    /// <summary>Writes an unsigned 64-bit varint.</summary>
    public void WriteVarint64(ulong value)
    {
        Span<byte> span = Reserve(ComputeVarint64Size(value));
        int index = 0;
        while (value >= 0x80)
        {
            span[index++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[index++] = (byte)value;
        _buffered += index;
    }

    /// <summary>Writes an <c>int32</c>; negative values are sign-extended to ten bytes, as protobuf requires.</summary>
    public void WriteInt32(int value)
    {
        if (value >= 0)
        {
            WriteVarint32((uint)value);
        }
        else
        {
            WriteVarint64((ulong)(long)value);
        }
    }

    /// <summary>Writes an <c>int64</c>.</summary>
    public void WriteInt64(long value) => WriteVarint64((ulong)value);

    /// <summary>Writes a <c>uint32</c>.</summary>
    public void WriteUInt32(uint value) => WriteVarint32(value);

    /// <summary>Writes a <c>uint64</c>.</summary>
    public void WriteUInt64(ulong value) => WriteVarint64(value);

    /// <summary>Writes a <c>sint32</c> (ZigZag).</summary>
    public void WriteSInt32(int value) => WriteVarint32(EncodeZigZag32(value));

    /// <summary>Writes a <c>sint64</c> (ZigZag).</summary>
    public void WriteSInt64(long value) => WriteVarint64(EncodeZigZag64(value));

    /// <summary>Writes a <c>bool</c>.</summary>
    public void WriteBool(bool value) => WriteVarint32(value ? 1u : 0u);

    /// <summary>Writes an enum value; negative values take ten bytes, like <c>int32</c>.</summary>
    public void WriteEnum(int value) => WriteInt32(value);

    /// <summary>Writes a <c>fixed32</c>.</summary>
    public void WriteFixed32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        _buffered += 4;
    }

    /// <summary>Writes a <c>fixed64</c>.</summary>
    public void WriteFixed64(ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        _buffered += 8;
    }

    /// <summary>Writes an <c>sfixed32</c>.</summary>
    public void WriteSFixed32(int value) => WriteFixed32((uint)value);

    /// <summary>Writes an <c>sfixed64</c>.</summary>
    public void WriteSFixed64(long value) => WriteFixed64((ulong)value);

    /// <summary>Writes a <c>float</c>.</summary>
    public void WriteFloat(float value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(Reserve(4), value);
        _buffered += 4;
    }

    /// <summary>Writes a <c>double</c>.</summary>
    public void WriteDouble(double value)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), value);
        _buffered += 8;
    }

    /// <summary>Writes a length-prefixed UTF-8 string.</summary>
    /// <exception cref="ArgumentException">The string contains a lone surrogate.</exception>
    public void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int length = GetUtf8Length(value);
        WriteVarint32((uint)length);
        if (length == 0)
        {
            return;
        }

        int written = StrictUtf8.GetBytes(value, Reserve(length));
        _buffered += written;
    }

    /// <summary>Writes length-prefixed bytes.</summary>
    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteVarint32((uint)value.Length);
        WriteRaw(value);
    }

    /// <summary>Writes bytes as they are, without a prefix.</summary>
    public void WriteRaw(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return;
        }

        value.CopyTo(Reserve(value.Length));
        _buffered += value.Length;
    }

    /// <summary>Writes a length-prefixed nested message.</summary>
    /// <exception cref="InvalidOperationException">The message wrote a different number of bytes than it calculated (it changed while being written).</exception>
    public void WriteMessage(IProtoMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        int size = message.CalculateSize();
        WriteVarint32((uint)size);
        long start = BytesWritten;
        message.WriteTo(ref this);
        if (BytesWritten - start != size)
        {
            throw new InvalidOperationException($"{message.GetType().Name} wrote {BytesWritten - start} bytes but calculated {size}; it changed while being written.");
        }
    }

    /// <summary>The encoded size of an unsigned 32-bit varint.</summary>
    public static int ComputeVarint32Size(uint value) => (BitOperations.Log2(value | 1) / 7) + 1;

    /// <summary>The encoded size of an unsigned 64-bit varint.</summary>
    public static int ComputeVarint64Size(ulong value) => (BitOperations.Log2(value | 1) / 7) + 1;

    /// <summary>The encoded size of a tag for <paramref name="fieldNumber"/>.</summary>
    public static int ComputeTagSize(int fieldNumber) => ComputeVarint32Size((uint)fieldNumber << 3);

    /// <summary>The encoded size of a length prefix.</summary>
    public static int ComputeLengthSize(int length) => ComputeVarint32Size((uint)length);

    /// <summary>The encoded size of an <c>int32</c> (ten bytes when negative).</summary>
    public static int ComputeInt32Size(int value) => value >= 0 ? ComputeVarint32Size((uint)value) : MaxVarintLength;

    /// <summary>The encoded size of an <c>int64</c>.</summary>
    public static int ComputeInt64Size(long value) => ComputeVarint64Size((ulong)value);

    /// <summary>The encoded size of a <c>uint32</c>.</summary>
    public static int ComputeUInt32Size(uint value) => ComputeVarint32Size(value);

    /// <summary>The encoded size of a <c>uint64</c>.</summary>
    public static int ComputeUInt64Size(ulong value) => ComputeVarint64Size(value);

    /// <summary>The encoded size of a <c>sint32</c>.</summary>
    public static int ComputeSInt32Size(int value) => ComputeVarint32Size(EncodeZigZag32(value));

    /// <summary>The encoded size of a <c>sint64</c>.</summary>
    public static int ComputeSInt64Size(long value) => ComputeVarint64Size(EncodeZigZag64(value));

    /// <summary>The encoded size of an enum value.</summary>
    public static int ComputeEnumSize(int value) => ComputeInt32Size(value);

    /// <summary>The encoded size of a length-prefixed string.</summary>
    /// <exception cref="ArgumentException">The string contains a lone surrogate.</exception>
    public static int ComputeStringSize(string value)
    {
        int length = GetUtf8Length(value);
        return ComputeVarint32Size((uint)length) + length;
    }

    /// <summary>The encoded size of length-prefixed bytes.</summary>
    public static int ComputeBytesSize(ReadOnlySpan<byte> value) => ComputeVarint32Size((uint)value.Length) + value.Length;

    /// <summary>The encoded size of a length-prefixed nested message.</summary>
    public static int ComputeMessageSize(IProtoMessage message)
    {
        int size = message.CalculateSize();
        return ComputeVarint32Size((uint)size) + size;
    }

    /// <summary>ZigZag-encodes a signed 32-bit value: 0, -1, 1, -2 become 0, 1, 2, 3.</summary>
    public static uint EncodeZigZag32(int value) => (uint)((value << 1) ^ (value >> 31));

    /// <summary>ZigZag-encodes a signed 64-bit value.</summary>
    public static ulong EncodeZigZag64(long value) => (ulong)((value << 1) ^ (value >> 63));

    private static int GetUtf8Length(string value)
    {
        try
        {
            return StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The string is not valid UTF-16 (it contains a lone surrogate) and cannot be encoded as UTF-8.", nameof(value), exception);
        }
    }

    private Span<byte> Reserve(int count)
    {
        if (_span.Length - _buffered < count)
        {
            Flush();
            _span = _output.GetSpan(count);
            if (_span.Length < count)
            {
                throw new InvalidOperationException($"The buffer writer returned {_span.Length} bytes; {count} were requested.");
            }
        }

        return _span[_buffered..];
    }
}
