#nullable enable

using System.Diagnostics;
using System.Net;
using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>The peer's DTLS close ends a WebRTC call as a remote hang-up (V-S2 design section 7), as a closed browser tab does.</summary>
public sealed class WebRtcCallDtlsCloseTests
{
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200)
    };

    [Fact]
    public async Task PeerCloseNotify_EndsTheCallAsARemoteHangUp_AndNoFailure()
    {
        WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(CallState.Connected, answerer.State);

        var clock = Stopwatch.StartNew();
        Task disposing = offerer.DisposeAsync().AsTask();
        await answerer.WaitForEndAsync().WaitAsync(CloseDeadline);

        Assert.True(clock.Elapsed < CloseDeadline, $"took {clock.Elapsed}");
        await disposing.WaitAsync(Timeout);
        Assert.Equal(CallState.Closed, answerer.State);
        Assert.Equal(CallEnd.RemoteHungUp, answerer.End);
        Assert.Null(answerer.Failure);
    }

    [Fact]
    public async Task LocalHangUp_EndsTheCallAsHungUp_NotAsARemoteHangUp()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        await answerer.HangUpAsync();

        Assert.Equal(CallEnd.HungUp, answerer.End);
        Assert.Null(answerer.Failure);
    }
}
