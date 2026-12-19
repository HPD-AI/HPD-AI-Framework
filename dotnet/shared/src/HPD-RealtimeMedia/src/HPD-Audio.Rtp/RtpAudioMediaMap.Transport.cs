#nullable enable

using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;

namespace HPD.Audio.Rtp;

public sealed partial class RtpAudioMediaMap
{
    /// <summary>
    /// Gives an RTP transport the state this map negotiated (<see cref="RtpTransport.Apply"/>): the sender's codec and the
    /// telephone-event and comfort-noise payload types it may send beside it, and every payload type the receiver takes, with the
    /// clock rates the reception reports need. It describes a session that carries no header extensions and takes every SSRC on
    /// one receiver, as a SIP media section or a plain RTP session does; a peer connection applies what its descriptions say.
    /// </summary>
    /// <param name="sender">The sender, or null for a stream that does not send. It sends when the map does.</param>
    /// <param name="receiver">The receiver, or null for a stream that does not receive. It receives when the map does.</param>
    /// <param name="rtcpMux">Whether RTCP is multiplexed on the media path (RFC 5761). True by default.</param>
    /// <returns>The parameters to apply.</returns>
    public RtpTransportParameters CreateTransportParameters(RtpSender? sender, RtpReceiver? receiver, bool rtcpMux = true)
    {
        var senders = new List<RtpSenderParameters>(1);
        if (sender is not null)
        {
            var auxiliary = new List<RtpCodecParameters>(2);
            if (SendTelephoneEvent is { } sendEvent)
            {
                auxiliary.Add(TelephoneEventCodec(sendEvent.PayloadType, sendEvent.ClockRate));
            }

            if (SendComfortNoisePayloadType is { } sendNoise)
            {
                auxiliary.Add(ComfortNoiseCodec(sendNoise, ClockRate(PrimaryFormat.EncodedFormat)));
            }

            RtpCodecParameters? codec = SendFormats.TryGetFormat(PrimarySendPayloadType, out RtpAudioFormatBinding sending)
                ? Describe(sending)
                : null;
            senders.Add(new RtpSenderParameters { Sender = sender, CanSend = CanSend, Codec = codec, AuxiliaryCodecs = auxiliary });
        }

        var receivers = new List<RtpReceiverParameters>(1);
        if (receiver is not null)
        {
            var codecs = new List<RtpCodecParameters>();
            for (int payloadType = 0; payloadType < PayloadTypeCount; payloadType++)
            {
                switch (Classify((byte)payloadType))
                {
                    case RtpPayloadKind.Audio when ReceiveFormats.TryGetFormat((byte)payloadType, out RtpAudioFormatBinding binding):
                        codecs.Add(Describe(binding));
                        break;
                    case RtpPayloadKind.TelephoneEvent when TryGetTelephoneEventClockRate((byte)payloadType, out int clockRate):
                        codecs.Add(TelephoneEventCodec((byte)payloadType, clockRate));
                        break;
                    case RtpPayloadKind.ComfortNoise:
                        codecs.Add(ComfortNoiseCodec((byte)payloadType, ClockRate(PrimaryFormat.EncodedFormat)));
                        break;
                }
            }

            receivers.Add(new RtpReceiverParameters { Receiver = receiver, CanReceive = CanReceive, Codecs = codecs });
        }

        return new RtpTransportParameters { RtcpMux = rtcpMux, Senders = senders, Receivers = receivers };
    }

    private static int ClockRate(in EncodedAudioFormat format) => format.RtpClockRate ?? format.SampleRate;

    /// <summary>A negotiated audio format as the codec the transport sends or receives (RFC 3551 section 4.5, RFC 7587 section 7).</summary>
    private static RtpCodecParameters Describe(in RtpAudioFormatBinding binding)
    {
        EncodedAudioFormat format = binding.EncodedFormat;
        string name = format.Encoding switch
        {
            AudioEncoding.Opus => "opus",
            AudioEncoding.Pcmu => "PCMU",
            AudioEncoding.Pcma => "PCMA",
            AudioEncoding.G722 => "G722",
            _ => "L16"
        };
        return new RtpCodecParameters
        {
            PayloadType = binding.PayloadType,
            MimeType = "audio/" + name,
            ClockRate = ClockRate(format),
            Channels = format.Encoding == AudioEncoding.Opus ? 2 : format.ChannelCount > 1 ? format.ChannelCount : 0
        };
    }

    private static RtpCodecParameters TelephoneEventCodec(byte payloadType, int clockRate) =>
        new() { PayloadType = payloadType, MimeType = "audio/telephone-event", ClockRate = clockRate };

    private static RtpCodecParameters ComfortNoiseCodec(byte payloadType, int clockRate) =>
        new() { PayloadType = payloadType, MimeType = "audio/CN", ClockRate = clockRate };
}
