#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.WebRTC;

/// <summary>
/// Identifies the ICE role of an agent (RFC 8445 section 6.1.1).
/// </summary>
public enum IceRole
{
    /// <summary>The agent waits for the peer to nominate a pair. Browser answers and ICE-lite agents are controlled.</summary>
    Controlled = 0,

    /// <summary>The agent nominates the selected pair with USE-CANDIDATE. The offerer is normally controlling.</summary>
    Controlling = 1
}

/// <summary>
/// Identifies the class of a STUN message.
/// </summary>
public enum IceStunMessageClass
{
    Request = 0,
    Indication = 1,
    SuccessResponse = 2,
    ErrorResponse = 3
}

/// <summary>
/// A 96-bit STUN transaction identifier stored without allocation.
/// </summary>
public readonly record struct StunTransactionId(ulong High, uint Low)
{
    /// <summary>Creates a cryptographically random transaction identifier.</summary>
    public static StunTransactionId CreateRandom()
    {
        Span<byte> bytes = stackalloc byte[12];
        RandomNumberGenerator.Fill(bytes);
        return Read(bytes);
    }

    /// <summary>Reads a transaction identifier from 12 bytes.</summary>
    public static StunTransactionId Read(ReadOnlySpan<byte> bytes)
    {
        return new StunTransactionId(
            BinaryPrimitives.ReadUInt64BigEndian(bytes),
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]));
    }

    /// <summary>Writes the transaction identifier into 12 bytes.</summary>
    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64BigEndian(destination, High);
        BinaryPrimitives.WriteUInt32BigEndian(destination[8..], Low);
    }
}

/// <summary>
/// A parsed ICE STUN message. Integrity is not verified by parsing; call
/// <see cref="IceStunMessage.VerifyIntegrity"/> with the short-term key.
/// </summary>
public readonly struct IceStunMessageView
{
    /// <summary>Gets the message class.</summary>
    public required IceStunMessageClass Class { get; init; }

    /// <summary>Gets the STUN method. Binding is 0x001.</summary>
    public required ushort Method { get; init; }

    /// <summary>Gets the transaction identifier.</summary>
    public required StunTransactionId TransactionId { get; init; }

    /// <summary>Gets the USERNAME attribute when present.</summary>
    public string? Username { get; init; }

    /// <summary>Gets the PRIORITY attribute when present.</summary>
    public uint? Priority { get; init; }

    /// <summary>Gets a value indicating whether USE-CANDIDATE is present.</summary>
    public bool UseCandidate { get; init; }

    /// <summary>Gets the ICE-CONTROLLING tie-breaker when present.</summary>
    public ulong? IceControlling { get; init; }

    /// <summary>Gets the ICE-CONTROLLED tie-breaker when present.</summary>
    public ulong? IceControlled { get; init; }

    /// <summary>Gets the ERROR-CODE value (for example 487) when present.</summary>
    public int? ErrorCode { get; init; }

    /// <summary>Gets the XOR-MAPPED-ADDRESS (or MAPPED-ADDRESS) endpoint when present.</summary>
    public IPEndPoint? MappedEndPoint { get; init; }

    /// <summary>Gets a value indicating whether MESSAGE-INTEGRITY is present.</summary>
    public bool HasMessageIntegrity => IntegrityOffset >= 0;

    /// <summary>Gets a value indicating whether a valid FINGERPRINT is present.</summary>
    public bool HasFingerprint { get; init; }

    internal int IntegrityOffset { get; init; }
}

/// <summary>
/// Describes one ICE connectivity-check Binding Request (RFC 8445 section 7.1.1).
/// </summary>
public readonly struct IceBindingRequest
{
    /// <summary>Gets the USERNAME value: <c>remoteUfrag:localUfrag</c>.</summary>
    public required string Username { get; init; }

    /// <summary>Gets the PRIORITY a peer-reflexive candidate learned from this check would get.</summary>
    public required uint Priority { get; init; }

    /// <summary>Gets the sender's ICE role.</summary>
    public required IceRole Role { get; init; }

    /// <summary>Gets the sender's tie-breaker.</summary>
    public required ulong TieBreaker { get; init; }

    /// <summary>Gets a value indicating whether the controlling agent nominates the pair.</summary>
    public bool UseCandidate { get; init; }
}

/// <summary>
/// Reads and writes ICE STUN Binding messages with short-term credentials: USERNAME, PRIORITY,
/// USE-CANDIDATE, ICE-CONTROLLING, ICE-CONTROLLED, ERROR-CODE, XOR-MAPPED-ADDRESS,
/// MESSAGE-INTEGRITY (HMAC-SHA1, RFC 5389 section 15.4), and FINGERPRINT (section 15.5).
/// </summary>
/// <remarks>
/// Browsers discard ICE checks and responses that lack a valid MESSAGE-INTEGRITY and FINGERPRINT.
/// Plain server-reflexive queries to public STUN servers use <see cref="StunBindingMessage"/>.
/// </remarks>
public static class IceStunMessage
{
    /// <summary>The STUN Binding method.</summary>
    public const ushort BindingMethod = 0x001;

    /// <summary>The ERROR-CODE value for a role conflict (RFC 8445 section 7.3.1.1).</summary>
    public const int RoleConflictErrorCode = 487;

    /// <summary>The largest message this type writes; it fits any path MTU WebRTC uses.</summary>
    public const int MaxMessageLength = 548;

    private const int HeaderLength = 20;
    private const uint MagicCookie = 0x2112A442;
    private const uint FingerprintXor = 0x5354554E;
    private const ushort MappedAddressType = 0x0001;
    private const ushort UsernameType = 0x0006;
    private const ushort MessageIntegrityType = 0x0008;
    private const ushort ErrorCodeType = 0x0009;
    private const ushort XorMappedAddressType = 0x0020;
    private const ushort PriorityType = 0x0024;
    private const ushort UseCandidateType = 0x0025;
    private const ushort FingerprintType = 0x8028;
    private const ushort IceControlledType = 0x8029;
    private const ushort IceControllingType = 0x802A;
    private const int IntegrityAttributeLength = 24;
    private const int FingerprintAttributeLength = 8;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    /// <summary>
    /// Creates the short-term credential key for a password (RFC 5389 section 15.4). ICE
    /// passwords are ASCII, so the SASLprep step leaves them unchanged.
    /// </summary>
    public static byte[] CreateShortTermKey(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return Encoding.UTF8.GetBytes(password);
    }

    /// <summary>
    /// Attempts to parse a STUN message. Returns false for anything that is not well-formed STUN
    /// or whose FINGERPRINT is present but wrong. Attributes after MESSAGE-INTEGRITY other than
    /// FINGERPRINT are ignored, as RFC 5389 section 15.4 requires.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out IceStunMessageView message)
    {
        message = default;
        if (packet.Length < HeaderLength ||
            (packet[0] & 0xC0) != 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != MagicCookie)
        {
            return false;
        }

        int messageLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((messageLength & 3) != 0 || messageLength != packet.Length - HeaderLength)
        {
            return false;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        ushort method = (ushort)((type & 0x000F) | ((type & 0x00E0) >> 1) | ((type & 0x3E00) >> 2));
        var messageClass = (IceStunMessageClass)(((type >> 4) & 0x1) | ((type >> 7) & 0x2));
        ReadOnlySpan<byte> transactionBytes = packet.Slice(8, 12);

        string? username = null;
        uint? priority = null;
        bool useCandidate = false;
        ulong? controlling = null;
        ulong? controlled = null;
        int? errorCode = null;
        IPEndPoint? mapped = null;
        IPEndPoint? fallbackMapped = null;
        int integrityOffset = -1;
        bool hasFingerprint = false;

        int offset = HeaderLength;
        while (offset < packet.Length)
        {
            if (packet.Length - offset < 4)
            {
                return false;
            }

            ushort attributeType = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
            int paddedLength = (length + 3) & ~3;
            if (paddedLength > packet.Length - offset - 4)
            {
                return false;
            }

            ReadOnlySpan<byte> value = packet.Slice(offset + 4, length);
            if (attributeType == FingerprintType)
            {
                if (length != 4 || offset + 8 != packet.Length)
                {
                    return false;
                }

                uint expected = ComputeCrc32(packet[..offset]) ^ FingerprintXor;
                if (BinaryPrimitives.ReadUInt32BigEndian(value) != expected)
                {
                    return false;
                }

                hasFingerprint = true;
            }
            else if (integrityOffset >= 0)
            {
                // Ignore attributes after MESSAGE-INTEGRITY other than FINGERPRINT.
            }
            else
            {
                switch (attributeType)
                {
                    case UsernameType:
                        username = Encoding.UTF8.GetString(value);
                        break;
                    case PriorityType when length == 4:
                        priority = BinaryPrimitives.ReadUInt32BigEndian(value);
                        break;
                    case UseCandidateType:
                        useCandidate = true;
                        break;
                    case IceControllingType when length == 8:
                        controlling = BinaryPrimitives.ReadUInt64BigEndian(value);
                        break;
                    case IceControlledType when length == 8:
                        controlled = BinaryPrimitives.ReadUInt64BigEndian(value);
                        break;
                    case ErrorCodeType when length >= 4:
                        errorCode = ((value[2] & 0x7) * 100) + value[3];
                        break;
                    case XorMappedAddressType:
                        if (TryReadAddress(value, transactionBytes, xor: true, out IPEndPoint? xorMapped))
                        {
                            mapped = xorMapped;
                        }

                        break;
                    case MappedAddressType:
                        if (TryReadAddress(value, transactionBytes, xor: false, out IPEndPoint? plainMapped))
                        {
                            fallbackMapped = plainMapped;
                        }

                        break;
                    case MessageIntegrityType:
                        if (length != 20)
                        {
                            return false;
                        }

                        integrityOffset = offset;
                        break;
                }
            }

            offset += 4 + paddedLength;
        }

        message = new IceStunMessageView
        {
            Class = messageClass,
            Method = method,
            TransactionId = StunTransactionId.Read(transactionBytes),
            Username = username,
            Priority = priority,
            UseCandidate = useCandidate,
            IceControlling = controlling,
            IceControlled = controlled,
            ErrorCode = errorCode,
            MappedEndPoint = mapped ?? fallbackMapped,
            IntegrityOffset = integrityOffset,
            HasFingerprint = hasFingerprint
        };
        return true;
    }

    /// <summary>
    /// Verifies MESSAGE-INTEGRITY with a short-term key in constant time. Returns false when the
    /// attribute is absent.
    /// </summary>
    public static bool VerifyIntegrity(ReadOnlySpan<byte> packet, in IceStunMessageView message, ReadOnlySpan<byte> key)
    {
        int integrityOffset = message.IntegrityOffset;
        if (integrityOffset < HeaderLength || integrityOffset + IntegrityAttributeLength > packet.Length)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[20];
        ComputeIntegrity(packet[..integrityOffset], key, mac);
        return CryptographicOperations.FixedTimeEquals(mac, packet.Slice(integrityOffset + 4, 20));
    }

    /// <summary>Writes a signed connectivity-check Binding Request with FINGERPRINT.</summary>
    public static bool TryWriteBindingRequest(
        Span<byte> destination,
        StunTransactionId transactionId,
        in IceBindingRequest request,
        ReadOnlySpan<byte> key,
        out int bytesWritten)
    {
        bytesWritten = 0;
        var writer = new Writer(destination);
        if (!writer.TryWriteHeader(0x0001, transactionId) ||
            !writer.TryWriteText(UsernameType, request.Username) ||
            !writer.TryWriteUInt32(PriorityType, request.Priority) ||
            !writer.TryWriteUInt64(
                request.Role == IceRole.Controlling ? IceControllingType : IceControlledType,
                request.TieBreaker) ||
            (request.UseCandidate && !writer.TryWriteEmpty(UseCandidateType)) ||
            !writer.TryFinish(key, out bytesWritten))
        {
            bytesWritten = 0;
            return false;
        }

        return true;
    }

    /// <summary>Writes a signed Binding success response carrying XOR-MAPPED-ADDRESS.</summary>
    public static bool TryWriteBindingSuccessResponse(
        Span<byte> destination,
        StunTransactionId transactionId,
        IPEndPoint mappedEndPoint,
        ReadOnlySpan<byte> key,
        out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(mappedEndPoint);
        bytesWritten = 0;
        var writer = new Writer(destination);
        if (!writer.TryWriteHeader(0x0101, transactionId) ||
            !writer.TryWriteXorMappedAddress(mappedEndPoint, transactionId) ||
            !writer.TryFinish(key, out bytesWritten))
        {
            bytesWritten = 0;
            return false;
        }

        return true;
    }

    /// <summary>Writes a signed Binding error response with ERROR-CODE.</summary>
    public static bool TryWriteBindingErrorResponse(
        Span<byte> destination,
        StunTransactionId transactionId,
        int errorCode,
        string reason,
        ReadOnlySpan<byte> key,
        out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(reason);
        bytesWritten = 0;
        if (errorCode is < 300 or > 699)
        {
            return false;
        }

        var writer = new Writer(destination);
        if (!writer.TryWriteHeader(0x0111, transactionId) ||
            !writer.TryWriteErrorCode(errorCode, reason) ||
            !writer.TryFinish(key, out bytesWritten))
        {
            bytesWritten = 0;
            return false;
        }

        return true;
    }

    private static void ComputeIntegrity(ReadOnlySpan<byte> beforeIntegrity, ReadOnlySpan<byte> key, Span<byte> mac)
    {
        // The header length must cover MESSAGE-INTEGRITY itself but not what follows it.
        Span<byte> header = stackalloc byte[HeaderLength];
        beforeIntegrity[..HeaderLength].CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], (ushort)(beforeIntegrity.Length - HeaderLength + IntegrityAttributeLength));

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, key);
        hmac.AppendData(header);
        hmac.AppendData(beforeIntegrity[HeaderLength..]);
        _ = hmac.GetHashAndReset(mac);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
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

    private static bool TryReadAddress(
        ReadOnlySpan<byte> value,
        ReadOnlySpan<byte> transactionId,
        bool xor,
        out IPEndPoint? endPoint)
    {
        endPoint = null;
        if (value.Length < 4)
        {
            return false;
        }

        int port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
        if (xor)
        {
            port ^= (int)(MagicCookie >> 16);
        }

        Span<byte> address = stackalloc byte[16];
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

        value.Slice(4, addressLength).CopyTo(address);
        if (xor)
        {
            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask, MagicCookie);
            transactionId.CopyTo(mask[4..]);
            for (int i = 0; i < addressLength; i++)
            {
                address[i] ^= mask[i];
            }
        }

        endPoint = new IPEndPoint(new IPAddress(address[..addressLength]), port);
        return true;
    }

    private ref struct Writer
    {
        private readonly Span<byte> destination;
        private int length;

        public Writer(Span<byte> destination)
        {
            this.destination = destination;
            length = 0;
        }

        public bool TryWriteHeader(ushort type, StunTransactionId transactionId)
        {
            if (destination.Length < HeaderLength)
            {
                return false;
            }

            BinaryPrimitives.WriteUInt16BigEndian(destination, type);
            BinaryPrimitives.WriteUInt32BigEndian(destination[4..], MagicCookie);
            transactionId.Write(destination[8..]);
            length = HeaderLength;
            return true;
        }

        public bool TryWriteText(ushort type, string text)
        {
            int byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount > 513 || !TryReserve(type, byteCount, out Span<byte> value))
            {
                return false;
            }

            _ = Encoding.UTF8.GetBytes(text, value);
            return true;
        }

        public bool TryWriteUInt32(ushort type, uint value)
        {
            if (!TryReserve(type, 4, out Span<byte> span))
            {
                return false;
            }

            BinaryPrimitives.WriteUInt32BigEndian(span, value);
            return true;
        }

        public bool TryWriteUInt64(ushort type, ulong value)
        {
            if (!TryReserve(type, 8, out Span<byte> span))
            {
                return false;
            }

            BinaryPrimitives.WriteUInt64BigEndian(span, value);
            return true;
        }

        public bool TryWriteEmpty(ushort type)
        {
            return TryReserve(type, 0, out _);
        }

        public bool TryWriteErrorCode(int errorCode, string reason)
        {
            int reasonLength = Encoding.UTF8.GetByteCount(reason);
            if (reasonLength > 763 || !TryReserve(ErrorCodeType, 4 + reasonLength, out Span<byte> value))
            {
                return false;
            }

            value[0] = 0;
            value[1] = 0;
            value[2] = (byte)(errorCode / 100);
            value[3] = (byte)(errorCode % 100);
            _ = Encoding.UTF8.GetBytes(reason, value[4..]);
            return true;
        }

        public bool TryWriteXorMappedAddress(IPEndPoint endPoint, StunTransactionId transactionId)
        {
            bool ipv4 = endPoint.AddressFamily == AddressFamily.InterNetwork;
            if (!ipv4 && endPoint.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            int addressLength = ipv4 ? 4 : 16;
            if (!TryReserve(XorMappedAddressType, 4 + addressLength, out Span<byte> value))
            {
                return false;
            }

            value[0] = 0;
            value[1] = ipv4 ? (byte)0x01 : (byte)0x02;
            BinaryPrimitives.WriteUInt16BigEndian(value[2..], (ushort)(endPoint.Port ^ (int)(MagicCookie >> 16)));
            Span<byte> mask = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask, MagicCookie);
            transactionId.Write(mask[4..]);
            _ = endPoint.Address.TryWriteBytes(value[4..], out _);
            for (int i = 0; i < addressLength; i++)
            {
                value[4 + i] ^= mask[i];
            }

            return true;
        }

        public bool TryFinish(ReadOnlySpan<byte> key, out int bytesWritten)
        {
            bytesWritten = 0;
            if (destination.Length < length + IntegrityAttributeLength + FingerprintAttributeLength)
            {
                return false;
            }

            int integrityOffset = length;
            BinaryPrimitives.WriteUInt16BigEndian(destination[integrityOffset..], MessageIntegrityType);
            BinaryPrimitives.WriteUInt16BigEndian(destination[(integrityOffset + 2)..], 20);
            ComputeIntegrity(destination[..integrityOffset], key, destination.Slice(integrityOffset + 4, 20));
            length += IntegrityAttributeLength;

            int fingerprintOffset = length;
            BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)(fingerprintOffset + FingerprintAttributeLength - HeaderLength));
            BinaryPrimitives.WriteUInt16BigEndian(destination[fingerprintOffset..], FingerprintType);
            BinaryPrimitives.WriteUInt16BigEndian(destination[(fingerprintOffset + 2)..], 4);
            uint crc = ComputeCrc32(destination[..fingerprintOffset]) ^ FingerprintXor;
            BinaryPrimitives.WriteUInt32BigEndian(destination[(fingerprintOffset + 4)..], crc);
            length += FingerprintAttributeLength;

            bytesWritten = length;
            return true;
        }

        private bool TryReserve(ushort type, int valueLength, out Span<byte> value)
        {
            int paddedLength = (valueLength + 3) & ~3;
            if (destination.Length < length + 4 + paddedLength)
            {
                value = default;
                return false;
            }

            BinaryPrimitives.WriteUInt16BigEndian(destination[length..], type);
            BinaryPrimitives.WriteUInt16BigEndian(destination[(length + 2)..], (ushort)valueLength);
            value = destination.Slice(length + 4, valueLength);
            destination.Slice(length + 4, paddedLength).Clear();
            length += 4 + paddedLength;
            return true;
        }
    }
}
