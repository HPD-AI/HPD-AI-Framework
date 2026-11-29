#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace HPD.Media.Stun;

/// <summary>
/// Reads and writes plain STUN Binding messages without credentials: the requests and responses
/// used for server-reflexive address discovery, NAT keep-alives, and answering Binding requests that
/// arrive on a multiplexed port.
/// </summary>
public static class StunBindingMessage
{
    private static readonly ushort BindingRequest = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request);
    private static readonly ushort BindingSuccessResponse = StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.SuccessResponse);

    /// <summary>Fills the first 12 bytes of <paramref name="transactionId"/> with a random transaction identifier.</summary>
    public static void CreateTransactionId(Span<byte> transactionId)
    {
        if (transactionId.Length < StunMessage.TransactionIdLength)
        {
            throw new ArgumentException("The destination must hold a 12-byte STUN transaction identifier.", nameof(transactionId));
        }

        RandomNumberGenerator.Fill(transactionId[..StunMessage.TransactionIdLength]);
    }

    /// <summary>Writes one Binding request with no attributes.</summary>
    public static bool TryWriteBindingRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        out int bytesWritten)
    {
        bytesWritten = 0;
        var writer = new StunMessageWriter(destination);
        if (!writer.TryWriteHeader(BindingRequest, transactionId))
        {
            return false;
        }

        bytesWritten = writer.Length;
        return true;
    }

    /// <summary>Attempts to parse one Binding request and copy its transaction identifier.</summary>
    public static bool TryParseBindingRequest(
        ReadOnlySpan<byte> packet,
        Span<byte> transactionId)
    {
        if (transactionId.Length < StunMessage.TransactionIdLength ||
            !StunMessage.IsStunMessage(packet) ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != BindingRequest ||
            !StunMessage.HasWellFormedAttributes(packet[StunMessage.HeaderLength..]))
        {
            return false;
        }

        packet.Slice(8, StunMessage.TransactionIdLength).CopyTo(transactionId);
        return true;
    }

    /// <summary>Attempts to write a Binding success response for a Binding request packet.</summary>
    public static bool TryWriteBindingSuccessResponseForRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> request,
        IPEndPoint mappedEndPoint,
        out int bytesWritten)
    {
        bytesWritten = 0;
        Span<byte> transactionId = stackalloc byte[StunMessage.TransactionIdLength];
        return TryParseBindingRequest(request, transactionId) &&
            TryWriteBindingSuccessResponse(destination, transactionId, mappedEndPoint, out bytesWritten);
    }

    /// <summary>
    /// Attempts to parse a Binding success response for <paramref name="transactionId"/> and read the
    /// mapped endpoint: XOR-MAPPED-ADDRESS when present, else MAPPED-ADDRESS. Address values with a
    /// non-zero reserved byte are refused.
    /// </summary>
    public static bool TryParseBindingSuccessResponse(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint mappedEndPoint)
    {
        mappedEndPoint = new IPEndPoint(IPAddress.None, 0);
        if (transactionId.Length < StunMessage.TransactionIdLength ||
            !StunMessage.IsStunMessage(packet) ||
            BinaryPrimitives.ReadUInt16BigEndian(packet) != BindingSuccessResponse ||
            !packet.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId[..StunMessage.TransactionIdLength]))
        {
            return false;
        }

        ReadOnlySpan<byte> packetTransactionId = packet.Slice(8, StunMessage.TransactionIdLength);
        ReadOnlySpan<byte> attributes = packet[StunMessage.HeaderLength..];
        IPEndPoint? fallbackMappedAddress = null;
        while (attributes.Length > 0)
        {
            if (!StunMessage.TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
            {
                return false;
            }

            if (type == StunAttributeType.XorMappedAddress &&
                value.Length > 0 && value[0] == 0 &&
                StunMessage.TryReadAddress(value, packetTransactionId, xor: true, out IPEndPoint? xorMapped))
            {
                mappedEndPoint = xorMapped;
                return true;
            }

            if (type == StunAttributeType.MappedAddress &&
                value.Length > 0 && value[0] == 0 &&
                StunMessage.TryReadAddress(value, packetTransactionId, xor: false, out IPEndPoint? mapped))
            {
                fallbackMappedAddress = mapped;
            }
        }

        if (fallbackMappedAddress is not null)
        {
            mappedEndPoint = fallbackMappedAddress;
            return true;
        }

        return false;
    }

    /// <summary>Writes one Binding success response with an XOR-MAPPED-ADDRESS attribute.</summary>
    public static bool TryWriteBindingSuccessResponse(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        IPEndPoint mappedEndPoint,
        out int bytesWritten)
    {
        ArgumentNullException.ThrowIfNull(mappedEndPoint);
        bytesWritten = 0;
        var writer = new StunMessageWriter(destination);
        if (!writer.TryWriteHeader(BindingSuccessResponse, transactionId) ||
            !writer.TryWriteAddressAttribute(StunAttributeType.XorMappedAddress, mappedEndPoint, xor: true))
        {
            return false;
        }

        bytesWritten = writer.Length;
        return true;
    }
}
