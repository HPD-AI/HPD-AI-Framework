#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// DNS resource record types the SIP resolver reads and writes (RFC 1035 section 3.2.2 and the RFCs named per member).
/// </summary>
internal enum SipDnsRecordType : ushort
{
    /// <summary>IPv4 host address (RFC 1035 section 3.4.1).</summary>
    A = 1,

    /// <summary>Authoritative name server (RFC 1035 section 3.3.11); skipped when decoding.</summary>
    NS = 2,

    /// <summary>Canonical name alias (RFC 1035 section 3.3.1).</summary>
    Cname = 5,

    /// <summary>Start of a zone of authority (RFC 1035 section 3.3.13); carries the negative-caching TTL (RFC 2308).</summary>
    Soa = 6,

    /// <summary>IPv6 host address (RFC 3596 section 2.1).</summary>
    Aaaa = 28,

    /// <summary>Service location (RFC 2782).</summary>
    Srv = 33,

    /// <summary>Naming authority pointer (RFC 3403 section 4).</summary>
    Naptr = 35,

    /// <summary>EDNS(0) pseudo-record (RFC 6891 section 6.1).</summary>
    Opt = 41
}

/// <summary>
/// DNS response codes (RFC 1035 section 4.1.1; extended codes RFC 6891 section 6.1.3).
/// </summary>
internal enum SipDnsResponseCode : ushort
{
    /// <summary>No error.</summary>
    NoError = 0,

    /// <summary>The server could not interpret the query.</summary>
    FormatError = 1,

    /// <summary>The server failed to process the query.</summary>
    ServerFailure = 2,

    /// <summary>The name does not exist (NXDOMAIN).</summary>
    NameError = 3,

    /// <summary>The server does not support the query kind.</summary>
    NotImplemented = 4,

    /// <summary>The server refuses to answer.</summary>
    Refused = 5,

    /// <summary>The server does not implement the EDNS version (RFC 6891 section 6.1.3).</summary>
    BadVersion = 16
}

/// <summary>
/// A DNS question (RFC 1035 section 4.1.2).
/// </summary>
/// <param name="Name">The name in presentation form, without the trailing dot.</param>
/// <param name="Type">The record type asked for.</param>
/// <param name="Class">The class, <see cref="SipDnsMessage.InternetClass"/> for every query the resolver sends.</param>
internal readonly record struct SipDnsQuestion(string Name, SipDnsRecordType Type, ushort Class);

/// <summary>
/// A decoded resource record (RFC 1035 section 4.1.3). Subclasses carry the type-specific data.
/// </summary>
internal abstract class SipDnsRecord
{
    private protected SipDnsRecord(string name, SipDnsRecordType type, ushort recordClass, uint timeToLive)
    {
        Name = name;
        Type = type;
        Class = recordClass;
        TimeToLive = timeToLive;
    }

    /// <summary>Gets the owner name in presentation form, without the trailing dot (the root is ".").</summary>
    public string Name { get; }

    /// <summary>Gets the record type.</summary>
    public SipDnsRecordType Type { get; }

    /// <summary>Gets the record class.</summary>
    public ushort Class { get; }

    /// <summary>
    /// Gets the time to live in seconds. RFC 2181 section 8: values with the top bit set are treated as zero.
    /// </summary>
    public uint TimeToLive { get; }
}

/// <summary>An A or AAAA record.</summary>
internal sealed class SipDnsAddressRecord : SipDnsRecord
{
    /// <summary>Creates the record; the type follows the address family.</summary>
    public SipDnsAddressRecord(string name, uint timeToLive, IPAddress address)
        : base(name, address.AddressFamily == AddressFamily.InterNetworkV6 ? SipDnsRecordType.Aaaa : SipDnsRecordType.A, SipDnsMessage.InternetClass, timeToLive)
    {
        Address = address;
    }

    /// <summary>Gets the address.</summary>
    public IPAddress Address { get; }
}

/// <summary>A CNAME record.</summary>
internal sealed class SipDnsCnameRecord : SipDnsRecord
{
    /// <summary>Creates the record.</summary>
    public SipDnsCnameRecord(string name, uint timeToLive, string canonicalName)
        : base(name, SipDnsRecordType.Cname, SipDnsMessage.InternetClass, timeToLive)
    {
        CanonicalName = canonicalName;
    }

    /// <summary>Gets the canonical name the owner is an alias for.</summary>
    public string CanonicalName { get; }
}

/// <summary>An SRV record (RFC 2782).</summary>
internal sealed class SipDnsSrvRecord : SipDnsRecord
{
    /// <summary>Creates the record.</summary>
    public SipDnsSrvRecord(string name, uint timeToLive, ushort priority, ushort weight, ushort port, string target)
        : base(name, SipDnsRecordType.Srv, SipDnsMessage.InternetClass, timeToLive)
    {
        Priority = priority;
        Weight = weight;
        Port = port;
        Target = target;
    }

    /// <summary>Gets the priority; lower values are tried first.</summary>
    public ushort Priority { get; }

    /// <summary>Gets the relative weight among records of the same priority.</summary>
    public ushort Weight { get; }

    /// <summary>Gets the port.</summary>
    public ushort Port { get; }

    /// <summary>Gets the target host; "." means the service is not available at the domain (RFC 2782).</summary>
    public string Target { get; }
}

/// <summary>A NAPTR record (RFC 3403 section 4.1).</summary>
internal sealed class SipDnsNaptrRecord : SipDnsRecord
{
    /// <summary>Creates the record.</summary>
    public SipDnsNaptrRecord(string name, uint timeToLive, ushort order, ushort preference, string flags, string services, string regexp, string replacement)
        : base(name, SipDnsRecordType.Naptr, SipDnsMessage.InternetClass, timeToLive)
    {
        Order = order;
        Preference = preference;
        Flags = flags;
        Services = services;
        Regexp = regexp;
        Replacement = replacement;
    }

    /// <summary>Gets the order; lower values are processed first.</summary>
    public ushort Order { get; }

    /// <summary>Gets the preference among records of the same order.</summary>
    public ushort Preference { get; }

    /// <summary>Gets the flags, for example "s" (the next lookup is SRV).</summary>
    public string Flags { get; }

    /// <summary>Gets the service field, for example "SIP+D2U".</summary>
    public string Services { get; }

    /// <summary>Gets the substitution expression; empty for SIP (RFC 3263 section 4.1).</summary>
    public string Regexp { get; }

    /// <summary>Gets the replacement domain name.</summary>
    public string Replacement { get; }
}

/// <summary>An SOA record (RFC 1035 section 3.3.13).</summary>
internal sealed class SipDnsSoaRecord : SipDnsRecord
{
    /// <summary>Creates the record.</summary>
    public SipDnsSoaRecord(string name, uint timeToLive, string primaryServer, string mailbox, uint serial, uint refresh, uint retry, uint expire, uint minimum)
        : base(name, SipDnsRecordType.Soa, SipDnsMessage.InternetClass, timeToLive)
    {
        PrimaryServer = primaryServer;
        Mailbox = mailbox;
        Serial = serial;
        Refresh = refresh;
        Retry = retry;
        Expire = expire;
        Minimum = minimum;
    }

    /// <summary>Gets the MNAME field.</summary>
    public string PrimaryServer { get; }

    /// <summary>Gets the RNAME field.</summary>
    public string Mailbox { get; }

    /// <summary>Gets the zone serial.</summary>
    public uint Serial { get; }

    /// <summary>Gets the refresh interval.</summary>
    public uint Refresh { get; }

    /// <summary>Gets the retry interval.</summary>
    public uint Retry { get; }

    /// <summary>Gets the expiry.</summary>
    public uint Expire { get; }

    /// <summary>Gets the MINIMUM field, the negative-caching TTL (RFC 2308 section 4).</summary>
    public uint Minimum { get; }
}

/// <summary>The EDNS(0) OPT pseudo-record (RFC 6891 section 6.1.2).</summary>
internal sealed class SipDnsOptRecord : SipDnsRecord
{
    /// <summary>Creates the record.</summary>
    public SipDnsOptRecord(ushort udpPayloadSize, byte extendedResponseCode, byte version, bool dnssecOk)
        : base(".", SipDnsRecordType.Opt, udpPayloadSize, ((uint)extendedResponseCode << 24) | ((uint)version << 16) | (dnssecOk ? 0x8000u : 0u))
    {
        UdpPayloadSize = udpPayloadSize;
        ExtendedResponseCode = extendedResponseCode;
        Version = version;
        DnssecOk = dnssecOk;
    }

    /// <summary>Gets the largest UDP payload the sender can reassemble (carried in the CLASS field).</summary>
    public ushort UdpPayloadSize { get; }

    /// <summary>Gets the upper eight bits of the twelve-bit response code.</summary>
    public byte ExtendedResponseCode { get; }

    /// <summary>Gets the EDNS version.</summary>
    public byte Version { get; }

    /// <summary>Gets the DO bit.</summary>
    public bool DnssecOk { get; }
}

/// <summary>
/// A DNS message (RFC 1035 section 4): encoding with name compression, and a decoder that rejects every malformed
/// input with <see langword="false"/> rather than throwing.
/// </summary>
/// <remarks>
/// Decoding is bounded: each label is at most 63 octets, each name at most 255 (RFC 1035 section 2.3.4), and every
/// compression pointer must point strictly before the name segment it continues (RFC 1035 section 4.1.4 allows only
/// prior occurrences), which rules out pointer loops. Record types other than A, AAAA, CNAME, SOA, SRV, NAPTR, and OPT
/// are skipped. Label octets outside printable ASCII, and "." or "\" inside a label, are escaped as <c>\DDD</c>
/// (RFC 1035 section 5.1), so a decoded name always round-trips.
/// </remarks>
internal sealed class SipDnsMessage
{
    /// <summary>The IN class (RFC 1035 section 3.2.4).</summary>
    public const ushort InternetClass = 1;

    /// <summary>The fixed header length (RFC 1035 section 4.1.1).</summary>
    public const int HeaderLength = 12;

    /// <summary>The largest name in wire form (RFC 1035 section 2.3.4).</summary>
    public const int MaxNameLength = 255;

    /// <summary>The largest label (RFC 1035 section 2.3.4).</summary>
    public const int MaxLabelLength = 63;

    /// <summary>The EDNS payload size the client advertises (DNS flag day 2020 recommendation).</summary>
    public const ushort DefaultEdnsPayloadSize = 1232;

    private const int MaxCompressionJumps = 128;

    /// <summary>Gets the message identifier.</summary>
    public ushort Id { get; init; }

    /// <summary>Gets a value indicating whether the message is a response (QR).</summary>
    public bool IsResponse { get; init; }

    /// <summary>Gets the opcode; 0 is a standard query.</summary>
    public byte Opcode { get; init; }

    /// <summary>Gets the AA bit.</summary>
    public bool Authoritative { get; init; }

    /// <summary>Gets the TC bit: the response did not fit and should be retried over TCP (RFC 1035 section 4.2.1).</summary>
    public bool Truncated { get; init; }

    /// <summary>Gets the RD bit.</summary>
    public bool RecursionDesired { get; init; }

    /// <summary>Gets the RA bit.</summary>
    public bool RecursionAvailable { get; init; }

    /// <summary>Gets the AD bit.</summary>
    public bool AuthenticData { get; init; }

    /// <summary>Gets the CD bit.</summary>
    public bool CheckingDisabled { get; init; }

    /// <summary>Gets the response code, including the upper eight bits from the OPT record when present.</summary>
    public SipDnsResponseCode ResponseCode { get; init; }

    /// <summary>Gets the questions.</summary>
    public IReadOnlyList<SipDnsQuestion> Questions { get; init; } = [];

    /// <summary>Gets the answer records.</summary>
    public IReadOnlyList<SipDnsRecord> Answers { get; init; } = [];

    /// <summary>Gets the authority records.</summary>
    public IReadOnlyList<SipDnsRecord> Authorities { get; init; } = [];

    /// <summary>Gets the additional records, without the OPT record.</summary>
    public IReadOnlyList<SipDnsRecord> Additionals { get; init; } = [];

    /// <summary>Gets the OPT record, or null when the message carries none.</summary>
    public SipDnsOptRecord? Opt { get; init; }

    /// <summary>
    /// Creates a recursive standard query for one name and type, with an OPT record advertising
    /// <paramref name="ednsPayloadSize"/> when it is not null.
    /// </summary>
    public static SipDnsMessage CreateQuery(ushort id, string name, SipDnsRecordType type, ushort? ednsPayloadSize)
    {
        return new SipDnsMessage
        {
            Id = id,
            RecursionDesired = true,
            Questions = [new SipDnsQuestion(name, type, InternetClass)],
            Opt = ednsPayloadSize is { } size ? new SipDnsOptRecord(size, 0, 0, dnssecOk: false) : null
        };
    }

    // ------------------------------------------------------------------ encoding

    /// <summary>
    /// Encodes the message into <paramref name="destination"/>, compressing owner names and the names inside CNAME and
    /// SOA data (RFC 1035 section 4.1.4). SRV targets and NAPTR replacements are written uncompressed, as RFC 2782 and
    /// RFC 3403 section 4.1 require.
    /// </summary>
    /// <returns>False when the message does not fit or a name is not a valid domain name.</returns>
    public bool TryEncode(Span<byte> destination, out int written)
    {
        written = 0;
        if (destination.Length < HeaderLength)
        {
            return false;
        }

        int additionalCount = Additionals.Count + (Opt is null ? 0 : 1);
        if (Questions.Count > ushort.MaxValue || Answers.Count > ushort.MaxValue || Authorities.Count > ushort.MaxValue || additionalCount > ushort.MaxValue)
        {
            return false;
        }

        ushort code = (ushort)ResponseCode;
        ushort flags = (ushort)(
            (IsResponse ? 0x8000 : 0)
            | ((Opcode & 0xF) << 11)
            | (Authoritative ? 0x0400 : 0)
            | (Truncated ? 0x0200 : 0)
            | (RecursionDesired ? 0x0100 : 0)
            | (RecursionAvailable ? 0x0080 : 0)
            | (AuthenticData ? 0x0020 : 0)
            | (CheckingDisabled ? 0x0010 : 0)
            | (code & 0xF));
        BinaryPrimitives.WriteUInt16BigEndian(destination, Id);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], flags);
        BinaryPrimitives.WriteUInt16BigEndian(destination[4..], (ushort)Questions.Count);
        BinaryPrimitives.WriteUInt16BigEndian(destination[6..], (ushort)Answers.Count);
        BinaryPrimitives.WriteUInt16BigEndian(destination[8..], (ushort)Authorities.Count);
        BinaryPrimitives.WriteUInt16BigEndian(destination[10..], (ushort)additionalCount);

        var compression = new NameCompressor();
        int offset = HeaderLength;
        foreach (SipDnsQuestion question in Questions)
        {
            if (!TryWriteName(destination, ref offset, question.Name, compression) || !TryWriteUInt16(destination, ref offset, (ushort)question.Type) || !TryWriteUInt16(destination, ref offset, question.Class))
            {
                return false;
            }
        }

        if (!TryWriteRecords(destination, ref offset, Answers, compression) || !TryWriteRecords(destination, ref offset, Authorities, compression) || !TryWriteRecords(destination, ref offset, Additionals, compression))
        {
            return false;
        }

        if (Opt is { } opt)
        {
            // The OPT record carries the upper eight bits of the response code (RFC 6891 section 6.1.3).
            var withCode = new SipDnsOptRecord(opt.UdpPayloadSize, (byte)(code >> 4), opt.Version, opt.DnssecOk);
            if (!TryWriteRecord(destination, ref offset, withCode, compression))
            {
                return false;
            }
        }

        written = offset;
        return true;
    }

    private static bool TryWriteRecords(Span<byte> destination, ref int offset, IReadOnlyList<SipDnsRecord> records, NameCompressor compression)
    {
        foreach (SipDnsRecord record in records)
        {
            if (!TryWriteRecord(destination, ref offset, record, compression))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryWriteRecord(Span<byte> destination, ref int offset, SipDnsRecord record, NameCompressor compression)
    {
        if (!TryWriteName(destination, ref offset, record.Name, compression)
            || !TryWriteUInt16(destination, ref offset, (ushort)record.Type)
            || !TryWriteUInt16(destination, ref offset, record.Class)
            || !TryWriteUInt32(destination, ref offset, record.TimeToLive))
        {
            return false;
        }

        int lengthOffset = offset;
        if (!TryWriteUInt16(destination, ref offset, 0))
        {
            return false;
        }

        int dataStart = offset;
        bool ok = record switch
        {
            SipDnsAddressRecord address => TryWriteAddress(destination, ref offset, address.Address),
            SipDnsCnameRecord cname => TryWriteName(destination, ref offset, cname.CanonicalName, compression),
            SipDnsSrvRecord srv => TryWriteUInt16(destination, ref offset, srv.Priority)
                && TryWriteUInt16(destination, ref offset, srv.Weight)
                && TryWriteUInt16(destination, ref offset, srv.Port)
                && TryWriteName(destination, ref offset, srv.Target, compression: null),
            SipDnsNaptrRecord naptr => TryWriteUInt16(destination, ref offset, naptr.Order)
                && TryWriteUInt16(destination, ref offset, naptr.Preference)
                && TryWriteCharacterString(destination, ref offset, naptr.Flags)
                && TryWriteCharacterString(destination, ref offset, naptr.Services)
                && TryWriteCharacterString(destination, ref offset, naptr.Regexp)
                && TryWriteName(destination, ref offset, naptr.Replacement, compression: null),
            SipDnsSoaRecord soa => TryWriteName(destination, ref offset, soa.PrimaryServer, compression)
                && TryWriteName(destination, ref offset, soa.Mailbox, compression)
                && TryWriteUInt32(destination, ref offset, soa.Serial)
                && TryWriteUInt32(destination, ref offset, soa.Refresh)
                && TryWriteUInt32(destination, ref offset, soa.Retry)
                && TryWriteUInt32(destination, ref offset, soa.Expire)
                && TryWriteUInt32(destination, ref offset, soa.Minimum),
            SipDnsOptRecord => true,
            _ => false
        };

        if (!ok)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination[lengthOffset..], (ushort)(offset - dataStart));
        return true;
    }

    private static bool TryWriteAddress(Span<byte> destination, ref int offset, IPAddress address)
    {
        int length = address.AddressFamily == AddressFamily.InterNetworkV6 ? 16 : 4;
        if (destination.Length - offset < length || !address.TryWriteBytes(destination.Slice(offset, length), out int bytes) || bytes != length)
        {
            return false;
        }

        offset += length;
        return true;
    }

    private static bool TryWriteCharacterString(Span<byte> destination, ref int offset, string value)
    {
        // <character-string> (RFC 1035 section 3.3): a length octet and up to 255 octets.
        if (value.Length > 255 || destination.Length - offset < value.Length + 1)
        {
            return false;
        }

        destination[offset++] = (byte)value.Length;
        foreach (char c in value)
        {
            if (c > 0x7F)
            {
                return false;
            }

            destination[offset++] = (byte)c;
        }

        return true;
    }

    private static bool TryWriteUInt16(Span<byte> destination, ref int offset, ushort value)
    {
        if (destination.Length - offset < 2)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination[offset..], value);
        offset += 2;
        return true;
    }

    private static bool TryWriteUInt32(Span<byte> destination, ref int offset, uint value)
    {
        if (destination.Length - offset < 4)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination[offset..], value);
        offset += 4;
        return true;
    }

    /// <summary>
    /// Writes <paramref name="name"/> in wire form, ending in a compression pointer at the longest suffix written before
    /// when <paramref name="compression"/> is given (RFC 1035 section 4.1.4).
    /// </summary>
    private static bool TryWriteName(Span<byte> destination, ref int offset, string name, NameCompressor? compression)
    {
        Span<byte> wire = stackalloc byte[MaxNameLength];
        if (!TryEncodeName(name, wire, out int wireLength))
        {
            return false;
        }

        int position = 0;
        while (wire[position] != 0)
        {
            ReadOnlySpan<byte> suffix = wire[position..wireLength];
            if (compression is not null && compression.TryFind(suffix, out int pointerTarget))
            {
                if (destination.Length - offset < 2)
                {
                    return false;
                }

                BinaryPrimitives.WriteUInt16BigEndian(destination[offset..], (ushort)(0xC000 | pointerTarget));
                offset += 2;
                return true;
            }

            int labelLength = wire[position];
            if (destination.Length - offset < labelLength + 1)
            {
                return false;
            }

            compression?.Add(suffix, offset);
            wire.Slice(position, labelLength + 1).CopyTo(destination[offset..]);
            offset += labelLength + 1;
            position += labelLength + 1;
        }

        if (destination.Length - offset < 1)
        {
            return false;
        }

        destination[offset++] = 0;
        return true;
    }

    /// <summary>
    /// Converts a presentation-form name (labels separated by ".", optional trailing dot, <c>\DDD</c> and <c>\X</c>
    /// escapes per RFC 1035 section 5.1) to uncompressed wire form.
    /// </summary>
    /// <returns>False for an empty label, a label over 63 octets, a name over 255 octets, or a bad escape.</returns>
    internal static bool TryEncodeName(ReadOnlySpan<char> name, Span<byte> destination, out int written)
    {
        written = 0;
        if (name.Length == 0 || (name.Length == 1 && name[0] == '.'))
        {
            if (destination.Length < 1)
            {
                return false;
            }

            destination[0] = 0;
            written = 1;
            return true;
        }

        int offset = 0;
        int labelStart = -1;
        int i = 0;
        while (i < name.Length)
        {
            if (labelStart < 0)
            {
                if (offset >= destination.Length)
                {
                    return false;
                }

                labelStart = offset++;
            }

            char c = name[i];
            if (c == '.')
            {
                int length = offset - labelStart - 1;
                if (length == 0)
                {
                    return false;
                }

                destination[labelStart] = (byte)length;
                labelStart = -1;
                i++;
                continue;
            }

            byte value;
            if (c == '\\')
            {
                if (i + 1 >= name.Length)
                {
                    return false;
                }

                if (char.IsAsciiDigit(name[i + 1]))
                {
                    if (i + 3 >= name.Length || !char.IsAsciiDigit(name[i + 2]) || !char.IsAsciiDigit(name[i + 3]))
                    {
                        return false;
                    }

                    int decimalValue = ((name[i + 1] - '0') * 100) + ((name[i + 2] - '0') * 10) + (name[i + 3] - '0');
                    if (decimalValue > 255)
                    {
                        return false;
                    }

                    value = (byte)decimalValue;
                    i += 4;
                }
                else
                {
                    if (name[i + 1] > 0x7F)
                    {
                        return false;
                    }

                    value = (byte)name[i + 1];
                    i += 2;
                }
            }
            else
            {
                if (c > 0x7F)
                {
                    return false;
                }

                value = (byte)c;
                i++;
            }

            if (offset >= destination.Length || offset - labelStart > MaxLabelLength)
            {
                return false;
            }

            destination[offset++] = value;
        }

        if (labelStart >= 0)
        {
            int length = offset - labelStart - 1;
            if (length == 0)
            {
                return false;
            }

            destination[labelStart] = (byte)length;
        }

        if (offset >= destination.Length || offset + 1 > MaxNameLength)
        {
            return false;
        }

        destination[offset++] = 0;
        written = offset;
        return true;
    }

    // ------------------------------------------------------------------ decoding

    /// <summary>
    /// Decodes a DNS message. Never throws: every structural error (truncated header or record, a record running past
    /// its RDLENGTH, an A or AAAA record of the wrong length, a bad label type, a pointer loop or forward pointer, a name
    /// over 255 octets, more than one OPT record) returns <see langword="false"/>.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> message, [NotNullWhen(true)] out SipDnsMessage? decoded)
    {
        decoded = null;
        if (message.Length < HeaderLength)
        {
            return false;
        }

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(message);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(message[2..]);
        int questionCount = BinaryPrimitives.ReadUInt16BigEndian(message[4..]);
        int answerCount = BinaryPrimitives.ReadUInt16BigEndian(message[6..]);
        int authorityCount = BinaryPrimitives.ReadUInt16BigEndian(message[8..]);
        int additionalCount = BinaryPrimitives.ReadUInt16BigEndian(message[10..]);

        int offset = HeaderLength;

        // A question takes at least 5 octets and a record at least 11; cap the list capacity by what can fit.
        int remaining = message.Length - offset;
        if (questionCount > remaining / 5)
        {
            return false;
        }

        var questions = new SipDnsQuestion[questionCount];
        for (int i = 0; i < questionCount; i++)
        {
            if (!TryReadName(message, ref offset, out string? name) || message.Length - offset < 4)
            {
                return false;
            }

            var type = (SipDnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
            ushort questionClass = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]);
            offset += 4;
            questions[i] = new SipDnsQuestion(name, type, questionClass);
        }

        SipDnsOptRecord? opt = null;
        if (!TryReadSection(message, ref offset, answerCount, allowOpt: false, ref opt, out List<SipDnsRecord>? answers)
            || !TryReadSection(message, ref offset, authorityCount, allowOpt: false, ref opt, out List<SipDnsRecord>? authorities)
            || !TryReadSection(message, ref offset, additionalCount, allowOpt: true, ref opt, out List<SipDnsRecord>? additionals))
        {
            return false;
        }

        int responseCode = flags & 0xF;
        if (opt is not null)
        {
            responseCode |= opt.ExtendedResponseCode << 4;
        }

        decoded = new SipDnsMessage
        {
            Id = id,
            IsResponse = (flags & 0x8000) != 0,
            Opcode = (byte)((flags >> 11) & 0xF),
            Authoritative = (flags & 0x0400) != 0,
            Truncated = (flags & 0x0200) != 0,
            RecursionDesired = (flags & 0x0100) != 0,
            RecursionAvailable = (flags & 0x0080) != 0,
            AuthenticData = (flags & 0x0020) != 0,
            CheckingDisabled = (flags & 0x0010) != 0,
            ResponseCode = (SipDnsResponseCode)responseCode,
            Questions = questions,
            Answers = answers,
            Authorities = authorities,
            Additionals = additionals,
            Opt = opt
        };
        return true;
    }

    private static bool TryReadSection(ReadOnlySpan<byte> message, ref int offset, int count, bool allowOpt, ref SipDnsOptRecord? opt, [NotNullWhen(true)] out List<SipDnsRecord>? records)
    {
        records = null;
        if (count > (message.Length - offset) / 11)
        {
            return false;
        }

        var list = new List<SipDnsRecord>(count);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadName(message, ref offset, out string? name) || message.Length - offset < 10)
            {
                return false;
            }

            var type = (SipDnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
            ushort recordClass = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]);
            uint rawTtl = BinaryPrimitives.ReadUInt32BigEndian(message[(offset + 4)..]);
            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 8)..]);
            offset += 10;
            int dataEnd = offset + dataLength;
            if (dataEnd > message.Length)
            {
                return false;
            }

            if (type == SipDnsRecordType.Opt)
            {
                // RFC 6891 section 6.1.1: one OPT, in the additional section, owned by the root.
                if (!allowOpt || opt is not null || name != ".")
                {
                    return false;
                }

                opt = new SipDnsOptRecord(recordClass, (byte)(rawTtl >> 24), (byte)(rawTtl >> 16), (rawTtl & 0x8000) != 0);
                offset = dataEnd;
                continue;
            }

            // RFC 2181 section 8: a TTL with the most significant bit set is treated as zero.
            uint ttl = (rawTtl & 0x80000000) != 0 ? 0 : rawTtl;
            SipDnsRecord? record = null;
            if (recordClass == InternetClass)
            {
                if (!TryReadData(message, offset, dataEnd, name, type, ttl, out record))
                {
                    return false;
                }
            }

            if (record is not null)
            {
                list.Add(record);
            }

            offset = dataEnd;
        }

        records = list;
        return true;
    }

    private static bool TryReadData(ReadOnlySpan<byte> message, int offset, int dataEnd, string name, SipDnsRecordType type, uint ttl, out SipDnsRecord? record)
    {
        record = null;
        int length = dataEnd - offset;
        switch (type)
        {
            case SipDnsRecordType.A:
                if (length != 4)
                {
                    return false;
                }

                record = new SipDnsAddressRecord(name, ttl, new IPAddress(message.Slice(offset, 4)));
                return true;

            case SipDnsRecordType.Aaaa:
                if (length != 16)
                {
                    return false;
                }

                record = new SipDnsAddressRecord(name, ttl, new IPAddress(message.Slice(offset, 16)));
                return true;

            case SipDnsRecordType.Cname:
            {
                if (!TryReadName(message, ref offset, out string? canonical) || offset > dataEnd)
                {
                    return false;
                }

                record = new SipDnsCnameRecord(name, ttl, canonical);
                return true;
            }

            case SipDnsRecordType.Srv:
            {
                if (length < 7)
                {
                    return false;
                }

                ushort priority = BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
                ushort weight = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]);
                ushort port = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 4)..]);
                offset += 6;

                // RFC 2782 forbids compressing the target, but some servers do; accept it as pjsip and libre do.
                if (!TryReadName(message, ref offset, out string? target) || offset > dataEnd)
                {
                    return false;
                }

                record = new SipDnsSrvRecord(name, ttl, priority, weight, port, target);
                return true;
            }

            case SipDnsRecordType.Naptr:
            {
                if (length < 8)
                {
                    return false;
                }

                ushort order = BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
                ushort preference = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]);
                offset += 4;
                if (!TryReadCharacterString(message, ref offset, dataEnd, out string? flags)
                    || !TryReadCharacterString(message, ref offset, dataEnd, out string? services)
                    || !TryReadCharacterString(message, ref offset, dataEnd, out string? regexp)
                    || !TryReadName(message, ref offset, out string? replacement)
                    || offset > dataEnd)
                {
                    return false;
                }

                record = new SipDnsNaptrRecord(name, ttl, order, preference, flags, services, regexp, replacement);
                return true;
            }

            case SipDnsRecordType.Soa:
            {
                if (!TryReadName(message, ref offset, out string? primary) || !TryReadName(message, ref offset, out string? mailbox) || dataEnd - offset != 20 || offset > dataEnd)
                {
                    return false;
                }

                ReadOnlySpan<byte> numbers = message.Slice(offset, 20);
                record = new SipDnsSoaRecord(
                    name,
                    ttl,
                    primary,
                    mailbox,
                    BinaryPrimitives.ReadUInt32BigEndian(numbers),
                    BinaryPrimitives.ReadUInt32BigEndian(numbers[4..]),
                    BinaryPrimitives.ReadUInt32BigEndian(numbers[8..]),
                    BinaryPrimitives.ReadUInt32BigEndian(numbers[12..]),
                    BinaryPrimitives.ReadUInt32BigEndian(numbers[16..]));
                return true;
            }

            default:
                // Unknown and unused types are skipped (RFC 3597 section 2 allows any type to appear).
                return true;
        }
    }

    private static bool TryReadCharacterString(ReadOnlySpan<byte> message, ref int offset, int end, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (offset >= end)
        {
            return false;
        }

        int length = message[offset];
        if (offset + 1 + length > end)
        {
            return false;
        }

        ReadOnlySpan<byte> bytes = message.Slice(offset + 1, length);
        value = bytes.Length == 0 ? string.Empty : Encoding.Latin1.GetString(bytes);
        offset += 1 + length;
        return true;
    }

    /// <summary>
    /// Reads a possibly compressed name at <paramref name="offset"/> and advances past it in place (a pointer counts
    /// two octets). Returns the presentation form without the trailing dot; the root is ".".
    /// </summary>
    internal static bool TryReadName(ReadOnlySpan<byte> message, ref int offset, [NotNullWhen(true)] out string? name)
    {
        name = null;
        Span<char> text = stackalloc char[MaxNameLength * 4];
        int textLength = 0;
        int position = offset;
        int limit = offset;
        int wireLength = 1;
        int jumps = 0;
        int end = -1;

        while (true)
        {
            if (position >= message.Length)
            {
                return false;
            }

            byte first = message[position];
            int kind = first & 0xC0;
            if (kind == 0xC0)
            {
                if (position + 1 >= message.Length)
                {
                    return false;
                }

                int target = ((first & 0x3F) << 8) | message[position + 1];

                // Only prior occurrences may be referenced (RFC 1035 section 4.1.4), and each jump must land before the
                // segment it continues, so the walk strictly moves backwards and cannot loop.
                if (target >= limit || ++jumps > MaxCompressionJumps)
                {
                    return false;
                }

                if (end < 0)
                {
                    end = position + 2;
                }

                limit = target;
                position = target;
                continue;
            }

            if (kind != 0)
            {
                // 0x40 and 0x80 are extended and reserved label types (RFC 6891 section 5).
                return false;
            }

            int labelLength = first;
            if (labelLength == 0)
            {
                if (end < 0)
                {
                    end = position + 1;
                }

                break;
            }

            if (position + 1 + labelLength > message.Length)
            {
                return false;
            }

            wireLength += labelLength + 1;
            if (wireLength > MaxNameLength)
            {
                return false;
            }

            if (textLength > 0)
            {
                text[textLength++] = '.';
            }

            foreach (byte b in message.Slice(position + 1, labelLength))
            {
                if (b > 0x20 && b < 0x7F && b != (byte)'.' && b != (byte)'\\')
                {
                    text[textLength++] = (char)b;
                }
                else
                {
                    text[textLength++] = '\\';
                    text[textLength++] = (char)('0' + (b / 100));
                    text[textLength++] = (char)('0' + ((b / 10) % 10));
                    text[textLength++] = (char)('0' + (b % 10));
                }
            }

            position += 1 + labelLength;
        }

        offset = end;
        name = textLength == 0 ? "." : new string(text[..textLength]);
        return true;
    }

    /// <summary>Compares two presentation-form names, ignoring ASCII case and a trailing dot (RFC 4343).</summary>
    internal static bool NamesEqual(string left, string right)
    {
        ReadOnlySpan<char> a = TrimDot(left);
        ReadOnlySpan<char> b = TrimDot(right);
        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> TrimDot(string name)
    {
        return name.Length > 1 && name[^1] == '.' ? name.AsSpan(0, name.Length - 1) : name.AsSpan();
    }

    /// <summary>Remembers the offsets of name suffixes already written, keyed case-insensitively.</summary>
    private sealed class NameCompressor
    {
        private readonly List<(byte[] Suffix, int Offset)> entries = [];

        public bool TryFind(ReadOnlySpan<byte> suffix, out int offset)
        {
            foreach ((byte[] candidate, int candidateOffset) in entries)
            {
                if (WireNamesEqual(candidate, suffix))
                {
                    offset = candidateOffset;
                    return true;
                }
            }

            offset = 0;
            return false;
        }

        public void Add(ReadOnlySpan<byte> suffix, int offset)
        {
            // Pointers carry fourteen bits of offset.
            if (offset <= 0x3FFF)
            {
                entries.Add((suffix.ToArray(), offset));
            }
        }

        private static bool WireNamesEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                byte x = a[i];
                byte y = b[i];
                if (x != y && ToLowerAscii(x) != ToLowerAscii(y))
                {
                    return false;
                }
            }

            return true;
        }

        private static byte ToLowerAscii(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;
    }
}
