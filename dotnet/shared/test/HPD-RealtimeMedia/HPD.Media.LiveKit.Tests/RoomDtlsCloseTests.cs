#nullable enable

using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

public sealed partial class RoomReconnectionTests
{
    /// <summary>
    /// The SFU closes DTLS (its disposal sends close_notify): the room treats it as lost media and recovers with a resume at once,
    /// not after ICE consent expires (V-S2 design section 7).
    /// </summary>
    [Fact]
    public async Task PeerDtlsClose_IsMediaLoss_AndStartsRecoveryWithoutWaitingForConsent()
    {
        (RoomHarness harness, _, _) = await JoinWithTrackAsync(o => o with { ResumeAfter = TimeSpan.FromMilliseconds(300) });
        await using RoomHarness owned = harness;

        await harness.Sfu.DisposeAsync();

        // ICE consent takes tens of seconds to expire; the close arrives in milliseconds.
        LiveKitMediaStateChangedEvent down = await harness.NextEventAsync<LiveKitMediaStateChangedEvent>(e => e.State == WebRtcPeerConnectionState.Disconnected, TimeSpan.FromSeconds(3));
        Assert.NotNull(down);
        FakeSignalSession resumed = await harness.NextSessionAsync(TimeSpan.FromSeconds(5));
        Assert.True(resumed.Join.Reconnect);
        Assert.Equal(ReconnectReason.RrPublisherFailed, resumed.Join.ReconnectReason);
    }
}
