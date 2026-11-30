using System.Buffers;

namespace HPD.Media.LiveKit.Protocol;

/// <summary>A generated protobuf message: it writes, sizes and merges itself without reflection.</summary>
internal interface IProtoMessage
{
    /// <summary>Writes the message's fields (without a length prefix) in field-number order.</summary>
    void WriteTo(ref ProtoWriter writer);

    /// <summary>The number of bytes <see cref="WriteTo(ref ProtoWriter)"/> writes.</summary>
    int CalculateSize();

    /// <summary>Reads fields up to the reader's current limit and merges them into this message.</summary>
    void MergeFrom(ref ProtoReader reader);
}

/// <summary>A generated protobuf message with static factory members.</summary>
/// <typeparam name="TSelf">The message type.</typeparam>
internal interface IProtoMessage<TSelf> : IProtoMessage
    where TSelf : IProtoMessage<TSelf>
{
    /// <summary>Reads a new message from the reader's current limit.</summary>
    static abstract TSelf ReadFrom(ref ProtoReader reader);

    /// <summary>Parses a complete encoded message.</summary>
    static abstract TSelf Parse(ReadOnlySpan<byte> data);
}

/// <summary>Encoding helpers for generated messages.</summary>
internal static class ProtoMessageExtensions
{
    /// <summary>Encodes the message into a new array of exactly its size.</summary>
    public static byte[] ToByteArray(this IProtoMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        int size = message.CalculateSize();
        if (size == 0)
        {
            return [];
        }

        var output = new FixedArrayBufferWriter(new byte[size]);
        var writer = new ProtoWriter(output);
        message.WriteTo(ref writer);
        writer.Flush();
        if (output.Written != size)
        {
            throw new InvalidOperationException("The message changed while it was being encoded.");
        }

        return output.Array;
    }

    /// <summary>Encodes the message into <paramref name="output"/>.</summary>
    public static void WriteTo(this IProtoMessage message, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(message);
        var writer = new ProtoWriter(output);
        message.WriteTo(ref writer);
        writer.Flush();
    }

    private sealed class FixedArrayBufferWriter(byte[] array) : IBufferWriter<byte>
    {
        public byte[] Array { get; } = array;

        public int Written { get; private set; }

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > Array.Length - Written)
            {
                throw new InvalidOperationException("The message is larger than its calculated size.");
            }

            Written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Array.AsMemory(Written);

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            if (sizeHint > Array.Length - Written)
            {
                throw new InvalidOperationException("The message is larger than its calculated size.");
            }

            return Array.AsSpan(Written);
        }
    }
}
