#nullable enable

using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The call's inbound timeline (design V-S5 section 5.3), driven with reports: the sender's clock is time since it started, plus
/// an arbitrary NTP base, and each stream's RTP timestamps run at its clock rate from an arbitrary offset.
/// </summary>
public sealed class CaptureTimelineTests
{
    private const int Audio = 48_000;
    private const int Video = 90_000;

    private sealed class Remote
    {
        private readonly ManualTimeProvider time = new(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));

        public Remote()
        {
            Timeline = new RtpCaptureTimeline(time);
            time.Advance(TimeSpan.FromSeconds(7));
        }

        public RtpCaptureTimeline Timeline { get; }

        /// <summary>The true time since the call connected, once <see cref="Connect"/> ran.</summary>
        public TimeSpan Now => TimeSpan.FromTicks(time.GetTimestamp()) - connected;

        private TimeSpan connected;

        /// <summary>What the sender's clock was reset by, in seconds.</summary>
        public double Reset { get; set; }

        public void Connect()
        {
            connected = TimeSpan.FromTicks(time.GetTimestamp());
            Timeline.Connected();
        }

        public void Advance(double seconds) => time.Advance(TimeSpan.FromSeconds(seconds));

        /// <summary>The report a sender makes now, arriving after <paramref name="delay"/> seconds.</summary>
        public RtpRemoteSenderReport Report(Track track, double delay = 0.05, string cname = "peer")
        {
            double sender = 4_000_000_000d + Now.TotalSeconds + Reset;
            var seconds = (ulong)Math.Floor(sender);
            ulong ntp = (seconds << 32) | (ulong)((sender - seconds) * 4_294_967_296d);
            return new RtpRemoteSenderReport(track.Ssrc, ntp, track.Timestamp(Now), 1, 1, default)
            {
                CanonicalName = System.Text.Encoding.UTF8.GetBytes(cname),
                ArrivalTimestamp = time.GetTimestamp() + (long)(delay * TimeSpan.TicksPerSecond),
            };
        }
    }

    /// <summary>One sent stream: its RTP clock runs at <see cref="Rate"/>, off by <see cref="Drift"/>.</summary>
    private sealed record Track(uint Ssrc, int Rate, uint Offset, double Drift = 0)
    {
        public uint Timestamp(TimeSpan at) => unchecked((uint)(Offset + (long)Math.Round(at.TotalSeconds * Rate * (1 + Drift))));
    }

    private static void Observe(RtpCaptureStream stream, Track track, RtpRemoteSenderReport report) => stream.Observe(report, track.Rate);

    private static TimeSpan? Map(RtpCaptureStream stream, Track track, TimeSpan capturedAt, out bool discontinuity) =>
        stream.Map(track.Timestamp(capturedAt), track.Rate, out discontinuity);

    private static void Near(TimeSpan expected, TimeSpan? actual, double milliseconds)
    {
        Assert.NotNull(actual);
        Assert.InRange((actual.Value - expected).TotalMilliseconds, -milliseconds, milliseconds);
    }

    private static readonly Track Voice = new(1, Audio, uint.MaxValue - 100_000);
    private static readonly Track Camera = new(2, Video, 5_000_000);

    [Fact]
    public void ATimeIsNullUntilAStreamsFirstReport_AndThenTimeSinceTheCallConnected()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        RtpCaptureStream camera = remote.Timeline.CreateStream();
        remote.Advance(2);
        Assert.Null(Map(voice, Voice, remote.Now, out _));

        Observe(voice, Voice, remote.Report(Voice));

        // The first report fixes the offset, so it holds the report's own delay: 50 ms here.
        TimeSpan delay = TimeSpan.FromMilliseconds(50);
        Near(remote.Now + delay, Map(voice, Voice, remote.Now, out bool moved), 0.1);
        Assert.False(moved);
        Assert.Null(Map(camera, Camera, remote.Now, out _));

        // The second stream starts late, and its report takes longer: it is on the same offset all the same.
        remote.Advance(20);
        Observe(camera, Camera, remote.Report(Camera, delay: 0.8));
        Near(remote.Now + delay, Map(camera, Camera, remote.Now, out _), 0.1);
    }

    [Fact]
    public void WithoutACallThatConnected_OrWithAnotherCname_AStreamHasNoTime()
    {
        var remote = new Remote();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        Observe(voice, Voice, remote.Report(Voice));
        Assert.Null(Map(voice, Voice, remote.Now, out _));

        remote.Connect();
        Observe(voice, Voice, remote.Report(Voice));
        RtpCaptureStream other = remote.Timeline.CreateStream();
        Observe(other, Camera, remote.Report(Camera, cname: "someone else"));
        RtpCaptureStream unnamed = remote.Timeline.CreateStream();
        Observe(unnamed, Camera, remote.Report(Camera, cname: ""));

        Assert.NotNull(Map(voice, Voice, remote.Now, out _));
        Assert.Null(Map(other, Camera, remote.Now, out _));
        Assert.Null(Map(unnamed, Camera, remote.Now, out _));
    }

    [Fact]
    public void ANewSsrc_StartsWithoutATime()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream first = remote.Timeline.CreateStream();
        Observe(first, Voice, remote.Report(Voice));
        remote.Advance(10);

        var changed = Voice with { Ssrc = 9, Offset = 77 };
        RtpCaptureStream second = remote.Timeline.CreateStream();
        Assert.Null(Map(second, changed, remote.Now, out _));
        Observe(second, changed, remote.Report(changed));
        Near(remote.Now + TimeSpan.FromMilliseconds(50), Map(second, changed, remote.Now, out _), 0.1);
    }

    [Fact]
    public void AMediaClockThatDriftsFor100PpmForAnHour_DoesNotAddUp()
    {
        var remote = new Remote();
        remote.Connect();
        var drifting = Voice with { Drift = 100e-6 };
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        RtpCaptureStream camera = remote.Timeline.CreateStream();
        TimeSpan delay = TimeSpan.FromMilliseconds(50);
        TimeSpan last = TimeSpan.Zero;
        double largest = 0;
        for (int i = 0; i < 720; i++)
        {
            remote.Advance(5);
            Observe(voice, drifting, remote.Report(drifting));
            Observe(camera, Camera, remote.Report(Camera));
            remote.Advance(4.9);
            TimeSpan spoken = Map(voice, drifting, remote.Now, out bool moved)!.Value;
            TimeSpan seen = Map(camera, Camera, remote.Now, out _)!.Value;
            Assert.False(moved);
            Assert.True(spoken >= last);
            last = spoken;
            largest = Math.Max(largest, Math.Abs((spoken - seen).TotalMilliseconds));
            Near(remote.Now + delay, spoken, 1);
        }

        // The RTP clock ran 360 ms ahead over the hour; with the latest reports the streams are a fraction of a millisecond apart.
        Assert.InRange(largest, 0, 1);
    }

    [Fact]
    public void ASlowAndJitteryNetwork_MovesNothingAndResetsNothing()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        var random = new Random(7);
        remote.Advance(1);
        Observe(voice, Voice, remote.Report(Voice, delay: 0.4));
        TimeSpan offset = TimeSpan.FromMilliseconds(400);
        for (int i = 0; i < 200; i++)
        {
            remote.Advance(5);
            Observe(voice, Voice, remote.Report(Voice, delay: random.NextDouble() * 4));
            TimeSpan? mapped = Map(voice, Voice, remote.Now, out bool moved);
            Assert.False(moved);
            Near(remote.Now + offset, mapped, 0.1);
        }
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(3600)]
    public void AResetSenderClock_IsTakenOnTwoAgreeingReports_AndEveryStreamTakesTheSameOffset(int step)
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        RtpCaptureStream camera = remote.Timeline.CreateStream();
        remote.Advance(1);
        Observe(voice, Voice, remote.Report(Voice));
        Observe(camera, Camera, remote.Report(Camera));
        remote.Advance(30);
        TimeSpan before = Map(voice, Voice, remote.Now, out _)!.Value;
        TimeSpan cameraBefore = Map(camera, Camera, remote.Now, out _)!.Value;
        remote.Reset = step;

        // The first report of the new clock proves nothing: it is not used, so the times go on as before.
        Observe(voice, Voice, remote.Report(Voice));
        Near(before, Map(voice, Voice, remote.Now, out bool moved), 0.1);
        Assert.False(moved);

        // The second agrees with it: voice finds the reset first. The new offset holds this report's delay.
        remote.Advance(5);
        Observe(voice, Voice, remote.Report(Voice, delay: 0.2));
        TimeSpan newOffset = TimeSpan.FromMilliseconds(200);
        Near(remote.Now + newOffset, Map(voice, Voice, remote.Now, out moved), 0.1);
        Assert.True(moved);
        Map(voice, Voice, remote.Now, out moved);
        Assert.False(moved);

        // The camera's reports arrive later, and one is lost: it keeps the old offset until its own reports confirm.
        Near(cameraBefore + TimeSpan.FromSeconds(5), Map(camera, Camera, remote.Now, out moved), 0.1);
        Assert.False(moved);
        remote.Advance(5);
        Observe(camera, Camera, remote.Report(Camera));
        Near(cameraBefore + TimeSpan.FromSeconds(10), Map(camera, Camera, remote.Now, out moved), 0.1);
        Assert.False(moved);
        remote.Advance(10);                                                  // a report of the camera is lost here
        Observe(camera, Camera, remote.Report(Camera, delay: 0.9));
        Near(remote.Now + newOffset, Map(camera, Camera, remote.Now, out moved), 0.1);
        Assert.True(moved);
        Near(remote.Now + newOffset, Map(voice, Voice, remote.Now, out _), 0.1);
    }

    [Fact]
    public void AResetOffsetIsNotBelowTheNewestTimeAlreadyGiven_AndAStreamNeverGoesBack()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        remote.Advance(1);
        Observe(voice, Voice, remote.Report(Voice, delay: 2));
        remote.Advance(10);
        TimeSpan given = Map(voice, Voice, remote.Now, out _)!.Value;        // about two seconds ahead of the truth
        remote.Reset = 500;
        Observe(voice, Voice, remote.Report(Voice, delay: 0.01));
        remote.Advance(0.5);
        Observe(voice, Voice, remote.Report(Voice, delay: 0.01));

        // By the report alone the offset would be 10 ms, below what was given: it is raised so that the report's own instant,
        // where the new clock starts to count, is not before that.
        TimeSpan first = Map(voice, Voice, remote.Now, out bool moved)!.Value;
        Assert.True(moved);
        Near(given, first, 0.1);

        // The offset itself was raised, not only this stream held: a stream that has given no time yet is on it too.
        RtpCaptureStream camera = remote.Timeline.CreateStream();
        Observe(camera, Camera, remote.Report(Camera));
        Near(given, Map(camera, Camera, remote.Now, out _), 0.1);

        // An earlier frame, delivered after, does not go back.
        Assert.Equal(first, Map(voice, Voice, remote.Now - TimeSpan.FromSeconds(1), out _));
    }

    [Theory]
    [InlineData(3_000_000_000u)]
    [InlineData(80_000_000u)]
    public void AStreamWhoseTimestampsStartAgain_HasNoTimeAtFirst_AndThenStaysAlignedWithTheOthers(uint jump)
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        RtpCaptureStream camera = remote.Timeline.CreateStream();
        remote.Advance(1);
        Observe(voice, Voice, remote.Report(Voice));
        Observe(camera, Camera, remote.Report(Camera));
        remote.Advance(30);
        var restarted = Camera with { Offset = unchecked(Camera.Offset + jump) };

        // The report held says nothing about the new timestamps: no time, rather than one that is minutes or hours off.
        Assert.Null(Map(camera, restarted, remote.Now, out _));
        Observe(camera, restarted, remote.Report(restarted));
        Assert.Null(Map(camera, restarted, remote.Now, out _));
        remote.Advance(5);
        Observe(camera, restarted, remote.Report(restarted, delay: 0.6));

        // The sender's clock was never reset, so the offset stays the call's.
        TimeSpan delay = TimeSpan.FromMilliseconds(50);
        Near(remote.Now + delay, Map(camera, restarted, remote.Now, out bool moved), 0.1);
        Assert.False(moved);
        Near(remote.Now + delay, Map(voice, Voice, remote.Now, out _), 0.1);
    }

    [Fact]
    public void AnotherRemote_IsTakenWithItsOwnCnameAndClock_AndTimeDoesNotGoBack()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream first = remote.Timeline.CreateStream();
        remote.Advance(1);
        Observe(first, Voice, remote.Report(Voice, delay: 2));
        remote.Advance(10);
        TimeSpan given = Map(first, Voice, remote.Now, out _)!.Value;

        remote.Timeline.ResetRemote();
        remote.Reset = -5000;
        var next = Voice with { Ssrc = 9, Offset = 77 };
        RtpCaptureStream second = remote.Timeline.CreateStream();
        Observe(second, next, remote.Report(next, cname: "transferred to"));

        Near(given, Map(second, next, remote.Now, out _), 0.1);
    }

    [Fact]
    public void AStreamThatStartsAfterAResetWasTaken_UsesTheNewOffset()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        remote.Advance(1);
        Observe(voice, Voice, remote.Report(Voice));
        remote.Reset = -100;
        remote.Advance(5);
        Observe(voice, Voice, remote.Report(Voice));
        remote.Advance(5);
        Observe(voice, Voice, remote.Report(Voice));

        RtpCaptureStream camera = remote.Timeline.CreateStream();
        Observe(camera, Camera, remote.Report(Camera, delay: 0.7));

        Near(Map(voice, Voice, remote.Now, out _)!.Value, Map(camera, Camera, remote.Now, out _), 0.1);
    }

    [Fact]
    public void Mapping_DoesNotAllocate()
    {
        var remote = new Remote();
        remote.Connect();
        RtpCaptureStream voice = remote.Timeline.CreateStream();
        Observe(voice, Voice, remote.Report(Voice));
        RtpRemoteSenderReport report = remote.Report(Voice);
        Observe(voice, Voice, report);
        voice.Map(1, Audio, out _);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 0; i < 1000; i++)
        {
            voice.Observe(report, Audio);
            Assert.NotNull(voice.Map(unchecked(report.RtpTimestamp + (i * 48)), Audio, out _));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
