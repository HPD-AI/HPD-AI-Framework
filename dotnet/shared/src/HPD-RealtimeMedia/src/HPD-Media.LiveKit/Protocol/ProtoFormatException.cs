namespace HPD.Media.LiveKit.Protocol;

/// <summary>Why protobuf input was rejected.</summary>
internal enum ProtoFormatError
{
    /// <summary>The input ends inside a value, or a value crosses the end of its enclosing message.</summary>
    Truncated,

    /// <summary>A varint is longer than ten bytes or overflows 64 bits.</summary>
    MalformedVarint,

    /// <summary>A tag has field number zero or one above 2^29 - 1.</summary>
    InvalidTag,

    /// <summary>A tag has wire type 6 or 7.</summary>
    InvalidWireType,

    /// <summary>A length is negative, above <see cref="int.MaxValue"/>, or longer than the rest of the enclosing message.</summary>
    LengthOutOfRange,

    /// <summary>A <c>string</c> field is not valid UTF-8.</summary>
    InvalidUtf8,

    /// <summary>Messages or groups are nested deeper than the reader allows.</summary>
    RecursionLimitExceeded,

    /// <summary>An end-group tag appears without a matching start-group tag.</summary>
    UnexpectedEndGroup,

    /// <summary>An end-group tag closes a group with a different field number.</summary>
    MismatchedEndGroup,
}

/// <summary>Malformed protobuf input. <see cref="Position"/> is the byte offset where reading stopped.</summary>
internal sealed class ProtoFormatException : FormatException
{
    public ProtoFormatException(ProtoFormatError error, int position, string message)
        : base($"{message} (at byte {position}).")
    {
        Error = error;
        Position = position;
    }

    /// <summary>What was wrong with the input.</summary>
    public ProtoFormatError Error { get; }

    /// <summary>The byte offset in the input where the problem was found.</summary>
    public int Position { get; }
}
