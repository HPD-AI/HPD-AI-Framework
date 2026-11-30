#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Sctp;

/// <summary>SCTP chunk types this stack reads or writes (RFC 9260 section 3.2, RFC 3758, RFC 6525).</summary>
internal enum SctpChunkType : byte
{
    Data = 0,
    Init = 1,
    InitAck = 2,
    Sack = 3,
    Heartbeat = 4,
    HeartbeatAck = 5,
    Abort = 6,
    Shutdown = 7,
    ShutdownAck = 8,
    Error = 9,
    CookieEcho = 10,
    CookieAck = 11,
    ShutdownComplete = 14,
    ReConfig = 130,
    ForwardTsn = 192
}

/// <summary>Parameter types of INIT, INIT ACK and RE-CONFIG chunks.</summary>
internal static class SctpParameterType
{
    public const ushort HeartbeatInfo = 1;
    public const ushort Ipv4Address = 5;
    public const ushort Ipv6Address = 6;
    public const ushort StateCookie = 7;
    public const ushort UnrecognizedParameter = 8;
    public const ushort CookiePreservative = 9;
    public const ushort SupportedAddressTypes = 12;
    public const ushort OutgoingSsnResetRequest = 13;
    public const ushort IncomingSsnResetRequest = 14;
    public const ushort SsnTsnResetRequest = 15;
    public const ushort ReconfigurationResponse = 16;
    public const ushort AddOutgoingStreamsRequest = 17;
    public const ushort AddIncomingStreamsRequest = 18;
    public const ushort SupportedExtensions = 0x8008;
    public const ushort ForwardTsnSupported = 0xC000;
}

/// <summary>Error cause codes (RFC 9260 section 3.3.10).</summary>
internal static class SctpErrorCause
{
    public const ushort InvalidStreamIdentifier = 1;
    public const ushort MissingMandatoryParameter = 2;
    public const ushort StaleCookie = 3;
    public const ushort OutOfResource = 4;
    public const ushort UnrecognizedChunkType = 6;
    public const ushort InvalidMandatoryParameter = 7;
    public const ushort UnrecognizedParameters = 8;
    public const ushort NoUserData = 9;
    public const ushort CookieWhileShuttingDown = 10;
    public const ushort UserInitiatedAbort = 12;
    public const ushort ProtocolViolation = 13;

    public static string Name(ushort code) => code switch
    {
        InvalidStreamIdentifier => "invalid stream identifier",
        MissingMandatoryParameter => "missing mandatory parameter",
        StaleCookie => "stale cookie",
        OutOfResource => "out of resource",
        5 => "unresolvable address",
        UnrecognizedChunkType => "unrecognized chunk type",
        InvalidMandatoryParameter => "invalid mandatory parameter",
        UnrecognizedParameters => "unrecognized parameters",
        NoUserData => "no user data",
        CookieWhileShuttingDown => "cookie received while shutting down",
        11 => "restart with new addresses",
        UserInitiatedAbort => "user-initiated abort",
        ProtocolViolation => "protocol violation",
        _ => "cause " + code.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}

/// <summary>Re-configuration response results (RFC 6525 section 4.4).</summary>
internal enum ReconfigResult : uint
{
    SuccessNothingToDo = 0,
    SuccessPerformed = 1,
    Denied = 2,
    ErrorWrongSsn = 3,
    ErrorRequestInProgress = 4,
    ErrorBadSequenceNumber = 5,
    InProgress = 6
}

/// <summary>The SCTP common header (RFC 9260 section 3.1).</summary>
internal readonly struct SctpCommonHeader
{
    public const int Length = 12;

    public ushort SourcePort { get; init; }

    public ushort DestinationPort { get; init; }

    public uint VerificationTag { get; init; }

    public static bool TryRead(ReadOnlySpan<byte> packet, out SctpCommonHeader header)
    {
        if (packet.Length < Length)
        {
            header = default;
            return false;
        }

        header = new SctpCommonHeader
        {
            SourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet),
            DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]),
            VerificationTag = BinaryPrimitives.ReadUInt32BigEndian(packet[4..])
        };
        return true;
    }
}

/// <summary>One chunk of a packet: type, flags and value (the bytes after the 4-byte chunk header, padding excluded).</summary>
internal readonly ref struct SctpChunk
{
    public SctpChunk(byte type, byte flags, ReadOnlySpan<byte> value, ReadOnlySpan<byte> whole)
    {
        Type = type;
        Flags = flags;
        Value = value;
        Whole = whole;
    }

    public byte Type { get; }

    public byte Flags { get; }

    public ReadOnlySpan<byte> Value { get; }

    /// <summary>Gets the whole chunk, header included, without padding.</summary>
    public ReadOnlySpan<byte> Whole { get; }
}

/// <summary>Walks the chunks of a packet after the common header. Stops at the first malformed chunk.</summary>
internal ref struct SctpChunkReader
{
    private ReadOnlySpan<byte> remaining;

    public SctpChunkReader(ReadOnlySpan<byte> packet)
    {
        remaining = packet.Length >= SctpCommonHeader.Length ? packet[SctpCommonHeader.Length..] : [];
        IsMalformed = packet.Length < SctpCommonHeader.Length;
    }

    /// <summary>Gets a value indicating whether a chunk header or length was invalid.</summary>
    public bool IsMalformed { get; private set; }

    public bool TryRead(out SctpChunk chunk)
    {
        chunk = default;
        if (IsMalformed || remaining.IsEmpty)
        {
            return false;
        }

        if (remaining.Length < 4)
        {
            IsMalformed = true;
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(remaining[2..]);
        if (length < 4 || length > remaining.Length)
        {
            IsMalformed = true;
            return false;
        }

        chunk = new SctpChunk(remaining[0], remaining[1], remaining[4..length], remaining[..length]);
        int padded = (length + 3) & ~3;
        remaining = padded >= remaining.Length ? [] : remaining[padded..];
        return true;
    }
}

/// <summary>Walks type-length-value parameters or error causes (same layout). Stops at the first malformed one.</summary>
internal ref struct SctpTlvReader
{
    private ReadOnlySpan<byte> remaining;

    public SctpTlvReader(ReadOnlySpan<byte> data) => remaining = data;

    public bool IsMalformed { get; private set; }

    public bool TryRead(out ushort type, out ReadOnlySpan<byte> value, out ReadOnlySpan<byte> whole)
    {
        type = 0;
        value = default;
        whole = default;
        if (IsMalformed || remaining.IsEmpty)
        {
            return false;
        }

        if (remaining.Length < 4)
        {
            IsMalformed = true;
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(remaining[2..]);
        if (length < 4 || length > remaining.Length)
        {
            IsMalformed = true;
            return false;
        }

        type = BinaryPrimitives.ReadUInt16BigEndian(remaining);
        value = remaining[4..length];
        whole = remaining[..length];
        int padded = (length + 3) & ~3;
        remaining = padded >= remaining.Length ? [] : remaining[padded..];
        return true;
    }
}

/// <summary>A DATA chunk (RFC 9260 section 3.3.1).</summary>
internal readonly ref struct DataChunkView
{
    public const int HeaderLength = 16;
    public const byte FlagEnd = 0x01;
    public const byte FlagBeginning = 0x02;
    public const byte FlagUnordered = 0x04;
    public const byte FlagImmediate = 0x08;

    public uint Tsn { get; init; }

    public ushort StreamId { get; init; }

    public ushort Ssn { get; init; }

    public uint Ppid { get; init; }

    public byte Flags { get; init; }

    public ReadOnlySpan<byte> Payload { get; init; }

    public bool Beginning => (Flags & FlagBeginning) != 0;

    public bool End => (Flags & FlagEnd) != 0;

    public bool Unordered => (Flags & FlagUnordered) != 0;

    /// <summary>Reads a DATA chunk; one without user data is invalid (RFC 9260 section 6.2, "No User Data").</summary>
    public static bool TryParse(byte flags, ReadOnlySpan<byte> value, out DataChunkView chunk)
    {
        chunk = default;
        if (value.Length < HeaderLength - 4)
        {
            return false;
        }

        chunk = new DataChunkView
        {
            Flags = flags,
            Tsn = BinaryPrimitives.ReadUInt32BigEndian(value),
            StreamId = BinaryPrimitives.ReadUInt16BigEndian(value[4..]),
            Ssn = BinaryPrimitives.ReadUInt16BigEndian(value[6..]),
            Ppid = BinaryPrimitives.ReadUInt32BigEndian(value[8..]),
            Payload = value[12..]
        };
        return true;
    }
}

/// <summary>INIT and INIT ACK (RFC 9260 sections 3.3.2 and 3.3.3) with the parameters this stack understands.</summary>
internal readonly ref struct InitChunkView
{
    public const int FixedLength = 16;

    public uint InitiateTag { get; init; }

    public uint AdvertisedReceiverWindow { get; init; }

    public ushort OutboundStreams { get; init; }

    public ushort InboundStreams { get; init; }

    public uint InitialTsn { get; init; }

    public ReadOnlySpan<byte> StateCookie { get; init; }

    public bool SupportsForwardTsn { get; init; }

    public bool SupportsReconfig { get; init; }

    public uint CookiePreservativeMs { get; init; }

    /// <summary>Gets the variable parameters, for reporting unrecognized ones.</summary>
    public ReadOnlySpan<byte> Parameters { get; init; }

    public static bool TryParse(ReadOnlySpan<byte> value, out InitChunkView chunk)
    {
        chunk = default;
        if (value.Length < FixedLength)
        {
            return false;
        }

        ReadOnlySpan<byte> parameters = value[FixedLength..];
        ReadOnlySpan<byte> cookie = default;
        bool forwardTsn = false;
        bool reconfig = false;
        uint preservative = 0;
        var reader = new SctpTlvReader(parameters);
        while (reader.TryRead(out ushort type, out ReadOnlySpan<byte> parameter, out _))
        {
            switch (type)
            {
                case SctpParameterType.StateCookie:
                    cookie = parameter;
                    break;
                case SctpParameterType.ForwardTsnSupported:
                    forwardTsn = true;
                    break;
                case SctpParameterType.CookiePreservative when parameter.Length >= 4:
                    preservative = BinaryPrimitives.ReadUInt32BigEndian(parameter);
                    break;
                case SctpParameterType.SupportedExtensions:
                    foreach (byte supported in parameter)
                    {
                        forwardTsn |= supported == (byte)SctpChunkType.ForwardTsn;
                        reconfig |= supported == (byte)SctpChunkType.ReConfig;
                    }

                    break;
            }
        }

        if (reader.IsMalformed)
        {
            return false;
        }

        chunk = new InitChunkView
        {
            InitiateTag = BinaryPrimitives.ReadUInt32BigEndian(value),
            AdvertisedReceiverWindow = BinaryPrimitives.ReadUInt32BigEndian(value[4..]),
            OutboundStreams = BinaryPrimitives.ReadUInt16BigEndian(value[8..]),
            InboundStreams = BinaryPrimitives.ReadUInt16BigEndian(value[10..]),
            InitialTsn = BinaryPrimitives.ReadUInt32BigEndian(value[12..]),
            StateCookie = cookie,
            SupportsForwardTsn = forwardTsn,
            SupportsReconfig = reconfig,
            CookiePreservativeMs = preservative,
            Parameters = parameters
        };
        return true;
    }

    /// <summary>Whether a parameter type is one this stack recognizes in INIT or INIT ACK.</summary>
    public static bool IsRecognized(ushort type) => type is SctpParameterType.StateCookie or SctpParameterType.ForwardTsnSupported
        or SctpParameterType.SupportedExtensions or SctpParameterType.CookiePreservative or SctpParameterType.Ipv4Address
        or SctpParameterType.Ipv6Address or SctpParameterType.SupportedAddressTypes;
}

/// <summary>A SACK chunk (RFC 9260 section 3.3.4).</summary>
internal readonly ref struct SackChunkView
{
    private readonly ReadOnlySpan<byte> value;

    private SackChunkView(ReadOnlySpan<byte> value, ushort gaps, ushort duplicates)
    {
        this.value = value;
        GapBlockCount = gaps;
        DuplicateCount = duplicates;
    }

    public uint CumulativeTsnAck => BinaryPrimitives.ReadUInt32BigEndian(value);

    public uint AdvertisedReceiverWindow => BinaryPrimitives.ReadUInt32BigEndian(value[4..]);

    public int GapBlockCount { get; }

    public int DuplicateCount { get; }

    public (ushort Start, ushort End) GapBlock(int index) =>
        (BinaryPrimitives.ReadUInt16BigEndian(value[(12 + (index * 4))..]), BinaryPrimitives.ReadUInt16BigEndian(value[(14 + (index * 4))..]));

    public uint Duplicate(int index) => BinaryPrimitives.ReadUInt32BigEndian(value[(12 + (GapBlockCount * 4) + (index * 4))..]);

    public static bool TryParse(ReadOnlySpan<byte> value, out SackChunkView chunk)
    {
        chunk = default;
        if (value.Length < 12)
        {
            return false;
        }

        ushort gaps = BinaryPrimitives.ReadUInt16BigEndian(value[8..]);
        ushort duplicates = BinaryPrimitives.ReadUInt16BigEndian(value[10..]);
        if (value.Length < 12 + (gaps * 4) + (duplicates * 4))
        {
            return false;
        }

        // Gap blocks are relative to the cumulative ack, ascending, start <= end, and never start at 0.
        ushort previousEnd = 0;
        for (int i = 0; i < gaps; i++)
        {
            ushort start = BinaryPrimitives.ReadUInt16BigEndian(value[(12 + (i * 4))..]);
            ushort end = BinaryPrimitives.ReadUInt16BigEndian(value[(14 + (i * 4))..]);
            if (start == 0 || end < start || (i > 0 && start <= previousEnd))
            {
                return false;
            }

            previousEnd = end;
        }

        chunk = new SackChunkView(value, gaps, duplicates);
        return true;
    }
}

/// <summary>A FORWARD TSN chunk (RFC 3758 section 3.2).</summary>
internal readonly ref struct ForwardTsnChunkView
{
    private readonly ReadOnlySpan<byte> value;

    private ForwardTsnChunkView(ReadOnlySpan<byte> value) => this.value = value;

    public uint NewCumulativeTsn => BinaryPrimitives.ReadUInt32BigEndian(value);

    public int StreamCount => (value.Length - 4) / 4;

    public (ushort StreamId, ushort Ssn) Stream(int index) =>
        (BinaryPrimitives.ReadUInt16BigEndian(value[(4 + (index * 4))..]), BinaryPrimitives.ReadUInt16BigEndian(value[(6 + (index * 4))..]));

    public static bool TryParse(ReadOnlySpan<byte> value, out ForwardTsnChunkView chunk)
    {
        chunk = default;
        if (value.Length < 4 || (value.Length - 4) % 4 != 0)
        {
            return false;
        }

        chunk = new ForwardTsnChunkView(value);
        return true;
    }
}

/// <summary>Writes one SCTP packet into a caller-provided buffer: common header, chunks with padding, then the checksum.</summary>
internal ref struct SctpPacketWriter
{
    private readonly Span<byte> buffer;
    private int position;

    public SctpPacketWriter(Span<byte> buffer, ushort sourcePort, ushort destinationPort, uint verificationTag)
    {
        this.buffer = buffer;
        BinaryPrimitives.WriteUInt16BigEndian(buffer, sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[2..], destinationPort);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[4..], verificationTag);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[8..], 0);
        position = SctpCommonHeader.Length;
    }

    /// <summary>Gets the bytes written so far.</summary>
    public readonly int Length => position;

    /// <summary>Gets the room left for chunks, padding included.</summary>
    public readonly int Remaining => buffer.Length - position;

    /// <summary>Gets a value indicating whether any chunk was written.</summary>
    public readonly bool HasChunks => position > SctpCommonHeader.Length;

    public static int Padded(int length) => (length + 3) & ~3;

    /// <summary>Starts a chunk whose value is <paramref name="valueLength"/> bytes; returns the value to fill, or false when it does not fit.</summary>
    public bool TryBeginChunk(SctpChunkType type, byte flags, int valueLength, out Span<byte> value) =>
        TryBeginChunk((byte)type, flags, valueLength, out value);

    public bool TryBeginChunk(byte type, byte flags, int valueLength, out Span<byte> value)
    {
        int length = 4 + valueLength;
        if (length > ushort.MaxValue || Padded(length) > Remaining)
        {
            value = default;
            return false;
        }

        Span<byte> chunk = buffer.Slice(position, Padded(length));
        chunk[0] = type;
        chunk[1] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(chunk[2..], (ushort)length);
        chunk[length..].Clear();
        value = chunk.Slice(4, valueLength);
        position += Padded(length);
        return true;
    }

    /// <summary>Copies an already encoded chunk (header included, unpadded).</summary>
    public bool TryWriteRaw(scoped ReadOnlySpan<byte> chunk)
    {
        if (Padded(chunk.Length) > Remaining)
        {
            return false;
        }

        chunk.CopyTo(buffer[position..]);
        buffer.Slice(position + chunk.Length, Padded(chunk.Length) - chunk.Length).Clear();
        position += Padded(chunk.Length);
        return true;
    }

    public bool TryWriteData(uint tsn, ushort streamId, ushort ssn, uint ppid, byte flags, scoped ReadOnlySpan<byte> payload)
    {
        if (!TryBeginChunk(SctpChunkType.Data, flags, 12 + payload.Length, out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(value, tsn);
        BinaryPrimitives.WriteUInt16BigEndian(value[4..], streamId);
        BinaryPrimitives.WriteUInt16BigEndian(value[6..], ssn);
        BinaryPrimitives.WriteUInt32BigEndian(value[8..], ppid);
        payload.CopyTo(value[12..]);
        return true;
    }

    public bool TryWriteEmpty(SctpChunkType type, byte flags = 0) => TryBeginChunk(type, flags, 0, out _);

    /// <summary>Writes SHUTDOWN with the cumulative TSN ack.</summary>
    public bool TryWriteShutdown(uint cumulativeTsnAck)
    {
        if (!TryBeginChunk(SctpChunkType.Shutdown, 0, 4, out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(value, cumulativeTsnAck);
        return true;
    }

    /// <summary>Writes an ABORT or ERROR chunk with one cause.</summary>
    public bool TryWriteCause(SctpChunkType type, byte flags, ushort cause, scoped ReadOnlySpan<byte> causeInfo)
    {
        int causeLength = 4 + causeInfo.Length;
        if (!TryBeginChunk(type, flags, Padded(causeLength), out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(value, cause);
        BinaryPrimitives.WriteUInt16BigEndian(value[2..], (ushort)causeLength);
        causeInfo.CopyTo(value[4..]);
        value[causeLength..].Clear();
        return true;
    }

    /// <summary>Finishes the packet: writes the checksum and returns its length.</summary>
    public readonly int Finish()
    {
        Span<byte> packet = buffer[..position];
        SctpCrc32c.Write(packet);
        return position;
    }
}

/// <summary>Encodes INIT and INIT ACK chunks with this stack's parameters.</summary>
internal static class InitChunkWriter
{
    // Supported Extensions (RFC 5061): RE-CONFIG and FORWARD TSN; Forward-TSN-Supported (RFC 3758).
    private const int ExtensionsLength = 4 + 2;
    private const int ExtensionParametersLength = 4 + 8;

    public static int ValueLength(int cookieLength, int unrecognizedLength, bool preservative) =>
        InitChunkView.FixedLength + ExtensionParametersLength +
        (cookieLength > 0 ? SctpPacketWriter.Padded(4 + cookieLength) : 0) +
        unrecognizedLength +
        (preservative ? 8 : 0);

    /// <summary>Writes the value of an INIT or INIT ACK chunk.</summary>
    /// <param name="value">The chunk value, <see cref="ValueLength"/> bytes.</param>
    /// <param name="unrecognized">Unrecognized Parameter (type 8) parameters, already encoded and padded (INIT ACK only).</param>
    public static void Write(
        Span<byte> value,
        uint initiateTag,
        uint receiverWindow,
        ushort outboundStreams,
        ushort inboundStreams,
        uint initialTsn,
        ReadOnlySpan<byte> cookie,
        ReadOnlySpan<byte> unrecognized,
        uint cookiePreservativeMs)
    {
        BinaryPrimitives.WriteUInt32BigEndian(value, initiateTag);
        BinaryPrimitives.WriteUInt32BigEndian(value[4..], receiverWindow);
        BinaryPrimitives.WriteUInt16BigEndian(value[8..], outboundStreams);
        BinaryPrimitives.WriteUInt16BigEndian(value[10..], inboundStreams);
        BinaryPrimitives.WriteUInt32BigEndian(value[12..], initialTsn);
        int position = InitChunkView.FixedLength;
        if (!cookie.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16BigEndian(value[position..], SctpParameterType.StateCookie);
            BinaryPrimitives.WriteUInt16BigEndian(value[(position + 2)..], (ushort)(4 + cookie.Length));
            cookie.CopyTo(value[(position + 4)..]);
            int padded = SctpPacketWriter.Padded(4 + cookie.Length);
            value.Slice(position + 4 + cookie.Length, padded - 4 - cookie.Length).Clear();
            position += padded;
        }

        BinaryPrimitives.WriteUInt16BigEndian(value[position..], SctpParameterType.ForwardTsnSupported);
        BinaryPrimitives.WriteUInt16BigEndian(value[(position + 2)..], 4);
        position += 4;
        BinaryPrimitives.WriteUInt16BigEndian(value[position..], SctpParameterType.SupportedExtensions);
        BinaryPrimitives.WriteUInt16BigEndian(value[(position + 2)..], ExtensionsLength);
        value[position + 4] = (byte)SctpChunkType.ReConfig;
        value[position + 5] = (byte)SctpChunkType.ForwardTsn;
        value[position + 6] = 0;
        value[position + 7] = 0;
        position += 8;
        if (cookiePreservativeMs > 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(value[position..], SctpParameterType.CookiePreservative);
            BinaryPrimitives.WriteUInt16BigEndian(value[(position + 2)..], 8);
            BinaryPrimitives.WriteUInt32BigEndian(value[(position + 4)..], cookiePreservativeMs);
            position += 8;
        }

        unrecognized.CopyTo(value[position..]);
    }
}
