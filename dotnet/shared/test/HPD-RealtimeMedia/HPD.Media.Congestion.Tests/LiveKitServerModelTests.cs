#nullable enable

using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The model of a LiveKit server against what a real 1.14.1 server did with scripted REMB values (V-S6-seeds/Z0-livekit-result.md, tables
/// Q2, Q3, Q4, Q6 and Q7, and Z2's runs with falling values). Times are in seconds.
/// </summary>
/// <remarks>
/// The measured rows with a REMB every 500 ms are not held here: that is the very half second within which the server does not count a
/// repeat, so a fraction of a millisecond of send timing decides which values it counts, and the model's first probe comes about 1.5 s
/// before the measured one. HPD sends every 200 ms or 100 ms.
/// </remarks>
public sealed class LiveKitServerModelTests(ITestOutputHelper output)
{
    private const long High = 50_000_000;

    private static LiveKitServerModel Server(int intervalMs, double seconds, Func<double, long> value)
    {
        var server = new LiveKitServerModel(TimeSpan.Zero, allowPause: true);

        // Real values do not arrive on the dot: a sender's period runs a little long (0.2 % here) and each arrival is a millisecond or two
        // off, which matters to the half second within which a repeat is not counted and to "more than 5 s".
        var random = new Random(1);
        for (long ms = 0; ms <= seconds * 1000; ms += 10)
        {
            if (server.MediaBitrate > 0 || server.ProbeBitrate(ms * 1000) > 0)
            {
                server.Sent(ms * 1000);
            }

            if (ms % intervalMs == 0)
            {
                server.OnRemb(value(ms / 1000.0), (ms * 1002) + random.Next(-1500, 1500));
            }

            if (ms % 100 == 50)
            {
                server.Tick(ms * 1000);
            }
        }

        return server;
    }

    // Seconds after `from` at which the server first sent the size, or null if it never did.
    private static double? When(LiveKitServerModel server, int size, double from) => server.SizeChanges
        .Where(c => c.Size == size && c.At.TotalSeconds >= from)
        .Select(c => (double?)(c.At.TotalSeconds - from))
        .FirstOrDefault();

    private void Write(LiveKitServerModel server)
    {
        output.WriteLine(string.Join(' ', server.SizeChanges.Select(static c => $"{c.At.TotalSeconds:F2}:{c.Size}")));
        output.WriteLine("probes " + string.Join(' ', server.Probes.Select(static p => $"{p.At.TotalSeconds:F2}+{p.Length.TotalSeconds:F2}{(p.Congested ? "c" : "")}")));
    }

    private static Func<double, long> Low(double length, long low = 300_000) => t => t >= 5 && t < 5 + length ? low : High;

    // 50 M, a low value for a time from 5 s on, then eight percent a second.
    private static Func<double, long> ThenRise(double length, long low = 300_000) => t =>
        t < 5 ? High : t < 5 + length ? low : (long)Math.Min(low * Math.Pow(1.08, t - 5 - length), High);

    [Theory]
    [InlineData(0.2)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Q2_ALowValueForAShortTime_ChangesNothing(double length)
    {
        LiveKitServerModel server = Server(200, 60, Low(length));

        Assert.Empty(server.SizeChanges);
    }

    // Measured: the fall 4.8 s after the drop; the largest back 8.6-8.7 s after it for 5 s of the low value, 9.6-9.7 s for 6 s.
    [Theory]
    [InlineData(5, 8.65)]
    [InlineData(6, 9.65)]
    public void Q2_ALowValueForFiveSeconds_IsActedOn(double length, double back)
    {
        LiveKitServerModel server = Server(200, 40, Low(length));

        Write(server);
        Assert.Equal(4.8, When(server, 0, 5)!.Value, 0.1);
        Assert.Equal(back, When(server, 2, 5)!.Value, 0.5);
    }

    // Measured at every 200 ms: the fall after 4.8 s; the middle size 7.0-10.1 s into the rise, the largest 25.0 s into it.
    [Fact]
    public void Q3_AfterAFlatLowValueAndASlowRise_TheSizesComeBackAsMeasured()
    {
        LiveKitServerModel server = Server(200, 50, ThenRise(6));

        Write(server);
        Assert.Equal(4.8, When(server, 0, 5)!.Value, 0.35);
        Assert.InRange(When(server, 1, 11)!.Value, 7.0 - 0.6, 10.1 + 0.6);
        Assert.Equal(25.0, When(server, 2, 11)!.Value, 0.6);
    }

    [Fact]
    public void Q3_AMiddlingValue_TakesTheMiddleSize_AndTheFlatLowOneKeepsTheSmall()
    {
        LiveKitServerModel middle = Server(200, 30, ThenRise(6, 1_200_000));
        LiveKitServerModel stays = Server(200, 35, static t => t < 5 ? High : 300_000);

        Write(middle);
        Write(stays);
        Assert.Equal(4.8, When(middle, 1, 5)!.Value, 0.35);
        Assert.Equal(7.0, When(middle, 2, 11)!.Value, 0.6);
        Assert.Equal(0, Assert.Single(stays.SizeChanges).Size);
    }

    [Theory]
    [InlineData(300_000, false)]
    [InlineData(300_000, true)]
    [InlineData(100_000, false)]
    public void Q4_ALinkSmallFromTheFirstValue_IsNeverNoticed(long value, bool rising)
    {
        LiveKitServerModel server = Server(200, 90, t => rising ? (long)Math.Min(value * Math.Pow(1.08, t), High) : value);

        Assert.Empty(server.SizeChanges);
    }

    // Measured, seconds after the recovery at 12 s, to the largest size. Up to 3 s of each figure is waiting for a probe, and when the first
    // one starts depends on when the server's window has lost the last high value, so these are held to 1 s.
    [Theory]
    [InlineData(100, false, 2.83)]
    [InlineData(200, false, 3.33)]
    [InlineData(100, true, 24.6)]
    [InlineData(200, true, 24.85)]
    public void Q6_TheWayBack_TakesAsLongAsMeasured(int interval, bool rising, double largest)
    {
        LiveKitServerModel server = Server(interval, 60, rising ? ThenRise(7) : Low(7));

        Write(server);
        Assert.Equal(largest, When(server, 2, 12)!.Value, 1.0);
    }

    // Measured with pausing allowed: 100 kbit/s from 8 s pauses the video 4.8-5.4 s later; recovery at once at 23 s resumes and brings the
    // largest within 2 s.
    [Fact]
    public void Q7_AValueUnderTheSmallestSize_PausesTheVideo_AndItResumesWithinTwoSeconds()
    {
        LiveKitServerModel server = Server(200, 40, static t => t >= 8 && t < 23 ? 100_000 : High);

        Write(server);
        Assert.Equal(5.1, When(server, -1, 8)!.Value, 0.4);
        Assert.Equal(1.8, When(server, 2, 23)!.Value, 0.6);
    }

    // Measured (Z0, extra): a value that rises again within a few seconds is never acted on, however often it falls.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AValueThatRisesAgain_IsNeverActedOn(double tooth)
    {
        LiveKitServerModel once = Server(200, 60, t => t < 5 ? High : t < 5 + tooth ? 1_000_000 : (long)Math.Min(1_000_000 * Math.Pow(1.08, t - 5 - tooth), High));
        LiveKitServerModel teeth = Server(200, 60, static t => t < 5 || t >= 29 ? High : (long)(1_000_000 * Math.Pow(1.08, (t - 5) % 3)));

        Assert.Empty(once.SizeChanges);
        Assert.Empty(teeth.SizeChanges);
    }

    private static Func<double, long> Falling(int interval, double until) => t =>
        t < 5 ? High : t < until ? (long)(300_000 * Math.Pow(0.995, Math.Round((t - 5) * 1000 / interval))) : High;

    // Z2's runs on a real server that may pause, 100 kbit/s: one value repeated leaves the video stopped; fifteen falling values leave the
    // server judging the path congested for more than the 5 s after which it starts its estimation over, so it resumes at the largest size
    // 7.4 s after the drop. Twelve values that by turns dip 16 bit/s under the last one and return to it push the higher ones out of the server's
    // window: the video stays stopped.
    [Fact]
    public void FallingValuesThatPauseTheVideo_HaveTheServerStartOver_AndSendTheLargestAgain()
    {
        LiveKitServerModel flat = Server(200, 25, static t => t < 5 ? High : 100_000);
        LiveKitServerModel falling = Server(100, 25, static t => t < 5 ? High : (long)(100_000 * Math.Pow(0.995, Math.Min(Math.Round((t - 5) * 10), 14))));

        long level = (long)(100_000 * Math.Pow(0.995, 14));
        LiveKitServerModel settled = Server(100, 25, t =>
        {
            int i = (int)Math.Round((t - 5) * 10);
            return t < 5 ? High : i < 15 ? (long)(100_000 * Math.Pow(0.995, i)) : i is >= 20 and < 32 && i % 2 == 0 ? level - 16 : level;
        });

        Write(flat);
        Write(falling);
        Write(settled);
        Assert.Equal(-1, Assert.Single(flat.SizeChanges).Size);
        Assert.Equal(-1, Assert.Single(settled.SizeChanges).Size);
        Assert.Equal(-1, falling.SizeChanges[0].Size);
        Assert.Equal(7.0, When(falling, 2, 5)!.Value, 0.8);
    }

    // Z2's runs on the real server: values half a percent apart are acted on after 2.0 s at every 200 ms and 1.0 s at every 100 ms, and a
    // second of them changes nothing; one value repeated every 100 ms takes 4.7-4.9 s.
    [Theory]
    [InlineData(200, 2.0)]
    [InlineData(100, 1.0)]
    public void FallingValues_AreActedOnAsSoonAsTwelveHaveCome(int interval, double fall)
    {
        LiveKitServerModel server = Server(interval, 12, Falling(interval, 12));
        LiveKitServerModel dip = Server(interval, 30, Falling(interval, 6));
        LiveKitServerModel flat = Server(100, 12, static t => t < 5 ? High : 300_000);

        Write(server);
        Assert.Equal(fall, When(server, 0, 5)!.Value, 0.15);
        Assert.Empty(dip.SizeChanges);
        Assert.Equal(4.8, When(flat, 0, 5)!.Value, 0.3);
    }
}
