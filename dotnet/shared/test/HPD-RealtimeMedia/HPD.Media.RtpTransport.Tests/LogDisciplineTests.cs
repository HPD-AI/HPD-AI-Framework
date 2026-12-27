#nullable enable

using HPD.Media.Congestion.Simulation;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The log rule of the transport and the congestion package (design section 10): state changes only, never per packet, never payloads. A minute of fake time with
/// video, a capacity drop, a feedback blackout and a recovery sends thousands of packets and hundreds of feedback reports; the log holds a few dozen events, every one
/// from the owned id ranges.
/// </summary>
public sealed class LogDisciplineTests(ITestOutputHelper output)
{
    [Fact]
    public void AMinuteOfMedia_LogsOnlyStateChanges_FromTheOwnedIdRanges()
    {
        var logs = new CapturingLoggerFactory();
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            QueueLimit = TimeSpan.FromMilliseconds(150),
            CapacitySteps = [new CapacityStep(TimeSpan.FromSeconds(15), 600_000), new CapacityStep(TimeSpan.FromSeconds(40), 3_000_000)],
            FeedbackBlackouts = [new Blackout(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(29))],
            RandomLoss = 0.01,
            LoggerFactory = logs
        });

        sim.RunUntil(TimeSpan.FromSeconds(60));

        CapturedLog[] events = [.. logs.Logs];
        IGrouping<int, CapturedLog>[] byId = [.. events.GroupBy(static e => e.Id.Id).OrderBy(static g => g.Key)];
        output.WriteLine($"{sim.MediaPacketsSent} RTP packets and {sim.Receiver.Statistics.FeedbackPacketsSent} feedback packets sent; {events.Length} log events: {string.Join(", ", byId.Select(static g => $"{g.Key} x{g.Count()}"))}");
        Assert.True(sim.MediaPacketsSent > 3000);
        Assert.True(events.Length * 20 < sim.MediaPacketsSent, $"{events.Length} events over {sim.MediaPacketsSent} packets");
        Assert.All(byId, static g => Assert.True(g.Key is >= 5800 and <= 5899 || g.Key is >= 7000 and <= 7049, $"event {g.Key} is outside the owned ranges"));

        // Nothing the transport writes at a level above Debug happens in a healthy minute, and an event that can repeat does not repeat per packet.
        Assert.DoesNotContain(events, static e => e.Level >= LogLevel.Warning && e.Id.Id != 5851);
        Assert.All(byId, g => Assert.True(g.Count() <= 150, $"event {g.Key} was written {g.Count()} times"));

        // Payload bytes and keys are never in a message: an SSRC, a rate and a duration are the most any message carries.
        Assert.DoesNotContain(events, static e => e.Message.Contains("System.Byte", StringComparison.Ordinal) || e.Message.Contains("0x", StringComparison.Ordinal));
    }
}
