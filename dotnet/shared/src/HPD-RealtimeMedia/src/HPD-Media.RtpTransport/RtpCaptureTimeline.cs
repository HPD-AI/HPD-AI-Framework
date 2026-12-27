#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// The one timeline of what a call receives: time since the call connected, by the sender's clock, from its RTCP sender reports
/// (RFC 3550 section 6.4.1, design V-S5 section 5.3). One object serves every audio and video stream of one call, whatever
/// transport carries them: a transport that several calls share has one for each.
/// </summary>
/// <remarks>
/// <para>
/// The offset between the sender's clock and time since the call connected is fixed with the first report of any stream and is
/// one for all streams, so they stay aligned with each other. Each stream maps with its latest reports, so the drift of its media
/// clock does not add up. The timeline belongs to the CNAME of that first report; a stream with another one stays without a time
/// (RFC 8834 section 4.9: only a shared CNAME says that two clocks are one). A time may drift slowly against local time: it is
/// the sender's.
/// </para>
/// <para>
/// A reset of the sender's clock is told from the reports alone. Between two reports of a stream the NTP difference and the RTP
/// difference agree within one second, however late the reports arrive. A report that fails this is not used; two that agree with
/// each other and not with the older ones are a new clock for their stream. The first stream to find it takes a new offset, not
/// below the newest time already given; every other stream keeps the old offset until its own reports confirm the new clock, and
/// then takes the same new one.
/// </para>
/// <para>
/// A stream whose RTP timestamps started from another value, while the sender's clock went on, keeps the offset: the time between
/// its reports then agrees with the time between their arrivals. A timestamp far from where the latest report puts the present
/// has no time, so that a wrong one is not taken for the newest.
/// </para>
/// <para>Thread-safe.</para>
/// </remarks>
public sealed class RtpCaptureTimeline
{
    // How far a frame may be from where the latest report puts the present: more than any playout delay.
    private static readonly long MaxDistance = TimeSpan.FromSeconds(10).Ticks;

    private readonly Lock gate = new();
    private readonly TimeProvider time;
    private long? connectedAt;
    private byte[]? canonicalName;

    // The sender's clock in use: its offset in ticks to the time since connected, and which one it is.
    private long? offset;
    private int epoch;
    private long newestGiven = long.MinValue;

    /// <summary>Initializes a timeline.</summary>
    /// <param name="timeProvider">The clock of the transports whose reports it takes; the default is <see cref="TimeProvider.System"/>.</param>
    public RtpCaptureTimeline(TimeProvider? timeProvider = null) => time = timeProvider ?? TimeProvider.System;

    /// <summary>Says that the call connected, now: times count from here. Only the first call does anything.</summary>
    public void Connected()
    {
        lock (gate)
        {
            connectedAt ??= time.GetTimestamp();
        }
    }

    /// <summary>Makes the state of one received stream, one SSRC. A new SSRC takes a new one, and starts without a time.</summary>
    public RtpCaptureStream CreateStream() => new(this);

    /// <summary>
    /// Says that the call has another remote, as after a transfer: the next report of any stream names the sender and fixes the
    /// offset anew, not below the newest time already given.
    /// </summary>
    public void ResetRemote()
    {
        lock (gate)
        {
            canonicalName = null;
            offset = null;
            epoch++;
        }
    }

    internal void Observe(RtpCaptureStream stream, in RtpRemoteSenderReport report, int clockRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockRate);
        lock (gate)
        {
            if (stream.ClockRate != clockRate)
            {
                // Another codec: reports in the old clock say nothing about the new timestamps.
                stream.ClockRate = clockRate;
                stream.Accepted = null;
                stream.Pending = null;
            }

            if (connectedAt is not { } origin)
            {
                return;
            }

            long arrived = time.GetElapsedTime(origin, report.ArrivalTimestamp).Ticks;
            var next = new RtpCaptureStream.Report(ToTicks(report.NtpTimestamp), report.NtpTimestamp, report.RtpTimestamp, arrived);
            if ( report.CanonicalName.IsEmpty || next.Same(stream.Seen))
            {
                // Without a CNAME a report cannot be placed yet; it is taken again when the name is known.
                return;
            }

            stream.Seen = next;
            if (canonicalName is null)
            {
                canonicalName = report.CanonicalName.ToArray();
            }
            else if (!report.CanonicalName.Span.SequenceEqual(canonicalName))
            {
                stream.Accepted = null;
                stream.Pending = null;
                return;
            }

            if (stream.Accepted is not { } accepted)
            {
                offset ??= NewOffset(next);
                stream.Offset = offset.Value;
                stream.Epoch = epoch;
                stream.Accepted = next;
            }
            else if (Agree(accepted, next, clockRate))
            {
                stream.Accepted = next;
                stream.Pending = null;
            }
            else if (stream.Pending is { } pending && Agree(pending, next, clockRate))
            {
                // When the sender's clock went on as time did, only the stream's timestamps started again.
                bool sameClock = Math.Abs(next.Ticks - accepted.Ticks - (next.Arrived - accepted.Arrived)) <= TimeSpan.TicksPerSecond;
                if (!sameClock || offset is null)
                {
                    if (stream.Epoch == epoch)
                    {
                        // The first stream to find the new clock.
                        offset = NewOffset(next);
                        epoch++;
                    }

                    offset ??= NewOffset(next);
                    stream.Offset = offset.Value;
                    stream.Epoch = epoch;
                    stream.Jumped = true;
                }

                stream.Accepted = next;
                stream.Pending = null;
            }
            else
            {
                stream.Pending = next;
            }
        }
    }

    internal void Restart(RtpCaptureStream stream)
    {
        lock (gate)
        {
            stream.Accepted = null;
            stream.Pending = null;
        }
    }

    internal TimeSpan? Map(RtpCaptureStream stream, uint rtpTimestamp, int clockRate, out bool discontinuity)
    {
        discontinuity = false;
        lock (gate)
        {
            if (stream.Accepted is not { } report || stream.ClockRate != clockRate)
            {
                return null;
            }

            long sinceReport = (long)unchecked((int)(rtpTimestamp - report.Rtp)) * TimeSpan.TicksPerSecond / clockRate;
            if (Math.Abs(sinceReport - (time.GetElapsedTime(connectedAt!.Value).Ticks - report.Arrived)) > MaxDistance)
            {
                // The timestamps started again since the report, which says nothing about these.
                return null;
            }

            long value = stream.Offset + report.Ticks + sinceReport;

            // A time never goes back within a stream.
            value = Math.Max(value, stream.LastGiven);
            stream.LastGiven = value;
            newestGiven = Math.Max(newestGiven, value);
            discontinuity = stream.Jumped;
            stream.Jumped = false;
            return TimeSpan.FromTicks(value);
        }
    }

    private long NewOffset(in RtpCaptureStream.Report report)
    {
        long fresh = report.Arrived - report.Ticks;
        return newestGiven == long.MinValue ? fresh : Math.Max(fresh, newestGiven - report.Ticks);
    }

    // NTP's 32.32 fixed point (RFC 3550 section 4) as ticks.
    private static long ToTicks(ulong ntp) =>
        ((long)(ntp >> 32) * TimeSpan.TicksPerSecond) + (long)(((ntp & uint.MaxValue) * (ulong)TimeSpan.TicksPerSecond) >> 32);

    // Whether the NTP difference and the RTP difference of two reports agree within one second. The RTP side is compared modulo
    // its 32 bits, so any length of time between the reports will do.
    private static bool Agree(in RtpCaptureStream.Report older, in RtpCaptureStream.Report newer, int clockRate)
    {
        long expected = (long)((Int128)(newer.Ticks - older.Ticks) * clockRate / TimeSpan.TicksPerSecond);
        int difference = unchecked((int)(newer.Rtp - older.Rtp - (uint)expected));
        return Math.Abs((long)difference) <= clockRate;
    }
}

/// <summary>
/// The place of one received stream on a <see cref="RtpCaptureTimeline"/>: hand it the sender reports of its SSRC as they
/// arrive, and ask it for the time of each frame.
/// </summary>
public sealed class RtpCaptureStream
{
    private readonly RtpCaptureTimeline timeline;

    internal RtpCaptureStream(RtpCaptureTimeline timeline) => this.timeline = timeline;

    // All under the timeline's lock.
    internal int ClockRate { get; set; }

    internal Report? Seen { get; set; }

    internal Report? Accepted { get; set; }

    internal Report? Pending { get; set; }

    internal long Offset { get; set; }

    internal int Epoch { get; set; }

    internal long LastGiven { get; set; } = long.MinValue;

    internal bool Jumped { get; set; }

    /// <summary>Takes the latest sender report of the stream. Handing the same report again does nothing.</summary>
    /// <param name="report">The report, with its CNAME and arrival time (<see cref="RtpReceiver.TryGetRemoteSenderReport"/>).</param>
    /// <param name="clockRate">The RTP clock rate of the stream.</param>
    public void Observe(in RtpRemoteSenderReport report, int clockRate) => timeline.Observe(this, report, clockRate);

    /// <summary>
    /// Says that the stream's RTP timestamps started again: the report held says nothing about them, so the stream has no time
    /// until a new one.
    /// </summary>
    public void Restart() => timeline.Restart(this);

    /// <summary>Gets when the media with an RTP timestamp was captured, as time since the call connected.</summary>
    /// <param name="rtpTimestamp">The RTP timestamp of its first sample.</param>
    /// <param name="clockRate">The RTP clock rate of the stream.</param>
    /// <param name="discontinuity">
    /// True for the first time given after the stream moved to a reset sender clock: the times before and after are not on one
    /// clock.
    /// </param>
    /// <returns>
    /// Null until a sender report of the stream was taken, and for a timestamp more than ten seconds from where that report puts it. Media captured just before the call connected can be
    /// below zero.
    /// </returns>
    public TimeSpan? Map(uint rtpTimestamp, int clockRate, out bool discontinuity) => timeline.Map(this, rtpTimestamp, clockRate, out discontinuity);

    internal readonly record struct Report(long Ticks, ulong Ntp, uint Rtp, long Arrived)
    {
        public bool Same(Report? other) => other is { } last && last.Ntp == Ntp && last.Rtp == Rtp;
    }
}
