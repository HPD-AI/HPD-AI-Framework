#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Text;
using HPD.Media.Stun;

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
/// A parsed ICE STUN message. Integrity is not verified by parsing; call
/// <see cref="IceStunMessage.VerifyIntegrity"/> with the short-term key.
/// </summary>
public readonly struct IceStunMessageView
{
    /// <summary>Gets the message class.</summary>
    public required StunMessageClass Class { get; init; }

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
    /// <summary>The ERROR-CODE value for a role conflict (RFC 8445 section 7.3.1.1).</summary>
    public const int RoleConflictErrorCode = 487;

    /// <summary>The largest message this type writes; it fits any path MTU WebRTC uses.</summary>
    public const int MaxMessageLength = 548;

    // ICE attributes (RFC 8445 section 16.1).
    private const ushort PriorityType = 0x0024;
    private const ushort UseCandidateType = 0x0025;
    private const ushort IceControlledType = 0x8029;
    private const ushort IceControllingType = 0x802A;

    // RFC 5389 section 15.3 bounds USERNAME at 513 bytes.
    private const int MaxUsernameBytes = 513;

    private static readonly ushort BindingRequestType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request);
    private static readonly ushort BindingSuccessType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.SuccessResponse);
    private static readonly ushort BindingErrorType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.ErrorResponse);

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
        if (!StunMessage.TryReadHeader(packet, out StunMessageHeader header))
        {
            return false;
        }

        ReadOnlySpan<byte> transactionBytes = packet.Slice(8, StunMessage.TransactionIdLength);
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

        ReadOnlySpan<byte> attributes = packet[StunMessage.HeaderLength..];
        while (attributes.Length > 0)
        {
            int offset = packet.Length - attributes.Length;
            if (!StunMessage.TryReadAttribute(ref attributes, out ushort attributeType, out ReadOnlySpan<byte> value))
            {
                return false;
            }

            int length = value.Length;
            if (attributeType == StunAttributeType.Fingerprint)
            {
                if (length != 4 || offset + StunMessage.FingerprintAttributeLength != packet.Length)
                {
                    return false;
                }

                if (BinaryPrimitives.ReadUInt32BigEndian(value) != StunMessage.ComputeFingerprint(packet[..offset]))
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
                    case StunAttributeType.Username:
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
                    case StunAttributeType.ErrorCode:
                        if (StunMessage.TryReadErrorCode(value, out int code, out _))
                        {
                            errorCode = code;
                        }

                        break;
                    case StunAttributeType.XorMappedAddress:
                        if (StunMessage.TryReadAddress(value, transactionBytes, xor: true, out IPEndPoint? xorMapped))
                        {
                            mapped = xorMapped;
                        }

                        break;
                    case StunAttributeType.MappedAddress:
                        if (StunMessage.TryReadAddress(value, transactionBytes, xor: false, out IPEndPoint? plainMapped))
                        {
                            fallbackMapped = plainMapped;
                        }

                        break;
                    case StunAttributeType.MessageIntegrity:
                        if (length != StunMessage.MessageIntegrityLength)
                        {
                            return false;
                        }

                        integrityOffset = offset;
                        break;
                }
            }
        }

        message = new IceStunMessageView
        {
            Class = header.Class,
            Method = header.Method,
            TransactionId = header.TransactionId,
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
        return StunMessage.VerifyMessageIntegrity(packet, message.IntegrityOffset, key);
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
        var writer = new StunMessageWriter(destination);
        if (request.Username is null ||
            Encoding.UTF8.GetByteCount(request.Username) > MaxUsernameBytes ||
            !writer.TryWriteHeader(BindingRequestType, transactionId) ||
            !writer.TryWriteUtf8Attribute(StunAttributeType.Username, request.Username) ||
            !writer.TryWriteUInt32Attribute(PriorityType, request.Priority) ||
            !writer.TryWriteUInt64Attribute(
                request.Role == IceRole.Controlling ? IceControllingType : IceControlledType,
                request.TieBreaker) ||
            (request.UseCandidate && !writer.TryWriteEmptyAttribute(UseCandidateType)) ||
            !TryFinish(ref writer, key, out bytesWritten))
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
        var writer = new StunMessageWriter(destination);
        if (!writer.TryWriteHeader(BindingSuccessType, transactionId) ||
            !writer.TryWriteAddressAttribute(StunAttributeType.XorMappedAddress, mappedEndPoint, xor: true) ||
            !TryFinish(ref writer, key, out bytesWritten))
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
        var writer = new StunMessageWriter(destination);
        if (!writer.TryWriteHeader(BindingErrorType, transactionId) ||
            !writer.TryWriteErrorCodeAttribute(errorCode, reason) ||
            !TryFinish(ref writer, key, out bytesWritten))
        {
            bytesWritten = 0;
            return false;
        }

        return true;
    }

    private static bool TryFinish(ref StunMessageWriter writer, ReadOnlySpan<byte> key, out int bytesWritten)
    {
        bytesWritten = 0;
        if (!writer.TryWriteMessageIntegrity(key) || !writer.TryWriteFingerprint())
        {
            return false;
        }

        bytesWritten = writer.Length;
        return true;
    }
}
