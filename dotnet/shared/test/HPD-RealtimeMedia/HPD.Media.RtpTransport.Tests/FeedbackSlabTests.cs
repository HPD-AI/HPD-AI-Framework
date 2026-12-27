#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The feedback slab (32 buffers) under the heaviest steady load the account lets through, and its visible drop count.</summary>
public sealed class FeedbackSlabTests
{
    private static byte[] BigNack() => Wire.Nack(Wire.LocalSsrc, Wire.PeerSsrc, Enumerable.Range(0, 280).Select(static i => (ushort)(i * 3)).ToArray());

    private static async Task DriveAsync(FeedbackKit kit, int milliseconds, bool settle)
    {
        for (int ms = 0; ms < milliseconds; ms += 10)
        {
            kit.ReceivePacket((ushort)(ms / 10 + 1000), (ushort)(ms / 10 + 1000));
            if (ms % 100 == 0)
            {
                kit.Transport.ReceiveFeedback.TryEnqueue(EarlyFeedbackClass.Nack, BigNack());
            }

            if (ms % 1000 == 0)
            {
                kit.Transport.Rtcp.SendReport();
            }

            kit.Time.Advance(TimeSpan.FromMilliseconds(10));
            if (settle && ms % 100 == 90)
            {
                await kit.SettleAsync();
            }
        }
    }

    [Fact]
    public async Task SteadyWorstCase_100msFeedbackPlusNackBurstsPlusXr_NeedsFewBuffers_AndDropsNothing()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true, sessionBandwidth: 1_000_000);
        kit.ReceivePlain(1);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();

        await DriveAsync(kit, 5000, settle: true);
        await kit.SettleAsync();

        Assert.Equal(0, kit.Transport.Statistics.FeedbackPacketsDropped);
        Assert.InRange(kit.Transport.FeedbackBuffersCreated, 1, 12);
    }

    [Fact]
    public async Task APathStalledForOneAndAHalfSeconds_DropsNothing_AtTheAccountsLimit()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        kit.ReceivePlain(1);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;

        await DriveAsync(kit, 1500, settle: false);

        Assert.Equal(0, kit.Transport.Statistics.FeedbackPacketsDropped);
        Assert.True(kit.Transport.FeedbackBuffersCreated <= 32);
        gate.SetResult();
        await kit.SettleAsync();
    }

    [Fact]
    public async Task APathStalledLongerThanTheSlabCovers_CountsEveryDroppedFeedback()
    {
        await using FeedbackKit kit = FeedbackKit.Create(reducedSize: true);
        kit.ReceivePlain(1);
        kit.Transport.Rtcp.SendReport();
        await kit.SettleAsync();
        var gate = new TaskCompletionSource();
        kit.Path.SendGate = gate.Task;

        await DriveAsync(kit, 8000, settle: false);

        Assert.True(kit.Transport.Statistics.FeedbackPacketsDropped > 0);
        Assert.Equal(32, kit.Transport.FeedbackBuffersCreated);
        gate.SetResult();
        await kit.SettleAsync();
    }
}
