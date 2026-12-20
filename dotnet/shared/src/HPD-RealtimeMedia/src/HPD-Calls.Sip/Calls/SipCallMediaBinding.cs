#nullable enable

using System.Globalization;
using System.IO;
using System.Net;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;

namespace HPD.Calls.Sip;

/// <summary>
/// The RTP port pair of one SIP call, bound before the call exists so that port exhaustion is known before anything is
/// signaled (design section 5.1): an incoming call is then answered 503 with <c>Retry-After</c>, an outbound call fails
/// with <see cref="CallFailure.Busy"/> before its INVITE. The call takes ownership when it is created; until then the
/// binder disposes it.
/// </summary>
internal sealed class SipCallMediaBinding : IAsyncDisposable
{
    private SipRtpMedia? media;

    private SipCallMediaBinding(SipRtpMedia media)
    {
        this.media = media;
    }

    /// <summary>Gets the addresses the call advertises.</summary>
    public SipMediaAddresses LocalAddresses => (media ?? throw new ObjectDisposedException(nameof(SipCallMediaBinding))).LocalAddresses;

    /// <summary>
    /// Binds the port pair with the call options' bind address, port range, and advertised address.
    /// </summary>
    /// <param name="options">The call options, already validated.</param>
    /// <exception cref="CallException">
    /// Every port pair in <see cref="RtpCallOptions.Ports"/> (or every ephemeral pair tried) is in use; the reason is
    /// <see cref="CallFailure.Busy"/>: this host has no room for another call.
    /// </exception>
    public static SipCallMediaBinding Bind(SipCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new SipCallMediaBinding(BindMedia(options));
    }

    /// <summary>Binds a fresh port pair for a new INVITE attempt of a call whose earlier media was released.</summary>
    internal static SipRtpMedia BindMedia(SipCallOptions options)
    {
        try
        {
            return SipRtpMedia.Bind(options.ToMediaOptions(SdesMode.Off), options.BindAddress, options.AdvertisedAddress, options.Ports);
        }
        catch (IOException exception)
        {
            string range = options.Ports is { } ports ? ports.ToString() : "the ephemeral range";
            throw new CallException(
                CallFailure.Busy,
                string.Create(CultureInfo.InvariantCulture, $"No free RTP/RTCP port pair in {range} on {options.BindAddress}: this host has no room for another call ({exception.Message})"));
        }
    }

    /// <summary>Hands the bound media to the call; the binding is empty afterwards.</summary>
    /// <exception cref="InvalidOperationException">The media was already taken or disposed.</exception>
    public SipRtpMedia Take() =>
        Interlocked.Exchange(ref media, null) ?? throw new InvalidOperationException("The media binding was already handed to a call or disposed.");

    /// <summary>Releases the port pair unless a call took it.</summary>
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref media, null)?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>
    /// The PCM format of a SIP call's audio endpoints: the decoding rate and channel count of the first available codec
    /// (design section 3.4; G.722's RTP clock is 8000 but it decodes at 16 kHz, RFC 3551 section 4.5.2).
    /// </summary>
    internal static AudioFormat EndpointFormat(IReadOnlyList<RtpAudioCodec> codecs)
    {
        RtpAudioCodec? first = null;
        foreach (RtpAudioCodec codec in codecs)
        {
            if (codec.IsAvailable())
            {
                first = codec;
                break;
            }
        }

        first ??= codecs[0];
        return new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = DecodedSampleRate(first),
            ChannelCount = DecodedChannelCount(first)
        };
    }

    internal static int DecodedSampleRate(RtpAudioCodec codec) =>
        codec.RtpMap.EncodingName.Equals("G722", StringComparison.OrdinalIgnoreCase) ? 16000 : codec.RtpMap.ClockRate;

    internal static int DecodedChannelCount(RtpAudioCodec codec) =>
        codec.RtpMap.ChannelCount ?? (codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase) ? 2 : 1);

    internal static bool IsWildcard(IPAddress address) => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
}
