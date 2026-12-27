#nullable enable

using System.Globalization;

namespace HPD.Media.Sdp;

/// <summary>How an auxiliary format relates to the primary formats an answer chose (<see cref="ISdpFormatRules.Pair"/>).</summary>
public enum SdpPairing
{
    /// <summary>The auxiliary format goes with none of the chosen primaries and is not answered.</summary>
    Unpaired = 0,

    /// <summary>The auxiliary format goes with a chosen primary: by clock rate (telephone-event, comfort noise) or by <c>apt</c> (RTX).</summary>
    Paired = 1,

    /// <summary>
    /// The auxiliary format goes with no chosen primary but is worth answering when no other format of its encoding is
    /// <see cref="Paired"/>: the first one is kept, unless <see cref="SdpAnswerPolicy.RequireTelephoneEventClockMatch"/> is set.
    /// </summary>
    Fallback = 2
}

/// <summary>An offered format and the local format an answer matches it with.</summary>
public readonly struct SdpFormatMatch
{
    /// <summary>Initializes a new instance of the <see cref="SdpFormatMatch"/> struct.</summary>
    public SdpFormatMatch(SdpMediaFormat offered, SdpMediaFormat local)
    {
        Offered = offered;
        Local = local;
    }

    /// <summary>Gets the format as the offer lists it, with the offer's payload type.</summary>
    public SdpMediaFormat Offered { get; }

    /// <summary>Gets the local format.</summary>
    public SdpMediaFormat Local { get; }
}

/// <summary>
/// The rules of one encoding (or one family of auxiliary formats, such as RTX or telephone-event) that
/// <see cref="SdpMediaNegotiator"/> applies when it answers an offer. Implementations are stateless and thread-safe.
/// </summary>
public interface ISdpFormatRules
{
    /// <summary>
    /// Returns whether an offered format and a local format with the same encoding name denote the same format, so the
    /// answer can use it. The default rule compares the clock rate and the channel count (RFC 3264 section 6.1).
    /// </summary>
    bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local);

    /// <summary>
    /// Chooses the fmtp the answer writes for a matched pair. Returns false when the pair cannot be answered, for
    /// example a telephone-event pair whose event sets do not intersect. <paramref name="fmtp"/> is null for no fmtp line.
    /// </summary>
    bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp);

    /// <summary>
    /// Returns whether the format is auxiliary: it supports the primary formats and is never the format an answer needs
    /// (RTX, RED, FEC, comfort noise, telephone-event). An answer has at least one primary format.
    /// </summary>
    bool IsAuxiliary(in SdpMediaFormat format);

    /// <summary>
    /// Decides whether an offered auxiliary format goes with the primaries the answer chose: RTX through its <c>apt</c>
    /// (RFC 4588 section 8.1), telephone-event and comfort noise through the clock rate of a primary (RFC 4733, RFC 3389
    /// section 5). Called for auxiliary formats only, after every primary is chosen.
    /// </summary>
    /// <param name="offeredAuxiliary">The auxiliary format as offered.</param>
    /// <param name="localAuxiliary">The local format it matches.</param>
    /// <param name="primaries">The chosen primary formats.</param>
    SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries);

    /// <summary>
    /// Returns whether an answer that already holds <paramref name="answered"/> should leave out the auxiliary format
    /// <paramref name="candidate"/>: one telephone-event or comfort-noise format is answered per clock rate, one RTX per primary.
    /// </summary>
    bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered);

    /// <summary>
    /// Checks an offered format against the other formats of its section when the section is applied (RFC 9429 section
    /// 5.10). Returns false, with the reason, for a format that cannot be right, such as an RTX whose <c>apt</c> primary
    /// the section does not list.
    /// </summary>
    bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason);
}

/// <summary>
/// The rules of the formats a caller negotiates, keyed by encoding name (case-insensitive), with the static payload type
/// table of its media (RFC 3551 section 6). The caller supplies it because <c>HPD-Media.Sdp</c> references no codec
/// package. An encoding with no entry follows <see cref="SdpCodecFormatRules"/>. Instances are immutable; <c>With</c>
/// methods return a new one.
/// </summary>
public sealed class SdpFormatRules
{
    private readonly Dictionary<string, ISdpFormatRules> byName;
    private readonly SdpRtpMap[] staticPayloadTypes;

    private SdpFormatRules(Dictionary<string, ISdpFormatRules> byName, SdpRtpMap[] staticPayloadTypes)
    {
        this.byName = byName;
        this.staticPayloadTypes = staticPayloadTypes;
    }

    /// <summary>Gets rules with no entries and no static payload types: every encoding follows <see cref="SdpCodecFormatRules"/>.</summary>
    public static SdpFormatRules Empty { get; } = new(new Dictionary<string, ISdpFormatRules>(StringComparer.OrdinalIgnoreCase), []);

    /// <summary>
    /// Returns rules that also apply <paramref name="rules"/> to the encoding <paramref name="encodingName"/>. An entry the
    /// encoding already has is replaced; <see cref="With(SdpFormatRules)"/>, which merges two sets, refuses that instead.
    /// </summary>
    public SdpFormatRules With(string encodingName, ISdpFormatRules rules)
    {
        ArgumentException.ThrowIfNullOrEmpty(encodingName);
        ArgumentNullException.ThrowIfNull(rules);
        var copy = new Dictionary<string, ISdpFormatRules>(byName, StringComparer.OrdinalIgnoreCase)
        {
            [encodingName] = rules
        };
        return new SdpFormatRules(copy, staticPayloadTypes);
    }

    /// <summary>
    /// Returns the composition of these rules and <paramref name="other"/>, such as the audio and the video rules of one
    /// session. An encoding that both sets list must have the same <see cref="ISdpFormatRules"/> instance in both, as the
    /// shared <see cref="RtxSdpFormatRules.Instance"/> does. The static payload type tables are united.
    /// </summary>
    /// <param name="other">The rules to merge with these.</param>
    /// <exception cref="ArgumentException">
    /// The sets have different rules for an encoding, or bind a static payload type to different formats.
    /// </exception>
    public SdpFormatRules With(SdpFormatRules other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var copy = new Dictionary<string, ISdpFormatRules>(byName, StringComparer.OrdinalIgnoreCase);
        foreach ((string name, ISdpFormatRules rules) in other.byName)
        {
            if (copy.TryGetValue(name, out ISdpFormatRules? known) && !ReferenceEquals(known, rules))
            {
                throw new ArgumentException($"Both rule sets have rules for the encoding \"{name}\", and they are different.", nameof(other));
            }

            copy[name] = rules;
        }

        var maps = new List<SdpRtpMap>(staticPayloadTypes);
        foreach (SdpRtpMap map in other.staticPayloadTypes)
        {
            if (!TryGetStaticPayloadType(map.PayloadType, out SdpRtpMap known))
            {
                maps.Add(map);
            }
            else if (!SdpFormatText.SameEncoding(known, map))
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Both rule sets bind the static payload type {map.PayloadType}, to {known.EncodingName} and to {map.EncodingName}."),
                    nameof(other));
            }
        }

        return new SdpFormatRules(copy, [.. maps]);
    }

    /// <summary>
    /// Returns rules whose static payload type table is <paramref name="maps"/>: the bindings a description may use without an
    /// <c>a=rtpmap</c> line (RFC 3551 section 6).
    /// </summary>
    public SdpFormatRules WithStaticPayloadTypes(ReadOnlySpan<SdpRtpMap> maps)
    {
        return new SdpFormatRules(byName, maps.ToArray());
    }

    /// <summary>Returns the rules of an encoding: its entry, or <see cref="SdpCodecFormatRules.Instance"/>.</summary>
    public ISdpFormatRules Find(string encodingName)
    {
        ArgumentNullException.ThrowIfNull(encodingName);
        return byName.TryGetValue(encodingName, out ISdpFormatRules? rules) ? rules : SdpCodecFormatRules.Instance;
    }

    /// <summary>Gets the rules registered for an encoding, or false when the encoding has no entry.</summary>
    public bool TryGet(string encodingName, out ISdpFormatRules rules)
    {
        ArgumentNullException.ThrowIfNull(encodingName);
        if (byName.TryGetValue(encodingName, out ISdpFormatRules? found))
        {
            rules = found;
            return true;
        }

        rules = SdpCodecFormatRules.Instance;
        return false;
    }

    /// <summary>Gets the static binding of a payload type, or false when the table has none.</summary>
    public bool TryGetStaticPayloadType(byte payloadType, out SdpRtpMap map)
    {
        foreach (SdpRtpMap candidate in staticPayloadTypes)
        {
            if (candidate.PayloadType == payloadType)
            {
                map = candidate;
                return true;
            }
        }

        map = default;
        return false;
    }
}

/// <summary>
/// The rules of an ordinary codec (Opus, G.711, VP8, ...): the formats match by encoding name, clock rate and channel count
/// (RFC 3264 section 6.1), and the answer carries the local fmtp.
/// </summary>
public sealed class SdpCodecFormatRules : ISdpFormatRules
{
    /// <summary>Gets the shared instance.</summary>
    public static SdpCodecFormatRules Instance { get; } = new();

    private SdpCodecFormatRules()
    {
    }

    /// <inheritdoc />
    public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) => SdpFormatText.SameEncoding(offered.RtpMap, local.RtpMap);

    /// <inheritdoc />
    public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp)
    {
        fmtp = SdpFormatText.NullIfEmpty(local.Fmtp);
        return true;
    }

    /// <inheritdoc />
    public bool IsAuxiliary(in SdpMediaFormat format) => false;

    /// <inheritdoc />
    public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries) => SdpPairing.Paired;

    /// <inheritdoc />
    public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered) => false;

    /// <inheritdoc />
    public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
    {
        reason = null;
        return true;
    }
}

/// <summary>
/// The rules of RTP retransmission (<c>rtx</c>, RFC 4588 section 8.1): an RTX format is answered only when it was offered,
/// for an answered primary, and its <c>apt</c> parameter names that primary's payload type in the offer.
/// </summary>
public sealed class RtxSdpFormatRules : ISdpFormatRules
{
    /// <summary>Gets the shared instance.</summary>
    public static RtxSdpFormatRules Instance { get; } = new();

    private RtxSdpFormatRules()
    {
    }

    /// <inheritdoc />
    public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) => SdpFormatText.SameEncoding(offered.RtpMap, local.RtpMap);

    /// <inheritdoc />
    public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp)
    {
        // The answer uses the offer's payload types, so the offer's apt (and rtx-time) stay as offered.
        fmtp = SdpFormatText.NullIfEmpty(offered.Fmtp);
        return true;
    }

    /// <inheritdoc />
    public bool IsAuxiliary(in SdpMediaFormat format) => true;

    /// <inheritdoc />
    public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries)
    {
        if (!SdpFormatText.TryGetApt(offeredAuxiliary.Fmtp, out byte apt))
        {
            return SdpPairing.Unpaired;
        }

        bool localNamesPrimary = SdpFormatText.TryGetApt(localAuxiliary.Fmtp, out byte localApt);
        foreach (SdpFormatMatch primary in primaries)
        {
            // RFC 4588 section 8.1: the RTX clock rate is the primary's. RFC 9429 section 5.10: an RTX whose primary is not
            // supported is ignored, so it is answered only for a primary the answer holds, and only with the local RTX
            // format that is for that primary.
            if (primary.Offered.PayloadType == apt &&
                primary.Offered.RtpMap.ClockRate == offeredAuxiliary.RtpMap.ClockRate &&
                (!localNamesPrimary || localApt == primary.Local.PayloadType))
            {
                return SdpPairing.Paired;
            }
        }

        return SdpPairing.Unpaired;
    }

    /// <inheritdoc />
    public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered)
    {
        if (!SdpFormatText.TryGetApt(candidate.Fmtp, out byte apt))
        {
            return false;
        }

        foreach (SdpFormatMatch match in answered)
        {
            if (match.Offered.RtpMap.EncodingName.Equals(candidate.RtpMap.EncodingName, StringComparison.OrdinalIgnoreCase) &&
                SdpFormatText.TryGetApt(match.Offered.Fmtp, out byte other) &&
                other == apt)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
    {
        if (!SdpFormatText.TryGetApt(format.Fmtp, out byte apt))
        {
            reason = string.Create(CultureInfo.InvariantCulture, $"The RTX format {format.PayloadType} has no apt parameter naming its primary format (RFC 4588 section 8.1).");
            return false;
        }

        foreach (SdpMediaFormat other in section)
        {
            if (other.PayloadType == apt)
            {
                reason = null;
                return true;
            }
        }

        reason = string.Create(CultureInfo.InvariantCulture, $"The RTX format {format.PayloadType} refers to payload type {apt}, which the section does not list (RFC 9429 section 5.10).");
        return false;
    }
}

/// <summary>The text helpers of format rules: comparing encodings and reading fmtp parameters.</summary>
public static class SdpFormatText
{
    /// <summary>
    /// Returns whether two rtpmaps name the same encoding: the same name (case-insensitive), clock rate and channel count,
    /// an absent channel count meaning one (RFC 8866 section 6.6). The payload types are not compared.
    /// </summary>
    /// <param name="offered">One rtpmap.</param>
    /// <param name="local">The other rtpmap.</param>
    public static bool SameEncoding(in SdpRtpMap offered, in SdpRtpMap local) =>
        offered.EncodingName.Equals(local.EncodingName, StringComparison.OrdinalIgnoreCase) &&
        offered.ClockRate == local.ClockRate &&
        (offered.ChannelCount ?? 1) == (local.ChannelCount ?? 1);

    /// <summary>Returns <paramref name="text"/>, or null when it is empty: a format written without an fmtp line.</summary>
    /// <param name="text">The fmtp text.</param>
    public static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>
    /// Finds a parameter of an fmtp written as <c>name=value</c> items separated by <c>;</c>. Names compare without case,
    /// spaces around a name and a value are ignored, and the first item of a name counts. An item with no <c>=</c> is a
    /// parameter with an empty value.
    /// </summary>
    /// <param name="fmtp">The fmtp text, or null.</param>
    /// <param name="name">The parameter's name.</param>
    /// <param name="value">The parameter's value, a part of <paramref name="fmtp"/>.</param>
    /// <returns>True when the fmtp has the parameter.</returns>
    public static bool TryGetParameter(string? fmtp, string name, out ReadOnlySpan<char> value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ReadOnlySpan<char> text = fmtp;
        foreach (Range part in text.Split(';'))
        {
            ReadOnlySpan<char> item = text[part];
            int equals = item.IndexOf('=');
            ReadOnlySpan<char> key = equals < 0 ? item : item[..equals];
            if (key.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = equals < 0 ? [] : item[(equals + 1)..].Trim();
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Reads <c>apt=&lt;payload type&gt;</c> from an RTX fmtp (<c>apt=96;rtx-time=3000</c>).</summary>
    /// <param name="fmtp">The fmtp text, or null.</param>
    /// <param name="apt">The payload type the RTX format retransmits.</param>
    /// <returns>True when the fmtp names a payload type of 0 to 127.</returns>
    public static bool TryGetApt(string? fmtp, out byte apt)
    {
        apt = 0;
        if (string.IsNullOrEmpty(fmtp))
        {
            return false;
        }

        foreach (Range part in fmtp.AsSpan().Split(';'))
        {
            ReadOnlySpan<char> item = fmtp.AsSpan(part).Trim();
            if (item.StartsWith("apt=", StringComparison.OrdinalIgnoreCase) &&
                byte.TryParse(item[4..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out apt) &&
                apt <= 127)
            {
                return true;
            }
        }

        apt = 0;
        return false;
    }
}
