#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Stun;

/// <summary>
/// Identifies the class of a STUN message (RFC 5389 section 6).
/// </summary>
public enum StunMessageClass
{
    /// <summary>A request, answered by a success or error response.</summary>
    Request = 0,

    /// <summary>An indication, which gets no response.</summary>
    Indication = 1,

    /// <summary>A success response.</summary>
    SuccessResponse = 2,

    /// <summary>An error response carrying ERROR-CODE.</summary>
    ErrorResponse = 3
}

/// <summary>
/// A 96-bit STUN transaction identifier stored without allocation.
/// </summary>
/// <param name="High">The first 64 bits, big-endian.</param>
/// <param name="Low">The last 32 bits, big-endian.</param>
public readonly record struct StunTransactionId(ulong High, uint Low)
{
    /// <summary>Creates a cryptographically random transaction identifier.</summary>
    public static StunTransactionId CreateRandom()
    {
        Span<byte> bytes = stackalloc byte[StunMessage.TransactionIdLength];
        RandomNumberGenerator.Fill(bytes);
        return Read(bytes);
    }

    /// <summary>Reads a transaction identifier from the first 12 bytes of <paramref name="bytes"/>.</summary>
    public static StunTransactionId Read(ReadOnlySpan<byte> bytes)
    {
        return new StunTransactionId(
            BinaryPrimitives.ReadUInt64BigEndian(bytes),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]));
    }

    /// <summary>Writes the transaction identifier into the first 12 bytes of <paramref name="destination"/>.</summary>
    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64BigEndian(destination, High);
        BinaryPrimitives.WriteUInt32BigEndian(destination[8..], Low);
    }
}

/// <summary>
/// The fixed 20-byte header of a STUN message (RFC 5389 section 6).
/// </summary>
public readonly struct StunMessageHeader
{
    /// <summary>Gets the raw 14-bit message type: method and class interleaved.</summary>
    public required ushort MessageType { get; init; }

    /// <summary>Gets the 12-bit method, for example <see cref="StunMessage.BindingMethod"/>.</summary>
    public required ushort Method { get; init; }

    /// <summary>Gets the message class.</summary>
    public required StunMessageClass Class { get; init; }

    /// <summary>Gets the length of the attributes in bytes, excluding the header.</summary>
    public required int MessageLength { get; init; }

    /// <summary>Gets the transaction identifier.</summary>
    public required StunTransactionId TransactionId { get; init; }
}

/// <summary>
/// Attribute types defined by RFC 5389 section 18.2. Usage-specific attributes (ICE, TURN) are
/// defined by the packages that implement those usages.
/// </summary>
public static class StunAttributeType
{
    /// <summary>MAPPED-ADDRESS (RFC 5389 section 15.1).</summary>
    public const ushort MappedAddress = 0x0001;

    /// <summary>USERNAME (RFC 5389 section 15.3).</summary>
    public const ushort Username = 0x0006;

    /// <summary>MESSAGE-INTEGRITY (RFC 5389 section 15.4).</summary>
    public const ushort MessageIntegrity = 0x0008;

    /// <summary>ERROR-CODE (RFC 5389 section 15.6).</summary>
    public const ushort ErrorCode = 0x0009;

    /// <summary>UNKNOWN-ATTRIBUTES (RFC 5389 section 15.9).</summary>
    public const ushort UnknownAttributes = 0x000A;

    /// <summary>REALM (RFC 5389 section 15.7).</summary>
    public const ushort Realm = 0x0014;

    /// <summary>NONCE (RFC 5389 section 15.8).</summary>
    public const ushort Nonce = 0x0015;

    /// <summary>XOR-MAPPED-ADDRESS (RFC 5389 section 15.2).</summary>
    public const ushort XorMappedAddress = 0x0020;

    /// <summary>SOFTWARE (RFC 5389 section 15.10).</summary>
    public const ushort Software = 0x8022;

    /// <summary>ALTERNATE-SERVER (RFC 5389 section 15.11).</summary>
    public const ushort AlternateServer = 0x8023;

    /// <summary>FINGERPRINT (RFC 5389 section 15.5).</summary>
    public const ushort Fingerprint = 0x8028;
}

/// <summary>
/// Reads and writes the parts of a STUN message (RFC 5389) that every STUN usage shares: the header,
/// attribute framing, MAPPED-ADDRESS and XOR-MAPPED-ADDRESS, ERROR-CODE, MESSAGE-INTEGRITY
/// (HMAC-SHA1, section 15.4), FINGERPRINT (CRC-32, section 15.5), and the long-term credential key.
/// </summary>
/// <remarks>
/// Every method works on spans and returns false instead of throwing for malformed input. Parsing,
/// integrity verification, and fingerprint computation allocate nothing.
/// </remarks>
public static class StunMessage
{
    /// <summary>The length of the STUN header in bytes.</summary>
    public const int HeaderLength = 20;

    /// <summary>The length of a transaction identifier in bytes.</summary>
    public const int TransactionIdLength = 12;

    /// <summary>The magic cookie every RFC 5389 message carries at bytes 4 to 7.</summary>
    public const uint MagicCookie = 0x2112A442;

    /// <summary>The Binding method.</summary>
    public const ushort BindingMethod = 0x001;

    /// <summary>The length of the MESSAGE-INTEGRITY value (an HMAC-SHA1) in bytes.</summary>
    public const int MessageIntegrityLength = 20;

    /// <summary>The length of the whole MESSAGE-INTEGRITY attribute, header included.</summary>
    public const int MessageIntegrityAttributeLength = 24;

    /// <summary>The length of the whole FINGERPRINT attribute, header included.</summary>
    public const int FingerprintAttributeLength = 8;

    /// <summary>The longest ERROR-CODE reason phrase, in UTF-8 bytes (RFC 5389 section 15.6).</summary>
    public const int MaxErrorReasonBytes = 763;

    private const uint FingerprintXor = 0x5354554E;
    private const int StackIntegrityScratch = 512;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    /// <summary>Combines a method and a class into the 14-bit message type (RFC 5389 section 6).</summary>
    public static ushort GetMessageType(ushort method, StunMessageClass messageClass)
    {
        int c = (int)messageClass;
        return (ushort)((method & 0x000F) |
            ((method & 0x0070) << 1) |
            ((method & 0x0F80) << 2) |
            ((c & 0x1) << 4) |
            ((c & 0x2) << 7));
    }

    /// <summary>
    /// Reads the header of a STUN message. Returns false unless the packet is well-formed STUN framing:
    /// at least 20 bytes, the two most significant bits zero, the magic cookie, and a message length that
    /// is a multiple of four and equals the bytes after the header.
    /// </summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> packet, out StunMessageHeader header)
    {
        header = default;
        if (!IsStunMessage(packet))
        {
            return false;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        header = new StunMessageHeader
        {
            MessageType = type,
            Method = (ushort)((type & 0x000F) | ((type & 0x00E0) >> 1) | ((type & 0x3E00) >> 2)),
            Class = (StunMessageClass)(((type >> 4) & 0x1) | ((type >> 7) & 0x2)),
            MessageLength = packet.Length - HeaderLength,
            TransactionId = StunTransactionId.Read(packet.Slice(8, TransactionIdLength))
        };
        return true;
    }

    /// <summary>
    /// Returns true when the packet has well-formed STUN framing (see <see cref="TryReadHeader"/>).
    /// Used to tell STUN apart from other protocols multiplexed on the same port.
    /// </summary>
    public static bool IsStunMessage(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength ||
            (packet[0] & 0xC0) != 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie)
        {
            return false;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        return (messageLength & 3) == 0 && messageLength == packet.Length - HeaderLength;
    }

    /// <summary>
    /// Reads the next attribute from <paramref name="attributes"/> and advances it past the attribute's
    /// padding. Returns false when the remaining bytes cannot hold the attribute and its padding.
    /// </summary>
    public static bool TryReadAttribute(ref ReadOnlySpan<byte> attributes, out ushort type, out ReadOnlySpan<byte> value)
    {
        type = 0;
        value = default;
        if (attributes.Length < 4)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(attributes[2..]);
        int paddedLength = (length + 3) & ~3;
        if (paddedLength > attributes.Length - 4)
        {
            return false;
        }

        type = BinaryPrimitives.ReadUInt16BigEndian(attributes);
        value = attributes.Slice(4, length);
        attributes = attributes[(4 + paddedLength)..];
        return true;
    }

    /// <summary>Returns true when <paramref name="attributes"/> is a sequence of complete, padded attributes.</summary>
    public static bool HasWellFormedAttributes(ReadOnlySpan<byte> attributes)
    {
        while (attributes.Length > 0)
        {
            if (!TryReadAttribute(ref attributes, out _, out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Finds the first MESSAGE-INTEGRITY attribute of a STUN message. Returns false when the packet is
    /// not well-formed STUN, an attribute before it is malformed, or the attribute is absent or not 20 bytes.
    /// </summary>
    /// <param name="packet">The whole message.</param>
    /// <param name="integrityOffset">The offset of the attribute's type field from the start of the message.</param>
    public static bool TryFindMessageIntegrity(ReadOnlySpan<byte> packet, out int integrityOffset)
    {
        integrityOffset = -1;
        if (!IsStunMessage(packet))
        {
            return false;
        }

        ReadOnlySpan<byte> attributes = packet[HeaderLength..];
        while (attributes.Length > 0)
        {
            int offset = packet.Length - attributes.Length;
            if (!TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return false;
            }

            if (type == StunAttributeType.MessageIntegrity)
            {
                if (value.Length != MessageIntegrityLength)
                {
                    return false;
                }

                integrityOffset = offset;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the FINGERPRINT value (RFC 5389 section 15.5): the CRC-32 of the message up to the
    /// attribute, XOR 0x5354554E. The header length in <paramref name="messageBeforeFingerprint"/> must
    /// already count the FINGERPRINT attribute.
    /// </summary>
    public static uint ComputeFingerprint(ReadOnlySpan<byte> messageBeforeFingerprint)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in messageBeforeFingerprint)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return ~crc ^ FingerprintXor;
    }

    /// <summary>
    /// Computes MESSAGE-INTEGRITY (RFC 5389 section 15.4) over the bytes before the attribute. The
    /// header length is replaced, for the computation only, by the length through the end of
    /// MESSAGE-INTEGRITY, so attributes after it (FINGERPRINT) do not change the result.
    /// </summary>
    /// <param name="messageBeforeIntegrity">The message from its first byte up to the MESSAGE-INTEGRITY attribute.</param>
    /// <param name="key">The short-term or long-term credential key.</param>
    /// <param name="destination">Receives the 20-byte HMAC-SHA1.</param>
    public static void ComputeMessageIntegrity(ReadOnlySpan<byte> messageBeforeIntegrity, ReadOnlySpan<byte> key, Span<byte> destination)
    {
        if (messageBeforeIntegrity.Length < HeaderLength)
        {
            throw new ArgumentException("The message must include the 20-byte STUN header.", nameof(messageBeforeIntegrity));
        }

        if (destination.Length < MessageIntegrityLength)
        {
            throw new ArgumentException("The destination must hold a 20-byte HMAC-SHA1.", nameof(destination));
        }

        byte[]? rented = null;
        Span<byte> copy = messageBeforeIntegrity.Length <= StackIntegrityScratch
            ? stackalloc byte[StackIntegrityScratch]
            : (rented = ArrayPool<byte>.Shared.Rent(messageBeforeIntegrity.Length));
        try
        {
            copy = copy[..messageBeforeIntegrity.Length];
            messageBeforeIntegrity.CopyTo(copy);
            BinaryPrimitives.WriteUInt16BigEndian(
                copy[2..],
                (ushort)(messageBeforeIntegrity.Length - HeaderLength + MessageIntegrityAttributeLength));
            _ = HMACSHA1.HashData(key, copy, destination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Verifies the MESSAGE-INTEGRITY attribute at <paramref name="integrityOffset"/> in constant time.
    /// Returns false when the offset does not leave room for the attribute.
    /// </summary>
    public static bool VerifyMessageIntegrity(ReadOnlySpan<byte> packet, int integrityOffset, ReadOnlySpan<byte> key)
    {
        if (integrityOffset < HeaderLength || integrityOffset > packet.Length - MessageIntegrityAttributeLength)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[MessageIntegrityLength];
        ComputeMessageIntegrity(packet[..integrityOffset], key, mac);
        return CryptographicOperations.FixedTimeEquals(mac, packet.Slice(integrityOffset + 4, MessageIntegrityLength));
    }

    /// <summary>
    /// Creates the long-term credential key for MESSAGE-INTEGRITY: MD5(username ":" realm ":"
    /// SASLprep(password)) (RFC 5389 section 15.4).
    /// </summary>
    /// <exception cref="ArgumentException">SASLprep (RFC 4013) prohibits a character of the password.</exception>
    public static byte[] CreateLongTermCredentialKey(string username, string realm, string password)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(realm);
        ArgumentNullException.ThrowIfNull(password);
        if (!StunSaslPrep.TryPrepare(password, out string prepared))
        {
            throw new ArgumentException("The password contains characters that SASLprep (RFC 4013) prohibits.", nameof(password));
        }

        byte[] input = Encoding.UTF8.GetBytes(string.Concat(username, ":", realm, ":", prepared));
        return MD5.HashData(input);
    }

    /// <summary>
    /// Returns the length of a MAPPED-ADDRESS or XOR-MAPPED-ADDRESS value for an endpoint: 8 for IPv4,
    /// 20 for IPv6, 0 for other address families.
    /// </summary>
    public static int GetAddressValueLength(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        return endPoint.AddressFamily switch
        {
            AddressFamily.InterNetwork => 8,
            AddressFamily.InterNetworkV6 => 20,
            _ => 0
        };
    }

    /// <summary>
    /// Reads a MAPPED-ADDRESS (<paramref name="xor"/> false) or XOR-MAPPED-ADDRESS style value
    /// (RFC 5389 sections 15.1 and 15.2). The reserved first byte is ignored, as the RFC requires;
    /// the value must be exactly 8 bytes for IPv4 or 20 bytes for IPv6.
    /// </summary>
    /// <param name="value">The attribute value.</param>
    /// <param name="transactionId">The message's 12-byte transaction identifier; needed for an XOR'd IPv6 address.</param>
    /// <param name="xor">True for the XOR'd form.</param>
    /// <param name="endPoint">The address and port.</param>
    public static bool TryReadAddress(
        ReadOnlySpan<byte> value,
        ReadOnlySpan<byte> transactionId,
        bool xor,
        [NotNullWhen(true)] out IPEndPoint? endPoint)
    {
        endPoint = null;
        if (value.Length < 4)
        {
            return false;
        }

        int addressLength = value[1] switch
        {
            0x01 => 4,
            0x02 => 16,
            _ => 0
        };

        if (addressLength == 0 || value.Length != 4 + addressLength)
        {
            return false;
        }

        if (xor && addressLength == 16 && transactionId.Length < TransactionIdLength)
        {
            return false;
        }

        int port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
        Span<byte> address = stackalloc byte[16];
        value.Slice(4, addressLength).CopyTo(address);
        if (xor)
        {
            port ^= (int)(MagicCookie >> 16);
            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask, MagicCookie);
            if (addressLength == 16)
            {
                transactionId[..TransactionIdLength].CopyTo(mask[4..]);
            }

            for (int i = 0; i < addressLength; i++)
            {
                address[i] ^= mask[i];
            }
        }

        endPoint = new IPEndPoint(new IPAddress(address[..addressLength]), port);
        return true;
    }

    /// <summary>
    /// Writes a MAPPED-ADDRESS (<paramref name="xor"/> false) or XOR-MAPPED-ADDRESS style value.
    /// Returns false for address families other than IPv4 and IPv6 or when the destination is too small.
    /// </summary>
    /// <param name="destination">Receives 8 (IPv4) or 20 (IPv6) bytes.</param>
    /// <param name="transactionId">The message's 12-byte transaction identifier; needed for an XOR'd IPv6 address.</param>
    /// <param name="endPoint">The address and port.</param>
    /// <param name="xor">True for the XOR'd form.</param>
    /// <param name="bytesWritten">The value length.</param>
    public static bool TryWriteAddress(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint endPoint,
        bool xor,
        out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        bytesWritten = 0;
        int valueLength = GetAddressValueLength(endPoint);
        if (valueLength == 0 || destination.Length < valueLength)
        {
            return false;
        }

        int addressLength = valueLength - 4;
        if (xor && addressLength == 16 && transactionId.Length < TransactionIdLength)
        {
            return false;
        }

        Span<byte> value = destination[..valueLength];
        value[0] = 0;
        value[1] = addressLength == 4 ? (byte)0x01 : (byte)0x02;
        int port = xor ? endPoint.Port ^ (int)(MagicCookie >> 16) : endPoint.Port;
        BinaryPrimitives.WriteUInt16BigEndian(value[2..], (ushort)port);
        _ = endPoint.Address.TryWriteBytes(value[4..], out _);
        if (xor)
        {
            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask, MagicCookie);
            if (addressLength == 16)
            {
                transactionId[..TransactionIdLength].CopyTo(mask[4..]);
            }

            for (int i = 0; i < addressLength; i++)
            {
                value[4 + i] ^= mask[i];
            }
        }

        bytesWritten = valueLength;
        return true;
    }

    /// <summary>
    /// Reads an ERROR-CODE value (RFC 5389 section 15.6). The reserved bits are ignored; the class must
    /// be 3 to 6 and the number 0 to 99.
    /// </summary>
    /// <param name="value">The attribute value.</param>
    /// <param name="errorCode">The code, for example 401.</param>
    /// <param name="reasonPhrase">The UTF-8 reason phrase bytes after the code.</param>
    public static bool TryReadErrorCode(ReadOnlySpan<byte> value, out int errorCode, out ReadOnlySpan<byte> reasonPhrase)
    {
        errorCode = 0;
        reasonPhrase = default;
        if (value.Length < 4)
        {
            return false;
        }

        int errorClass = value[2] & 0x07;
        int number = value[3];
        if (errorClass is < 3 or > 6 || number > 99)
        {
            return false;
        }

        errorCode = (errorClass * 100) + number;
        reasonPhrase = value[4..];
        return true;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }
}

/// <summary>
/// Writes a STUN message into a caller-supplied buffer: the header, then attributes, then optionally
/// MESSAGE-INTEGRITY and FINGERPRINT. Every write keeps the header's message length current and
/// returns false, writing nothing further, when the buffer is too small.
/// </summary>
public ref struct StunMessageWriter
{
    private readonly Span<byte> destination;
    private int length;

    /// <summary>Starts a message at the beginning of <paramref name="destination"/>.</summary>
    public StunMessageWriter(Span<byte> destination)
    {
        this.destination = destination;
        length = 0;
    }

    /// <summary>
    /// Continues a message whose header and first attributes already occupy the first
    /// <paramref name="length"/> bytes of <paramref name="destination"/>.
    /// </summary>
    public StunMessageWriter(Span<byte> destination, int length)
    {
        if (length < StunMessage.HeaderLength || length > destination.Length || (length & 3) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "The length must cover the header and whole attributes within the destination.");
        }

        this.destination = destination;
        this.length = length;
    }

    /// <summary>Gets the number of bytes written so far.</summary>
    public readonly int Length => length;

    /// <summary>Writes the header with a zero message length.</summary>
    public bool TryWriteHeader(ushort messageType, StunTransactionId transactionId)
    {
        if (destination.Length < StunMessage.HeaderLength)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, messageType);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], StunMessage.MagicCookie);
        transactionId.Write(destination[8..]);
        length = StunMessage.HeaderLength;
        return true;
    }

    /// <summary>Writes the header with a zero message length, copying the first 12 bytes of <paramref name="transactionId"/>.</summary>
    public bool TryWriteHeader(ushort messageType, ReadOnlySpan<byte> transactionId)
    {
        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            return false;
        }

        return TryWriteHeader(messageType, StunTransactionId.Read(transactionId));
    }

    /// <summary>
    /// Reserves an attribute of <paramref name="valueLength"/> bytes, zeroes it and its padding, and
    /// returns its value span for the caller to fill.
    /// </summary>
    public bool TryReserveAttribute(ushort type, int valueLength, out Span<byte> value)
    {
        int paddedLength = (valueLength + 3) & ~3;
        if (length < StunMessage.HeaderLength ||
            valueLength is < 0 or > ushort.MaxValue ||
            destination.Length - length < 4 + paddedLength)
        {
            value = default;
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination[length..], type);
        BinaryPrimitives.WriteUInt16BigEndian(destination[(length + 2)..], (ushort)valueLength);
        destination.Slice(length + 4, paddedLength).Clear();
        value = destination.Slice(length + 4, valueLength);
        length += 4 + paddedLength;
        UpdateMessageLength();
        return true;
    }

    /// <summary>Writes an attribute with the given value.</summary>
    public bool TryWriteAttribute(ushort type, ReadOnlySpan<byte> value)
    {
        if (!TryReserveAttribute(type, value.Length, out Span<byte> span))
        {
            return false;
        }

        value.CopyTo(span);
        return true;
    }

    /// <summary>Writes an attribute with an empty value.</summary>
    public bool TryWriteEmptyAttribute(ushort type) => TryReserveAttribute(type, 0, out _);

    /// <summary>Writes an attribute holding a big-endian 32-bit value.</summary>
    public bool TryWriteUInt32Attribute(ushort type, uint value)
    {
        if (!TryReserveAttribute(type, 4, out Span<byte> span))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(span, value);
        return true;
    }

    /// <summary>Writes an attribute holding a big-endian 64-bit value.</summary>
    public bool TryWriteUInt64Attribute(ushort type, ulong value)
    {
        if (!TryReserveAttribute(type, 8, out Span<byte> span))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt64BigEndian(span, value);
        return true;
    }

    /// <summary>Writes an attribute holding UTF-8 text (USERNAME, REALM, NONCE, SOFTWARE).</summary>
    public bool TryWriteUtf8Attribute(ushort type, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        if (!TryReserveAttribute(type, byteCount, out Span<byte> span))
        {
            return false;
        }

        _ = Encoding.UTF8.GetBytes(value, span);
        return true;
    }

    /// <summary>
    /// Writes a MAPPED-ADDRESS style attribute (<paramref name="xor"/> false) or an XOR'd one such as
    /// XOR-MAPPED-ADDRESS, using the transaction identifier already in the header.
    /// </summary>
    public bool TryWriteAddressAttribute(ushort type, IPEndPoint endPoint, bool xor)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        int valueLength = StunMessage.GetAddressValueLength(endPoint);
        if (valueLength == 0 || length < StunMessage.HeaderLength || !TryReserveAttribute(type, valueLength, out Span<byte> value))
        {
            return false;
        }

        return StunMessage.TryWriteAddress(value, destination.Slice(8, StunMessage.TransactionIdLength), endPoint, xor, out _);
    }

    /// <summary>
    /// Writes ERROR-CODE (RFC 5389 section 15.6). Returns false for a code outside 300 to 699 or a
    /// reason phrase longer than <see cref="StunMessage.MaxErrorReasonBytes"/>.
    /// </summary>
    public bool TryWriteErrorCodeAttribute(int errorCode, string reasonPhrase)
    {
        ArgumentNullException.ThrowIfNull(reasonPhrase);
        int reasonLength = Encoding.UTF8.GetByteCount(reasonPhrase);
        if (errorCode is < 300 or > 699 ||
            reasonLength > StunMessage.MaxErrorReasonBytes ||
            !TryReserveAttribute(StunAttributeType.ErrorCode, 4 + reasonLength, out Span<byte> value))
        {
            return false;
        }

        value[0] = 0;
        value[1] = 0;
        value[2] = (byte)(errorCode / 100);
        value[3] = (byte)(errorCode % 100);
        _ = Encoding.UTF8.GetBytes(reasonPhrase, value[4..]);
        return true;
    }

    /// <summary>
    /// Appends MESSAGE-INTEGRITY keyed with <paramref name="key"/> (RFC 5389 section 15.4). Only
    /// FINGERPRINT may follow it.
    /// </summary>
    public bool TryWriteMessageIntegrity(ReadOnlySpan<byte> key)
    {
        int integrityOffset = length;
        if (!TryReserveAttribute(StunAttributeType.MessageIntegrity, StunMessage.MessageIntegrityLength, out Span<byte> mac))
        {
            return false;
        }

        // The header length now counts MESSAGE-INTEGRITY; the HMAC covers the bytes before it.
        _ = HMACSHA1.HashData(key, destination[..integrityOffset], mac);
        return true;
    }

    /// <summary>Appends FINGERPRINT (RFC 5389 section 15.5); it must be the last attribute.</summary>
    public bool TryWriteFingerprint()
    {
        int fingerprintOffset = length;
        if (!TryReserveAttribute(StunAttributeType.Fingerprint, 4, out Span<byte> value))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32BigEndian(value, StunMessage.ComputeFingerprint(destination[..fingerprintOffset]));
        return true;
    }

    private readonly void UpdateMessageLength()
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)(length - StunMessage.HeaderLength));
    }
}
