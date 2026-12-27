#nullable enable

using HPD.Media.RtpTransport;

namespace HPD.Calls.Rtp;

/// <summary>
/// What the videos of one call share: the bit rate priority of each and <see cref="RtpVideoOptions.MaxBitrate"/>, which
/// bounds them together. One per call, given to every <see cref="RtpVideoChannel"/> of it.
/// </summary>
/// <remarks>
/// While one video is sent it has the whole maximum; while both are, each has the share its priority weighs (W3C
/// <c>priority</c>: medium weighs twice low). The share is the maximum of the sender's encoding, which the video pipeline
/// encodes within.
/// </remarks>
/// <param name="maximum"><see cref="RtpVideoOptions.MaxBitrate"/>.</param>
public sealed class RtpVideoBudget(long? maximum)
{
    private readonly Lock gate = new();
    private readonly List<(RtpVideoChannel Channel, RtpSender Sender, int Weight)> sending = [];

    internal void Start(RtpVideoChannel channel, RtpSender sender, int weight)
    {
        lock (gate)
        {
            sending.RemoveAll(entry => ReferenceEquals(entry.Channel, channel));
            sending.Add((channel, sender, weight));
            ShareLocked();
        }
    }

    internal void Stop(RtpVideoChannel channel)
    {
        lock (gate)
        {
            if (sending.RemoveAll(entry => ReferenceEquals(entry.Channel, channel)) != 0)
            {
                ShareLocked();
            }
        }
    }

    private void ShareLocked()
    {
        if (maximum is not { } total)
        {
            return;
        }

        int weights = 0;
        foreach ((_, _, int weight) in sending)
        {
            weights += weight;
        }

        foreach ((_, RtpSender sender, int weight) in sending)
        {
            int share = (int)Math.Clamp(total / weights * weight, 1, int.MaxValue);
            RtpSendParameters parameters = sender.GetParameters();
            sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { MaxBitrate = share }] });
        }
    }
}
