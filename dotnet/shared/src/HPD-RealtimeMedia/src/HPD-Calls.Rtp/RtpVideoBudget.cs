#nullable enable

using HPD.Media.RtpTransport;

namespace HPD.Calls.Rtp;

/// <summary>
/// What the videos of one call share: the bit rate priority of each and <see cref="RtpVideoOptions.MaxBitrate"/>, which
/// bounds them together. One per call, given to every <see cref="RtpVideoChannel"/> of it.
/// </summary>
/// <remarks>
/// While one video is sent it has the whole maximum; while both are, each has the share its priority weighs (W3C
/// <c>priority</c>: medium weighs twice low). The share is the sender's <see cref="RtpSender.MaxTotalBitrate"/>, which the
/// allocator divides and the video pipeline encodes within.
/// </remarks>
/// <param name="maximum"><see cref="RtpVideoOptions.MaxBitrate"/>.</param>
public sealed class RtpVideoBudget(long? maximum)
{
    private readonly Lock gate = new();
    private readonly List<(RtpVideoChannel Channel, RtpSender? First, RtpSender? Second, int Weight)> sending = [];

    /// <summary>
    /// Gives a video its share: that of one sender, or of two that send the same pictures in two codecs, which then have half of it each.
    /// </summary>
    internal void Start(RtpVideoChannel channel, RtpSender? first, RtpSender? second, int weight)
    {
        lock (gate)
        {
            if (sending.Contains((channel, first, second, weight)))
            {
                return;
            }

            sending.RemoveAll(entry => ReferenceEquals(entry.Channel, channel));
            sending.Add((channel, first, second, weight));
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
        foreach ((_, _, _, int weight) in sending)
        {
            weights += weight;
        }

        foreach ((_, RtpSender? first, RtpSender? second, int weight) in sending)
        {
            long share = Math.Max(total / weights * weight / (first is not null && second is not null ? 2 : 1), 1);
            if (first is not null)
            {
                first.MaxTotalBitrate = share;
            }

            if (second is not null)
            {
                second.MaxTotalBitrate = share;
            }
        }
    }
}
