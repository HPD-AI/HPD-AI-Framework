#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.RtpTransport;

/// <summary>
/// The header extensions the transport knows: one row per <see cref="RtpHeaderExtensionKind"/>, with its URI and the data
/// length it accepts. This is the only place a URI is compared with a string; everything else works on kinds.
/// </summary>
internal static class RtpHeaderExtensionRegistry
{
    /// <summary>The number of kinds.</summary>
    public const int KindCount = 10;

    /// <summary>The longest element data the one- and two-byte forms carry (RFC 8285 section 4.3: a length byte).</summary>
    public const int MaxElementLength = 255;

    private static readonly string[] Uris =
    [
        RtpHeaderExtension.AudioLevelUri,
        RtpHeaderExtension.MidUri,
        RtpHeaderExtension.TransportSequenceNumberUri,
        RtpHeaderExtension.TransportSequenceNumberV2Uri,
        RtpHeaderExtension.AbsoluteSendTimeUri,
        RtpHeaderExtension.RidUri,
        RtpHeaderExtension.RepairedRidUri,
        RtpHeaderExtension.VideoOrientationUri,
        RtpHeaderExtension.PlayoutDelayUri,
        RtpHeaderExtension.DependencyDescriptorUri
    ];

    /// <summary>Resolves a URI to its kind (ordinal comparison); false for an extension the transport does not know.</summary>
    public static bool TryGetKind(string uri, out RtpHeaderExtensionKind kind)
    {
        for (int i = 0; i < Uris.Length; i++)
        {
            if (string.Equals(Uris[i], uri, StringComparison.Ordinal))
            {
                kind = (RtpHeaderExtensionKind)i;
                return true;
            }
        }

        kind = default;
        return false;
    }

    /// <summary>Gets the URI of a kind.</summary>
    public static string UriOf(RtpHeaderExtensionKind kind) => Uris[(int)kind];

    /// <summary>
    /// Whether a sender of <paramref name="media"/> can write the kind: the audio level belongs to audio, orientation and playout delay to video. A packet
    /// reserves room only for what its sender can write.
    /// </summary>
    public static bool Writes(RtpMediaKind media, RtpHeaderExtensionKind kind) => kind switch
    {
        RtpHeaderExtensionKind.AudioLevel => media == RtpMediaKind.Audio,
        RtpHeaderExtensionKind.VideoOrientation or RtpHeaderExtensionKind.PlayoutDelay or RtpHeaderExtensionKind.DependencyDescriptor =>
            media == RtpMediaKind.Video,
        _ => true
    };

    /// <summary>The most data bytes a kind writes: the fixed sizes, or <paramref name="variableLength"/> for the identifier kinds.</summary>
    public static int WrittenLength(RtpHeaderExtensionKind kind, int variableLength) => kind switch
    {
        RtpHeaderExtensionKind.AudioLevel => 1,
        RtpHeaderExtensionKind.TransportSequenceNumber => 2,
        RtpHeaderExtensionKind.TransportSequenceNumberV2 => 4,
        RtpHeaderExtensionKind.AbsoluteSendTime => 3,
        RtpHeaderExtensionKind.VideoOrientation => 1,
        RtpHeaderExtensionKind.PlayoutDelay => 3,

        // What every packet of a frame carries. The one that brings a structure is longer, and its payload as much shorter.
        RtpHeaderExtensionKind.DependencyDescriptor => 3,
        _ => variableLength
    };
}

/// <summary>
/// The negotiated header extensions of a transport, resolved for the egress writer and the receive reader: one identifier
/// space (RFC 8285 section 6, RFC 9143 section 12), as an immutable <c>kind -&gt; (identifier, direction)</c> table.
/// </summary>
/// <remarks>
/// <para>
/// The direction comes from the extmap direction qualifier: <see cref="CanSend"/> and <see cref="CanReceive"/> per kind.
/// An extension the transport does not know is held in <see cref="Entries"/> and never written or read (RFC 8834 section 4.1).
/// </para>
/// <para>
/// When the draft-01 and the <c>transport-wide-cc-02</c> sequence numbers are both negotiated, the transport uses draft-01
/// and ignores -02 (design decision R12); -02 stays in <see cref="Entries"/>. Immutable; the transport swaps whole instances.
/// </para>
/// </remarks>
internal sealed class RtpHeaderExtensionMap
{
    public static readonly RtpHeaderExtensionMap Empty = new([], allowMixed: false);

    private readonly System.Collections.ObjectModel.ReadOnlyCollection<RtpHeaderExtension> entries;
    private readonly int[] sendIds = new int[RtpHeaderExtensionRegistry.KindCount];
    private readonly int[] receiveIds = new int[RtpHeaderExtensionRegistry.KindCount];
    private readonly sbyte[] kindByReceiveId = new sbyte[256];

    public RtpHeaderExtensionMap(RtpHeaderExtension[] entries, bool allowMixed)
    {
        this.entries = Array.AsReadOnly(entries);
        AllowMixed = allowMixed;
        Array.Fill(kindByReceiveId, (sbyte)-1);
        bool hasDraft01 = false;
        bool hasV2 = false;
        foreach (RtpHeaderExtension entry in entries)
        {
            hasDraft01 |= entry.Kind == RtpHeaderExtensionKind.TransportSequenceNumber;
            hasV2 |= entry.Kind == RtpHeaderExtensionKind.TransportSequenceNumberV2;
        }

        TransportSequenceKind = hasDraft01 ? RtpHeaderExtensionKind.TransportSequenceNumber : hasV2 ? RtpHeaderExtensionKind.TransportSequenceNumberV2 : null;

        foreach (RtpHeaderExtension entry in entries)
        {
            if (entry.Kind is not { } kind || (kind == RtpHeaderExtensionKind.TransportSequenceNumberV2 && hasDraft01))
            {
                continue;
            }

            int index = (int)kind;
            sendIds[index] = entry.CanSend ? entry.Id : 0;
            receiveIds[index] = entry.CanReceive ? entry.Id : 0;
            if (entry.CanReceive)
            {
                kindByReceiveId[entry.Id] = (sbyte)kind;
            }
        }
    }

    /// <summary>Gets a value indicating whether <c>a=extmap-allow-mixed</c> was negotiated (RFC 8285 section 6).</summary>
    public bool AllowMixed { get; }

    /// <summary>Gets the negotiated entries, for <see cref="RtpSendParameters.HeaderExtensions"/>.</summary>
    public IReadOnlyList<RtpHeaderExtension> Entries => entries;

    /// <summary>Gets the identifier a kind is written with, or 0 when it is not negotiated for sending.</summary>
    public int SendId(RtpHeaderExtensionKind kind) => sendIds[(int)kind];

    /// <summary>Gets the identifier a kind is read with, or 0 when it is not negotiated for receiving.</summary>
    public int ReceiveId(RtpHeaderExtensionKind kind) => receiveIds[(int)kind];

    /// <summary>Gets a value indicating whether the transport writes the kind.</summary>
    public bool CanSend(RtpHeaderExtensionKind kind) => sendIds[(int)kind] != 0;

    /// <summary>Gets a value indicating whether the transport reads the kind.</summary>
    public bool CanReceive(RtpHeaderExtensionKind kind) => receiveIds[(int)kind] != 0;

    /// <summary>
    /// Gets the transport-wide sequence number kind in use: draft-01 when it is negotiated, else <c>transport-wide-cc-02</c>,
    /// else null. It is the kind whose direction decides whether the transport sends or reads the sequence number.
    /// </summary>
    public RtpHeaderExtensionKind? TransportSequenceKind { get; }

    /// <summary>
    /// Gets a value indicating whether a packet written with this map still reads the same under <paramref name="current"/>: every
    /// kind this map writes has the same identifier there. The peer parses with the current negotiation, so a moved or dropped
    /// identifier could name another kind (RFC 8285 section 6). Kinds only <paramref name="current"/> adds cannot clash, because
    /// identifiers are unique.
    /// </summary>
    public bool ReadsTheSameUnder(RtpHeaderExtensionMap current)
    {
        if (ReferenceEquals(this, current))
        {
            return true;
        }

        for (int i = 0; i < sendIds.Length; i++)
        {
            if (sendIds[i] != 0 && sendIds[i] != current.sendIds[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Gets the kind a received element identifier names, or -1 (an identifier the transport does not read).</summary>
    internal int KindOfReceiveId(int id) => (uint)id < (uint)kindByReceiveId.Length ? kindByReceiveId[id] : -1;

    /// <summary>
    /// Validates and resolves negotiated extensions: identifiers are 1-255 and unique, URIs are unique (one identifier
    /// space, RFC 8285 section 6 and RFC 9143 section 12).
    /// </summary>
    public static RtpHeaderExtensionMap Create(IReadOnlyList<RtpHeaderExtension> extensions, bool allowMixed)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        var copy = new RtpHeaderExtension[extensions.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            RtpHeaderExtension extension = extensions[i] ?? throw new ArgumentException("A header extension is null.", nameof(extensions));
            if (extension.Id is < 1 or > 255)
            {
                throw new ArgumentOutOfRangeException(nameof(extensions), extension.Id, "A header extension identifier must be 1 to 255 (RFC 8285 sections 4.2 and 4.3).");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(extension.Uri, nameof(extensions));
            if (!Enum.IsDefined(extension.Direction))
            {
                throw new ArgumentOutOfRangeException(nameof(extensions), extension.Direction, "The header extension direction is not defined.");
            }

            for (int j = 0; j < i; j++)
            {
                if (copy[j].Id == extension.Id)
                {
                    throw new ArgumentException($"The header extension identifier {extension.Id} is used twice.", nameof(extensions));
                }

                if (string.Equals(copy[j].Uri, extension.Uri, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"The header extension '{extension.Uri}' is listed twice.", nameof(extensions));
                }
            }

            copy[i] = extension;
        }

        return new RtpHeaderExtensionMap(copy, allowMixed);
    }

    /// <summary>
    /// Gets the most bytes the extension block of one packet can need, summed over every kind a sender of <paramref name="media"/> may write: the
    /// four-byte block header, the elements, and padding to a word boundary.
    /// </summary>
    /// <param name="media">The sender's kind.</param>
    /// <param name="midLength">The length of the sender's media identifier (UTF-8), or 0.</param>
    /// <param name="ridLength">The length of the sender's RTP stream identifier (ASCII), or 0. It also bounds the repaired stream identifier.</param>
    /// <remarks>
    /// The block uses the one-byte form when every element fits it. An element that needs the two-byte form (identifier above
    /// 14, or a length of 0 or above 16) is left out without <c>extmap-allow-mixed</c> (RFC 8285 section 6), and moves the whole
    /// packet to the two-byte form with it (section 4.1.2). The result is the larger of the two forms.
    /// </remarks>
    public int MaximumBlockBytes(RtpMediaKind media, int midLength, int ridLength = 0)
    {
        int oneByte = 0;
        int twoByte = 0;
        bool any = false;
        for (int index = 0; index < RtpHeaderExtensionRegistry.KindCount; index++)
        {
            var kind = (RtpHeaderExtensionKind)index;
            int id = sendIds[index];
            int length = RtpHeaderExtensionRegistry.WrittenLength(kind, kind == RtpHeaderExtensionKind.Mid ? midLength : ridLength);
            if (id == 0 || !RtpHeaderExtensionRegistry.Writes(media, kind) || length <= 0 || length > RtpHeaderExtensionRegistry.MaxElementLength)
            {
                continue;
            }

            any = true;
            bool fits = id <= 14 && length <= 16;
            if (fits)
            {
                oneByte += 1 + length;
            }

            if (fits || AllowMixed)
            {
                twoByte += 2 + length;
            }
        }

        if (!any)
        {
            return 0;
        }

        int worst = AllowMixed ? Math.Max(oneByte, twoByte) : oneByte;
        return worst == 0 ? 0 : 4 + ((worst + 3) & ~3);
    }
}

/// <summary>
/// The values that describe the moment of sending, which the egress loop writes after the pacer releases a packet and
/// before SRTP (design 3.1): the transport sequence number, the absolute send time, and the stream identifiers. A sender
/// cannot set them. A resend on the media SSRC carries the values the original carried.
/// </summary>
internal readonly struct RtpTransportValues
{
    /// <summary>Gets a value indicating whether <see cref="TransportSequence"/> is set.</summary>
    public bool HasTransportSequence { get; init; }

    /// <summary>Gets the 16-bit transport-wide sequence number.</summary>
    public ushort TransportSequence { get; init; }

    /// <summary>
    /// Gets the feedback request of the <c>transport-wide-cc-02</c> extension: how many packets of history the feedback covers, 1
    /// to 32767, or 0 for none (the two-byte form). draft-01 has no request.
    /// </summary>
    public ushort FeedbackRequestCount { get; init; }

    /// <summary>Gets a value indicating whether the requested feedback carries timing information (the T bit).</summary>
    public bool FeedbackRequestWithTiming { get; init; }

    /// <summary>Gets a value indicating whether <see cref="AbsoluteSendTime"/> is set.</summary>
    public bool HasAbsoluteSendTime { get; init; }

    /// <summary>Gets the 24-bit absolute send time, 6.18 fixed point seconds.</summary>
    public uint AbsoluteSendTime { get; init; }

    /// <summary>Gets the media identifier bytes, or null.</summary>
    public byte[]? Mid { get; init; }

    /// <summary>Gets the RTP stream identifier bytes (ASCII), or null.</summary>
    public byte[]? Rid { get; init; }

    /// <summary>Gets the repaired RTP stream identifier bytes (ASCII), or null.</summary>
    public byte[]? RepairedRid { get; init; }
}

/// <summary>
/// What the reader found in one packet's extension block, in one pass. Spans point into the packet, so the value lives
/// only as long as the packet buffer.
/// </summary>
internal ref struct RtpReceivedExtensions
{
    /// <summary>The audio level, or <see cref="RtpAudioLevel.None"/>.</summary>
    public RtpAudioLevel AudioLevel;

    /// <summary>The media identifier, or empty.</summary>
    public ReadOnlySpan<byte> Mid;

    /// <summary>The RTP stream identifier, or empty.</summary>
    public ReadOnlySpan<byte> Rid;

    /// <summary>The repaired RTP stream identifier, or empty.</summary>
    public ReadOnlySpan<byte> RepairedRid;

    /// <summary>Whether <see cref="TransportSequence"/> was read (draft-01 or -02, whichever the map uses).</summary>
    public bool HasTransportSequence;

    /// <summary>The transport-wide sequence number.</summary>
    public ushort TransportSequence;

    /// <summary>The <c>transport-wide-cc-02</c> feedback request count, or 0 (absent, or the two-byte form).</summary>
    public ushort FeedbackRequestCount;

    /// <summary>Whether the <c>transport-wide-cc-02</c> request asked for timing information.</summary>
    public bool FeedbackRequestWithTiming;

    /// <summary>The video orientation, or null.</summary>
    public RtpVideoOrientation? VideoOrientation;

    /// <summary>The playout delay, or null (absent, or one whose minimum is above its maximum).</summary>
    public RtpPlayoutDelay? PlayoutDelay;

    /// <summary>Whether <see cref="AbsoluteSendTime"/> was read.</summary>
    public bool HasAbsoluteSendTime;

    /// <summary>The 24-bit absolute send time.</summary>
    public uint AbsoluteSendTime;

    /// <summary>The dependency descriptor, unread, or empty.</summary>
    public ReadOnlySpan<byte> DependencyDescriptor;
}

/// <summary>Writes RTP header extension elements for the egress path (RFC 8285).</summary>
internal static class RtpHeaderExtensionWriter
{
    private const int FixedHeaderLength = 12;
    private const ushort OneByteProfile = 0xBEDE;
    private const ushort TwoByteProfile = 0x1000;

    // Where each fixed-size kind's data sits in the writer's small stack buffer.
    private const int LevelOffset = 0;
    private const int SequenceOffset = 1;
    private const int SequenceV2Offset = 3;
    private const int SendTimeOffset = 7;
    private const int OrientationOffset = 10;
    private const int PlayoutDelayOffset = 11;
    private const int SmallBufferLength = 14;

    /// <summary>
    /// Copies a plaintext RTP packet that carries no header extension (<paramref name="packet"/>: header and payload) to
    /// <paramref name="destination"/> with the negotiated extensions it has values for.
    /// </summary>
    /// <remarks>
    /// The one-byte form is used when every element fits it, as RFC 8285 section 4.1.2 asks ("Transmitters SHOULD NOT use
    /// the two-byte header form when all extensions are small enough for the one-byte header form"). When an element needs
    /// the two-byte form (an identifier above 14, or a length of 0 or above 16), the whole packet uses it if
    /// <c>extmap-allow-mixed</c> was negotiated; otherwise the element is left out and counted in <paramref name="omitted"/>
    /// (RFC 8285 section 6: without it, a stream carries one form only, and the one-byte form must be supported). The block
    /// holds at most one element per kind, in the order of <see cref="RtpHeaderExtensionKind"/>; the output is a function of
    /// the arguments alone, so the same arguments give the same bytes.
    /// </remarks>
    /// <param name="map">The negotiated extensions.</param>
    /// <param name="packet">The RTP packet without extension, with no CSRCs.</param>
    /// <param name="values">The sender's extension values.</param>
    /// <param name="transport">The transport's extension values.</param>
    /// <param name="destination">Where the packet is written.</param>
    /// <param name="written">The bytes written.</param>
    /// <param name="omitted">The elements left out because they did not fit.</param>
    public static bool TryWrite(
        RtpHeaderExtensionMap map,
        ReadOnlySpan<byte> packet,
        in RtpExtensionValues values,
        in RtpTransportValues transport,
        Span<byte> destination,
        out int written,
        out int omitted)
    {
        written = 0;
        omitted = 0;
        if (packet.Length < FixedHeaderLength || (packet[0] & 0x1F) != 0)
        {
            // The sender writes headers without CSRCs or extensions; a packet that already has either is not ours to rewrite.
            return false;
        }

        Span<byte> small = stackalloc byte[SmallBufferLength];
        Span<Element> elements = stackalloc Element[RtpHeaderExtensionRegistry.KindCount];
        int count = 0;
        for (int index = 0; index < RtpHeaderExtensionRegistry.KindCount; index++)
        {
            var kind = (RtpHeaderExtensionKind)index;
            int id = map.SendId(kind);
            if (id == 0)
            {
                continue;
            }

            int length = Prepare(kind, values, transport, small);
            if (length == 0)
            {
                continue;
            }

            if (length > RtpHeaderExtensionRegistry.MaxElementLength)
            {
                omitted++;
                continue;
            }

            elements[count++] = new Element(kind, id, length);
        }

        bool needsTwoByte = false;
        for (int i = 0; i < count; i++)
        {
            if (!elements[i].FitsOneByte)
            {
                needsTwoByte = true;
            }
        }

        if (needsTwoByte && !map.AllowMixed)
        {
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                if (elements[i].FitsOneByte)
                {
                    elements[kept++] = elements[i];
                }
                else
                {
                    omitted++;
                }
            }

            count = kept;
            needsTwoByte = false;
        }

        if (count == 0)
        {
            if (destination.Length < packet.Length)
            {
                return false;
            }

            packet.CopyTo(destination);
            written = packet.Length;
            return true;
        }

        int elementBytes = 0;
        for (int i = 0; i < count; i++)
        {
            elementBytes += (needsTwoByte ? 2 : 1) + elements[i].Length;
        }

        int padded = (elementBytes + 3) & ~3;
        int total = packet.Length + 4 + padded;
        if (destination.Length < total || padded / 4 > ushort.MaxValue)
        {
            return false;
        }

        packet[..FixedHeaderLength].CopyTo(destination);
        destination[0] |= 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(FixedHeaderLength, 2), needsTwoByte ? TwoByteProfile : OneByteProfile);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(FixedHeaderLength + 2, 2), (ushort)(padded / 4));
        int cursor = FixedHeaderLength + 4;
        for (int i = 0; i < count; i++)
        {
            Element element = elements[i];
            if (needsTwoByte)
            {
                destination[cursor++] = (byte)element.Id;
                destination[cursor++] = (byte)element.Length;
            }
            else
            {
                destination[cursor++] = (byte)((element.Id << 4) | (element.Length - 1));
            }

            if (element.Kind == RtpHeaderExtensionKind.DependencyDescriptor)
            {
                values.DependencyDescriptor.CopyTo(destination[cursor..]);
            }
            else
            {
                DataOf(element.Kind, small, transport).CopyTo(destination[cursor..]);
            }

            cursor += element.Length;
        }

        destination[cursor..(FixedHeaderLength + 4 + padded)].Clear();
        packet[FixedHeaderLength..].CopyTo(destination[(FixedHeaderLength + 4 + padded)..]);
        written = total;
        return true;
    }

    /// <summary>
    /// Fills the small buffer with the data of a fixed-size kind and returns the element's length, or 0 when the packet has no
    /// value for the kind.
    /// </summary>
    private static int Prepare(RtpHeaderExtensionKind kind, in RtpExtensionValues values, in RtpTransportValues transport, Span<byte> small)
    {
        switch (kind)
        {
            case RtpHeaderExtensionKind.AudioLevel:
                if (!values.AudioLevel.HasValue)
                {
                    return 0;
                }

                small[LevelOffset] = values.AudioLevel.ToExtensionByte();
                return 1;
            case RtpHeaderExtensionKind.Mid:
                return transport.Mid?.Length ?? 0;
            case RtpHeaderExtensionKind.TransportSequenceNumber:
                if (!transport.HasTransportSequence)
                {
                    return 0;
                }

                BinaryPrimitives.WriteUInt16BigEndian(small.Slice(SequenceOffset, 2), transport.TransportSequence);
                return 2;
            case RtpHeaderExtensionKind.TransportSequenceNumberV2:
                if (!transport.HasTransportSequence)
                {
                    return 0;
                }

                BinaryPrimitives.WriteUInt16BigEndian(small.Slice(SequenceV2Offset, 2), transport.TransportSequence);
                if (transport.FeedbackRequestCount is > 0 and <= 0x7FFF)
                {
                    // The request: the T bit and a 15-bit packet count (the transport-wide-cc-02 layout).
                    ushort request = (ushort)((transport.FeedbackRequestWithTiming ? 0x8000 : 0) | transport.FeedbackRequestCount);
                    BinaryPrimitives.WriteUInt16BigEndian(small.Slice(SequenceV2Offset + 2, 2), request);
                    return 4;
                }

                return 2;
            case RtpHeaderExtensionKind.AbsoluteSendTime:
                if (!transport.HasAbsoluteSendTime)
                {
                    return 0;
                }

                small[SendTimeOffset] = (byte)(transport.AbsoluteSendTime >> 16);
                small[SendTimeOffset + 1] = (byte)(transport.AbsoluteSendTime >> 8);
                small[SendTimeOffset + 2] = (byte)transport.AbsoluteSendTime;
                return 3;
            case RtpHeaderExtensionKind.VideoOrientation:
                if (values.VideoOrientation is not { } orientation)
                {
                    return 0;
                }

                small[OrientationOffset] = orientation.ToExtensionByte();
                return 1;
            case RtpHeaderExtensionKind.PlayoutDelay:
                if (values.PlayoutDelay is not { } delay)
                {
                    return 0;
                }

                int min = (int)(delay.Min.TotalMilliseconds / 10);
                int max = (int)(delay.Max.TotalMilliseconds / 10);
                small[PlayoutDelayOffset] = (byte)(min >> 4);
                small[PlayoutDelayOffset + 1] = (byte)((min << 4) | (max >> 8));
                small[PlayoutDelayOffset + 2] = (byte)max;
                return 3;
            case RtpHeaderExtensionKind.Rid:
                return transport.Rid?.Length ?? 0;
            case RtpHeaderExtensionKind.RepairedRid:
                return transport.RepairedRid?.Length ?? 0;
            case RtpHeaderExtensionKind.DependencyDescriptor:
                return values.DependencyDescriptor.Length;
            default:
                return 0;
        }
    }

    private static ReadOnlySpan<byte> DataOf(RtpHeaderExtensionKind kind, ReadOnlySpan<byte> small, in RtpTransportValues transport) => kind switch
    {
        RtpHeaderExtensionKind.AudioLevel => small.Slice(LevelOffset, 1),
        RtpHeaderExtensionKind.Mid => transport.Mid,
        RtpHeaderExtensionKind.TransportSequenceNumber => small.Slice(SequenceOffset, 2),
        RtpHeaderExtensionKind.TransportSequenceNumberV2 => small.Slice(SequenceV2Offset, transport.FeedbackRequestCount is > 0 and <= 0x7FFF ? 4 : 2),
        RtpHeaderExtensionKind.AbsoluteSendTime => small.Slice(SendTimeOffset, 3),
        RtpHeaderExtensionKind.VideoOrientation => small.Slice(OrientationOffset, 1),
        RtpHeaderExtensionKind.PlayoutDelay => small.Slice(PlayoutDelayOffset, 3),
        RtpHeaderExtensionKind.Rid => transport.Rid,
        RtpHeaderExtensionKind.RepairedRid => transport.RepairedRid,
        _ => default
    };

    private readonly record struct Element(RtpHeaderExtensionKind Kind, int Id, int Length)
    {
        public bool FitsOneByte => Id is >= 1 and <= 14 && Length is >= 1 and <= 16;
    }
}

/// <summary>Reads RTP header extension elements without allocating (RFC 8285 sections 4.1.2 to 4.3).</summary>
internal static class RtpHeaderExtensionReader
{
    /// <summary>The "defined by profile" value of the one-byte form (RFC 8285 section 4.2).</summary>
    public const ushort OneByteProfile = 0xBEDE;

    /// <summary>The "defined by profile" value of the two-byte form with the application bits cleared (RFC 8285 section 4.3).</summary>
    public const ushort TwoByteProfile = 0x1000;

    /// <summary>The mask that clears the application bits of the two-byte profile.</summary>
    public const ushort TwoByteProfileMask = 0xFFF0;

    /// <summary>Reads every extension the map receives from the packet's extension block, in one pass.</summary>
    public static RtpReceivedExtensions Read(RtpHeaderExtensionMap map, ReadOnlySpan<byte> packet, in RtpWireView view)
    {
        return view.ExtensionLength > 0
            ? Read(map, view.ExtensionProfile, packet.Slice(view.ExtensionOffset, view.ExtensionLength))
            : default;
    }

    /// <summary>
    /// Reads every extension the map receives from an extension block, in one pass.
    /// </summary>
    /// <remarks>
    /// Padding bytes are skipped. Parsing stops, keeping the elements before the stopping point (RFC 8285 section 4.1.2),
    /// at an element with identifier 0 and a length field above 0, at identifier 15 in the one-byte form (section 4.2),
    /// and at an element that runs past the block. Elements with identifiers the map does not read are ignored
    /// (RFC 8834 section 4.1: unknown header extensions are ignored). When an identifier repeats, its first element counts. An
    /// element whose length the kind does not allow is ignored.
    /// </remarks>
    /// <param name="map">The negotiated extensions.</param>
    /// <param name="profile">The "defined by profile" field.</param>
    /// <param name="block">The extension block, without its four-byte header.</param>
    public static RtpReceivedExtensions Read(RtpHeaderExtensionMap map, ushort profile, ReadOnlySpan<byte> block)
    {
        var result = default(RtpReceivedExtensions);
        bool oneByte = profile == OneByteProfile;
        if (block.IsEmpty || (!oneByte && (profile & TwoByteProfileMask) != TwoByteProfile))
        {
            return result;
        }

        int seen = 0;
        while (!block.IsEmpty)
        {
            int id;
            int length;
            if (oneByte)
            {
                byte descriptor = block[0];
                block = block[1..];
                if (descriptor == 0)
                {
                    continue;
                }

                id = descriptor >> 4;
                if (id is 0 or 15)
                {
                    // ID 0 with a length above 0, and the reserved ID 15: processing of the whole extension terminates.
                    return result;
                }

                length = (descriptor & 0x0F) + 1;
            }
            else
            {
                id = block[0];
                if (id == 0)
                {
                    block = block[1..];
                    continue;
                }

                if (block.Length < 2)
                {
                    return result;
                }

                length = block[1];
                block = block[2..];
            }

            if (block.Length < length)
            {
                return result;
            }

            ReadOnlySpan<byte> data = block[..length];
            block = block[length..];
            int kind = map.KindOfReceiveId(id);
            if (kind < 0 || (seen & (1 << kind)) != 0)
            {
                continue;
            }

            if (Store((RtpHeaderExtensionKind)kind, data, ref result))
            {
                seen |= 1 << kind;
            }
        }

        return result;
    }

    private static bool Store(RtpHeaderExtensionKind kind, ReadOnlySpan<byte> data, ref RtpReceivedExtensions result)
    {
        switch (kind)
        {
            case RtpHeaderExtensionKind.AudioLevel:
                if (data.Length < 1)
                {
                    return false;
                }

                result.AudioLevel = RtpAudioLevel.FromExtensionByte(data[0]);
                return true;
            case RtpHeaderExtensionKind.Mid:
                result.Mid = data;
                return data.Length > 0;
            case RtpHeaderExtensionKind.TransportSequenceNumber:
                if (data.Length != 2)
                {
                    return false;
                }

                result.HasTransportSequence = true;
                result.TransportSequence = BinaryPrimitives.ReadUInt16BigEndian(data);
                return true;
            case RtpHeaderExtensionKind.TransportSequenceNumberV2:
                if (data.Length is not (2 or 4))
                {
                    return false;
                }

                result.HasTransportSequence = true;
                result.TransportSequence = BinaryPrimitives.ReadUInt16BigEndian(data);
                if (data.Length == 4)
                {
                    ushort request = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
                    result.FeedbackRequestCount = (ushort)(request & 0x7FFF);
                    result.FeedbackRequestWithTiming = (request & 0x8000) != 0;
                }

                return true;
            case RtpHeaderExtensionKind.AbsoluteSendTime:
                if (data.Length != 3)
                {
                    return false;
                }

                result.HasAbsoluteSendTime = true;
                result.AbsoluteSendTime = ((uint)data[0] << 16) | ((uint)data[1] << 8) | data[2];
                return true;
            case RtpHeaderExtensionKind.VideoOrientation:
                if (data.Length != 1)
                {
                    return false;
                }

                result.VideoOrientation = RtpVideoOrientation.FromExtensionByte(data[0]);
                return true;
            case RtpHeaderExtensionKind.PlayoutDelay:
                if (data.Length != 3)
                {
                    return false;
                }

                int min = (data[0] << 4) | (data[1] >> 4);
                int max = ((data[1] & 0x0F) << 8) | data[2];
                if (min <= max)
                {
                    result.PlayoutDelay = new RtpPlayoutDelay(TimeSpan.FromMilliseconds(min * 10), TimeSpan.FromMilliseconds(max * 10));
                }

                return true;
            case RtpHeaderExtensionKind.Rid:
                result.Rid = data;
                return data.Length > 0;
            case RtpHeaderExtensionKind.RepairedRid:
                result.RepairedRid = data;
                return data.Length > 0;
            case RtpHeaderExtensionKind.DependencyDescriptor:
                result.DependencyDescriptor = data;
                return data.Length > 0;
            default:
                return false;
        }
    }
}
