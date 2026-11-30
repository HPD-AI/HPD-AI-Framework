#nullable enable

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace HPD.Media.Sctp;

/// <summary>
/// The state cookie of INIT ACK (RFC 9260 section 5.1.3): what the responder needs to build the association when the
/// COOKIE ECHO comes back, signed with HMAC-SHA256 under a per-association secret so the responder keeps no state for
/// it and a forged or altered cookie is rejected.
/// </summary>
internal readonly struct SctpStateCookie
{
    public const int BodyLength = 56;
    public const int MacLength = 32;
    public const int Length = BodyLength + MacLength;
    private const byte Version = 1;

    public long CreatedAtMs { get; init; }

    public uint LifespanMs { get; init; }

    public uint LocalTag { get; init; }

    public uint PeerTag { get; init; }

    public uint LocalInitialTsn { get; init; }

    public uint PeerInitialTsn { get; init; }

    public uint PeerReceiverWindow { get; init; }

    public ushort PeerOutboundStreams { get; init; }

    public ushort PeerInboundStreams { get; init; }

    public bool PeerSupportsForwardTsn { get; init; }

    public bool PeerSupportsReconfig { get; init; }

    public uint LocalTieTag { get; init; }

    public uint PeerTieTag { get; init; }

    public ushort LocalOutboundStreams { get; init; }

    public ushort LocalInboundStreams { get; init; }

    public void Write(Span<byte> destination, ReadOnlySpan<byte> key)
    {
        Span<byte> body = destination[..BodyLength];
        body[0] = Version;
        body[1] = (byte)((PeerSupportsForwardTsn ? 1 : 0) | (PeerSupportsReconfig ? 2 : 0));
        body[2] = 0;
        body[3] = 0;
        BinaryPrimitives.WriteInt64BigEndian(body[4..], CreatedAtMs);
        BinaryPrimitives.WriteUInt32BigEndian(body[12..], LifespanMs);
        BinaryPrimitives.WriteUInt32BigEndian(body[16..], LocalTag);
        BinaryPrimitives.WriteUInt32BigEndian(body[20..], PeerTag);
        BinaryPrimitives.WriteUInt32BigEndian(body[24..], LocalInitialTsn);
        BinaryPrimitives.WriteUInt32BigEndian(body[28..], PeerInitialTsn);
        BinaryPrimitives.WriteUInt32BigEndian(body[32..], PeerReceiverWindow);
        BinaryPrimitives.WriteUInt16BigEndian(body[36..], PeerOutboundStreams);
        BinaryPrimitives.WriteUInt16BigEndian(body[38..], PeerInboundStreams);
        BinaryPrimitives.WriteUInt32BigEndian(body[40..], LocalTieTag);
        BinaryPrimitives.WriteUInt32BigEndian(body[44..], PeerTieTag);
        BinaryPrimitives.WriteUInt16BigEndian(body[48..], LocalOutboundStreams);
        BinaryPrimitives.WriteUInt16BigEndian(body[50..], LocalInboundStreams);
        BinaryPrimitives.WriteUInt32BigEndian(body[52..], 0);
        _ = HMACSHA256.HashData(key, body, destination.Slice(BodyLength, MacLength));
    }

    /// <summary>Checks the signature and reads the cookie; false for a cookie of another length, version or signature.</summary>
    public static bool TryRead(ReadOnlySpan<byte> cookie, ReadOnlySpan<byte> key, out SctpStateCookie result)
    {
        result = default;
        if (cookie.Length != Length || cookie[0] != Version)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[MacLength];
        _ = HMACSHA256.HashData(key, cookie[..BodyLength], mac);
        if (!CryptographicOperations.FixedTimeEquals(mac, cookie.Slice(BodyLength, MacLength)))
        {
            return false;
        }

        result = new SctpStateCookie
        {
            PeerSupportsForwardTsn = (cookie[1] & 1) != 0,
            PeerSupportsReconfig = (cookie[1] & 2) != 0,
            CreatedAtMs = BinaryPrimitives.ReadInt64BigEndian(cookie[4..]),
            LifespanMs = BinaryPrimitives.ReadUInt32BigEndian(cookie[12..]),
            LocalTag = BinaryPrimitives.ReadUInt32BigEndian(cookie[16..]),
            PeerTag = BinaryPrimitives.ReadUInt32BigEndian(cookie[20..]),
            LocalInitialTsn = BinaryPrimitives.ReadUInt32BigEndian(cookie[24..]),
            PeerInitialTsn = BinaryPrimitives.ReadUInt32BigEndian(cookie[28..]),
            PeerReceiverWindow = BinaryPrimitives.ReadUInt32BigEndian(cookie[32..]),
            PeerOutboundStreams = BinaryPrimitives.ReadUInt16BigEndian(cookie[36..]),
            PeerInboundStreams = BinaryPrimitives.ReadUInt16BigEndian(cookie[38..]),
            LocalTieTag = BinaryPrimitives.ReadUInt32BigEndian(cookie[40..]),
            PeerTieTag = BinaryPrimitives.ReadUInt32BigEndian(cookie[44..]),
            LocalOutboundStreams = BinaryPrimitives.ReadUInt16BigEndian(cookie[48..]),
            LocalInboundStreams = BinaryPrimitives.ReadUInt16BigEndian(cookie[50..])
        };
        return true;
    }
}
