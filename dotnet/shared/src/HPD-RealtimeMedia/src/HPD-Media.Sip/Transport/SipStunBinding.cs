#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Stun;

namespace HPD.Media.Sip;

/// <summary>
/// Receives the STUN response to a Binding request a keep-alive flow sent from a SIP UDP port.
/// </summary>
internal interface ISipStunClient
{
    /// <summary>
    /// A Binding response with the client's transaction identifier arrived from <paramref name="source"/>:
    /// <paramref name="mapped"/> is the XOR-MAPPED-ADDRESS (else MAPPED-ADDRESS) of a success response, null for an error
    /// response or a success response without an address.
    /// </summary>
    void OnStunResponse(IPEndPoint source, bool success, IPEndPoint? mapped);
}

/// <summary>
/// STUN on the SIP UDP port: answers Binding requests with XOR-MAPPED-ADDRESS (RFC 5389 section
/// 7.3.1; RFC 5626 section 8; <c>re/sip/transp.c:417-443</c>) and routes Binding responses to the keep-alive flows that
/// sent the requests (RFC 5626 section 4.4.2). Uses the shared STUN codec. Anything else that looks like STUN is dropped.
/// </summary>
/// <remarks>
/// A request carrying FINGERPRINT gets a response with FINGERPRINT; a request with an unknown comprehension-required
/// attribute gets 420 with UNKNOWN-ATTRIBUTES (RFC 5389 section 7.3.1). Requests carrying MESSAGE-INTEGRITY are answered
/// without integrity, since the SIP port has no STUN credentials (libre does the same). Answering allocates nothing.
/// </remarks>
internal sealed class SipStunBinding
{
    private const int MaxResponseBytes = 128;
    private const int MaxUnknownAttributes = 8;

    private static readonly ushort BindingRequestType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request);
    private static readonly ushort BindingSuccessType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.SuccessResponse);
    private static readonly ushort BindingErrorType = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.ErrorResponse);

    private readonly ConcurrentDictionary<StunTransactionId, ISipStunClient> clients = new();
    private readonly SipTransportCounters counters;

    /// <summary>Creates the handler.</summary>
    /// <param name="respondToBindingRequests">True to answer Binding requests.</param>
    /// <param name="counters">Statistics.</param>
    public SipStunBinding(bool respondToBindingRequests, SipTransportCounters counters)
    {
        RespondToBindingRequests = respondToBindingRequests;
        this.counters = counters;
    }

    /// <summary>Gets a value indicating whether Binding requests are answered.</summary>
    public bool RespondToBindingRequests { get; }

    /// <summary>Gets the number of keep-alive transactions waiting for a response.</summary>
    public int PendingClients => clients.Count;

    /// <summary>Returns true when <paramref name="datagram"/> belongs to STUN demultiplexing: its first byte is 0x00 or 0x01 (RFC 7983 section 7).</summary>
    public static bool IsStunCandidate(ReadOnlySpan<byte> datagram) => datagram.Length > 0 && datagram[0] <= 0x01;

    /// <summary>Handles one datagram whose first byte is 0x00 or 0x01.</summary>
    /// <param name="transport">The socket it arrived on; responses leave from it.</param>
    /// <param name="datagram">The datagram.</param>
    /// <param name="sourceAddress">The source address (for the reply).</param>
    /// <param name="source">The source endpoint.</param>
    public void Handle(SipUdpTransport transport, ReadOnlySpan<byte> datagram, SocketAddress sourceAddress, IPEndPoint source)
    {
        if (!StunMessage.IsStunMessage(datagram))
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        if (type == BindingRequestType)
        {
            AnswerBindingRequest(transport, datagram, sourceAddress, source);
        }
        else if (type == BindingSuccessType || type == BindingErrorType)
        {
            DeliverResponse(datagram, source, type == BindingSuccessType);
        }
        else
        {
            Interlocked.Increment(ref counters.StunDropped);
        }
    }

    /// <summary>Registers a keep-alive transaction so its response reaches <paramref name="client"/>.</summary>
    public void Register(StunTransactionId transactionId, ISipStunClient client) => clients[transactionId] = client;

    /// <summary>Removes a keep-alive transaction.</summary>
    public void Unregister(StunTransactionId transactionId) => clients.TryRemove(transactionId, out _);

    /// <summary>Writes a Binding request without attributes (RFC 5626 section 4.4.2) and returns its length.</summary>
    public static int WriteBindingRequest(Span<byte> destination, StunTransactionId transactionId)
    {
        var writer = new StunMessageWriter(destination);
        if (!writer.TryWriteHeader(BindingRequestType, transactionId))
        {
            throw new ArgumentException("The destination is too small for a STUN header.", nameof(destination));
        }

        return writer.Length;
    }

    private void AnswerBindingRequest(SipUdpTransport transport, ReadOnlySpan<byte> request, SocketAddress sourceAddress, IPEndPoint source)
    {
        if (!RespondToBindingRequests)
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        ReadOnlySpan<byte> attributes = request[StunMessage.HeaderLength..];
        if (!StunMessage.HasWellFormedAttributes(attributes))
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        bool hasFingerprint = false;
        Span<ushort> unknown = stackalloc ushort[MaxUnknownAttributes];
        int unknownCount = 0;
        ReadOnlySpan<byte> cursor = attributes;
        while (cursor.Length > 0 && StunMessage.TryReadAttribute(ref cursor, out ushort attributeType, out _))
        {
            if (attributeType == StunAttributeType.Fingerprint)
            {
                hasFingerprint = true;
            }
            else if (attributeType < 0x8000 && !IsKnownComprehensionRequired(attributeType) && unknownCount < MaxUnknownAttributes)
            {
                unknown[unknownCount++] = attributeType;
            }
        }

        if (hasFingerprint && !HasValidFingerprint(request))
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        ReadOnlySpan<byte> transactionId = request.Slice(8, StunMessage.TransactionIdLength);
        Span<byte> response = stackalloc byte[MaxResponseBytes];
        var writer = new StunMessageWriter(response);
        bool written;
        if (unknownCount > 0)
        {
            Span<byte> list = stackalloc byte[MaxUnknownAttributes * 2];
            for (int i = 0; i < unknownCount; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(list[(i * 2)..], unknown[i]);
            }

            written = writer.TryWriteHeader(BindingErrorType, transactionId) &&
                writer.TryWriteErrorCodeAttribute(420, "Unknown Attribute") &&
                writer.TryWriteAttribute(StunAttributeType.UnknownAttributes, list[..(unknownCount * 2)]);
        }
        else
        {
            written = writer.TryWriteHeader(BindingSuccessType, transactionId) &&
                writer.TryWriteAddressAttribute(StunAttributeType.XorMappedAddress, source, xor: true);
        }

        if (written && hasFingerprint)
        {
            written = writer.TryWriteFingerprint();
        }

        if (!written)
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        try
        {
            transport.Send(response[..writer.Length], sourceAddress);
            Interlocked.Increment(ref counters.StunRequestsAnswered);
        }
        catch (SipTransportException)
        {
            Interlocked.Increment(ref counters.SendFailures);
        }
    }

    private void DeliverResponse(ReadOnlySpan<byte> response, IPEndPoint source, bool success)
    {
        var transactionId = StunTransactionId.Read(response.Slice(8, StunMessage.TransactionIdLength));
        if (!clients.TryGetValue(transactionId, out ISipStunClient? client))
        {
            Interlocked.Increment(ref counters.StunDropped);
            return;
        }

        IPEndPoint? mapped = null;
        if (success)
        {
            Span<byte> id = stackalloc byte[StunMessage.TransactionIdLength];
            transactionId.Write(id);
            if (StunBindingMessage.TryParseBindingSuccessResponse(response, id, out IPEndPoint parsed))
            {
                mapped = parsed;
            }
        }

        client.OnStunResponse(source, success, mapped);
    }

    // RFC 5389 section 15.5: CRC-32 of the message up to the attribute, XOR 0x5354554e, as the last attribute.
    private static bool HasValidFingerprint(ReadOnlySpan<byte> message)
    {
        if (message.Length < StunMessage.HeaderLength + StunMessage.FingerprintAttributeLength)
        {
            return false;
        }

        int offset = message.Length - StunMessage.FingerprintAttributeLength;
        if (BinaryPrimitives.ReadUInt16BigEndian(message[offset..]) != StunAttributeType.Fingerprint ||
            BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]) != 4)
        {
            return false;
        }

        // The fingerprint covers the header with the length already including the FINGERPRINT attribute.
        uint expected = StunMessage.ComputeFingerprint(message[..offset]);
        return BinaryPrimitives.ReadUInt32BigEndian(message[(offset + 4)..]) == expected;
    }

    private static bool IsKnownComprehensionRequired(ushort type) => type switch
    {
        StunAttributeType.MappedAddress => true,
        StunAttributeType.Username => true,
        StunAttributeType.MessageIntegrity => true,
        StunAttributeType.ErrorCode => true,
        StunAttributeType.UnknownAttributes => true,
        StunAttributeType.Realm => true,
        StunAttributeType.Nonce => true,
        StunAttributeType.XorMappedAddress => true,
        0x001C => true, // MESSAGE-INTEGRITY-SHA256 (RFC 8489)
        0x001D => true, // PASSWORD-ALGORITHM (RFC 8489)
        0x001E => true, // USERHASH (RFC 8489)
        0x0024 => true, // PRIORITY (RFC 8445)
        0x0025 => true, // USE-CANDIDATE (RFC 8445)
        _ => false
    };
}
