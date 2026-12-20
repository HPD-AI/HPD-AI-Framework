#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// What a negotiation says about the RTX streams of a transport's receivers (design section 3.6): the RTX SSRCs the description pairs with
/// media SSRCs (<c>a=ssrc-group:FID</c>, RFC 5576 section 4.2), and the RTX payload types of the sections. Immutable: <see cref="RtpTransport.Apply"/>
/// builds it and swaps it in, and the receive path reads it with a volatile read, so the unwrap that precedes the demultiplexer takes no lock
/// (code review D-02).
/// </summary>
internal sealed class RtpRtxMap
{
    /// <summary>The map of a transport with no RTX negotiated.</summary>
    public static readonly RtpRtxMap Empty = new([], new PayloadEntry[128]);

    private readonly Dictionary<uint, SourceEntry> bySsrc;
    private readonly PayloadEntry[] byPayloadType;

    private RtpRtxMap(Dictionary<uint, SourceEntry> bySsrc, PayloadEntry[] byPayloadType)
    {
        this.bySsrc = bySsrc;
        this.byPayloadType = byPayloadType;
    }

    /// <summary>Gets the number of RTX SSRCs the description pairs.</summary>
    public int SourceCount => bySsrc.Count;

    /// <summary>Builds the map from the sources each receiver's description names and the RTX formats each receiver takes.</summary>
    /// <param name="described">Each receiver with the sources its description lists.</param>
    /// <param name="receivers">Every receiver of the transport.</param>
    public static RtpRtxMap Create(IEnumerable<KeyValuePair<RtpReceiver, RtpRemoteSource[]>> described, IReadOnlyList<RtpReceiver> receivers)
    {
        var bySsrc = new Dictionary<uint, SourceEntry>();
        foreach ((RtpReceiver receiver, RtpRemoteSource[] sources) in described)
        {
            foreach (RtpRemoteSource source in sources)
            {
                if (source.RtxSsrc is { } rtx)
                {
                    bySsrc[rtx] = new SourceEntry(source.Ssrc, receiver);
                }
            }
        }

        var byPayloadType = new PayloadEntry[128];
        foreach (RtpReceiver receiver in receivers)
        {
            foreach (RtpCodecParameters codec in receiver.NegotiatedCodecs)
            {
                if (!codec.IsRtx || !codec.TryGetRtxParameters(out byte apt, out _))
                {
                    continue;
                }

                ref PayloadEntry entry = ref byPayloadType[codec.PayloadType & 0x7F];
                if (entry.Present && !ReferenceEquals(entry.Receiver, receiver))
                {
                    // RFC 9143 section 9.2: a payload type that more than one section takes cannot say which section a stream belongs to.
                    entry = new PayloadEntry(true, null, apt);
                }
                else
                {
                    entry = new PayloadEntry(true, receiver, apt);
                }
            }
        }

        return bySsrc.Count == 0 && !Array.Exists(byPayloadType, static entry => entry.Present)
            ? Empty
            : new RtpRtxMap(bySsrc, byPayloadType);
    }

    /// <summary>Whether <paramref name="ssrc"/> is an RTX SSRC the description paired with a media SSRC.</summary>
    public bool IsRtxSsrc(uint ssrc) => bySsrc.Count > 0 && bySsrc.ContainsKey(ssrc);

    /// <summary>Gets the media SSRC and receiver the description pairs with an RTX SSRC.</summary>
    public bool TryGetSource(uint rtxSsrc, out uint mediaSsrc, out RtpReceiver receiver)
    {
        if (bySsrc.Count > 0 && bySsrc.TryGetValue(rtxSsrc, out SourceEntry entry))
        {
            mediaSsrc = entry.MediaSsrc;
            receiver = entry.Receiver;
            return true;
        }

        mediaSsrc = 0;
        receiver = null!;
        return false;
    }

    /// <summary>Gets the RTX SSRC the description pairs with a media SSRC, or 0.</summary>
    public uint RtxSsrcOf(uint mediaSsrc)
    {
        if (bySsrc.Count == 0)
        {
            return 0;
        }

        foreach ((uint rtx, SourceEntry entry) in bySsrc)
        {
            if (entry.MediaSsrc == mediaSsrc)
            {
                return rtx;
            }
        }

        return 0;
    }

    /// <summary>
    /// Gets the section that owns an RTX payload type and the payload type its <c>apt</c> names.
    /// </summary>
    /// <param name="payloadType">The payload type.</param>
    /// <param name="owner">The one section that takes it, or null when more than one does.</param>
    /// <param name="associatedPayloadType">The <c>apt</c>.</param>
    /// <returns>False when the payload type is no RTX format.</returns>
    public bool TryGetPayloadType(byte payloadType, out RtpReceiver? owner, out byte associatedPayloadType)
    {
        PayloadEntry entry = byPayloadType[payloadType & 0x7F];
        owner = entry.Receiver;
        associatedPayloadType = entry.AssociatedPayloadType;
        return entry.Present;
    }

    private readonly record struct SourceEntry(uint MediaSsrc, RtpReceiver Receiver);

    private readonly record struct PayloadEntry(bool Present, RtpReceiver? Receiver, byte AssociatedPayloadType);
}
