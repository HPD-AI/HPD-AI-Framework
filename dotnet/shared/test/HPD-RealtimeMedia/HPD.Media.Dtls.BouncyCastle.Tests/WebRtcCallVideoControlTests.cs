#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using HPD.Media.Sctp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The control channel of a call with video, as a page sees it (V-S6 design section 7.1): the data channel <c>hpd</c> with
/// stream id 100, its message in both directions, and what the call says of the pictures it sends (V-S8 design section 4.2).
/// </summary>
public sealed class WebRtcCallVideoControlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(ILoggerFactory? logs = null) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs() },
        LoggerFactory = logs
    };

    [Fact]
    public async Task TheCallSaysWhatItWants_FirstAsTheChannelOpens_AndThenEachNewerWish()
    {
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        await control.OpenedAsync();

        // Nobody reads yet, so neither picture is wanted.
        await UntilAsync(() => control.Received.Count >= 2);
        Assert.Equal(
            [
                """{"type":"video-request","source":"camera","paused":true}""",
                """{"type":"video-request","source":"screen","paused":true}""",
            ],
            control.Received);

        await WebRtcCallVideoTests.ReadOnceAsync(call.Video);
        await UntilAsync(() => control.Received.Count >= 3);
        Assert.Equal("""{"type":"video-request","source":"camera","paused":false}""", control.Received.Last());

        call.Video.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 640, MaxHeight = 360, MaxFrameRate = 12.5 };
        await UntilAsync(() => control.Received.Count >= 4);
        Assert.Equal(
            """{"type":"video-request","source":"camera","maxWidth":640,"maxHeight":360,"maxFrameRate":12.5,"paused":false}""",
            control.Received.Last());

        // Far more changes than the channel may carry in a second: the last one arrives, and few before it.
        for (int i = 1; i <= 200; i++)
        {
            call.Screen.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 100 + i };
        }

        await UntilAsync(() => control.Received.Last() == """{"type":"video-request","source":"screen","maxWidth":300,"paused":true}""");
        Assert.InRange(control.Received.Count, 5, 7);
    }

    [Fact]
    public async Task AnEndedPicture_IsSaidNumbered_AndSoIsTheNextOne_AlsoToAChannelThatOpensLater()
    {
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options());
        VideoFrame picture = WebRtcCallVideoTests.Picture(1);

        // Ended before the channel is open: said as it opens.
        Assert.True(call.Video.Outbound.TryWrite(picture));
        call.Video.EndPicture();
        await peer.ConnectedAsync();
        await control.OpenedAsync();
        await UntilAsync(() => Pictures(control).Length >= 1);
        Assert.Equal(["""{"type":"video-picture","source":"camera","number":1,"ended":true}"""], Pictures(control));

        Assert.True(call.Video.Outbound.TryWrite(picture));
        await UntilAsync(() => Pictures(control).Length >= 2);
        Assert.Equal("""{"type":"video-picture","source":"camera","number":2,"ended":false}""", Pictures(control)[1]);

        // Many changes at once: the last one arrives, numbered higher than all before it, and few messages with it.
        for (int i = 0; i < 100; i++)
        {
            call.Video.EndPicture();
            Assert.True(call.Video.Outbound.TryWrite(picture));
        }

        call.Video.EndPicture();
        await UntilAsync(() => Pictures(control)[^1] == """{"type":"video-picture","source":"camera","number":203,"ended":true}""");
        Assert.InRange(Pictures(control).Length, 3, 6);

        static string[] Pictures(ControlPeer control) =>
            [.. control.Received.Where(message => message.Contains("video-picture", StringComparison.Ordinal))];
    }

    [Fact]
    public async Task WhatThePageAsks_IsThePeersRequestInTheState()
    {
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        await control.OpenedAsync();
        Assert.Same(VideoReceiveRequest.Full, call.Video.State.PeerRequest);

        await control.SendAsync("""{"type":"video-request","source":"camera","maxWidth":320,"maxHeight":180,"maxFrameRate":15}""");
        await UntilAsync(() => call.Video.State.PeerRequest != VideoReceiveRequest.Full);
        Assert.Equal(new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 15 }, call.Video.State.PeerRequest);

        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true}""");
        await UntilAsync(() => call.Video.State.PeerRequest.IsPaused);
        Assert.Equal(VideoPause.Requested, call.Video.State.SendPause);

        await control.SendAsync("""{"type":"video-request","source":"camera"}""");
        await UntilAsync(() => call.Video.State.PeerRequest == VideoReceiveRequest.Full);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
    }

    [Fact]
    public async Task WhatThePageAsks_IsFollowed_AndWhatIsNotARequestIsIgnored()
    {
        var logs = new CapturingLoggerFactory();
        await using var peer = new BrowserPeer(data: true);
        WebRtcTransceiver camera = peer.AddVideo();
        peer.AddScreen();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options(logs));
        await peer.ConnectedAsync();
        await control.OpenedAsync();
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);

        // Before the first picture there is: it is kept for it.
        await control.SendAsync("""{"type":"video-request","source":"camera","maxWidth":160,"later":{"a":[1,"paused"]},"maxFrameRate":null}""");
        await control.SendAsync("""{"type":"something-else","source":"camera","paused":true}""");
        await control.SendAsync("""{"type":"video-request","source":"microphone","paused":true}""");
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true""");
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true} {}""");
        await control.SendAsync("[]");

        // Half a surrogate pair, in a name and in a value.
        await control.SendAsync("""{"\uD800":1,"type":"video-request","source":"camera","paused":true}""");
        await control.SendAsync("""{"type":"\uD800","source":"camera","paused":true}""");
        await control.SendAsync("""{"type":"video-request","source":"\uD800","paused":true}""");
        await control.SendAsync("");
        string padding = new('x', 1024);
        await control.SendAsync($$"""{"type":"video-request","source":"camera","paused":true,"pad":"{{padding}}"}""");

        // A screen request behind them says that all of them have been read.
        await control.SendAsync("""{"type":"video-request","source":"screen","paused":true}""");
        await UntilAsync(() => call.Screen.State.SendPause == VideoPause.Requested);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
        Assert.Empty(logs.WithId(5065));

        await using var sending = new Sending(call.Video);
        await UntilAsync(() => seen.Marks.Length >= 1);
        Assert.Equal(160, call.Video.Statistics.Outbound.Encodings[0].Width);
        Assert.Equal(120, call.Video.Statistics.Outbound.Encodings[0].Height);

        // Values outside their bounds count as not set, and are said once.
        await control.SendAsync("""{"type":"video-request","source":"camera","maxWidth":8,"maxHeight":120,"maxFrameRate":1000}""");
        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].Width == 160 && logs.WithId(5065).Count == 1);
        await control.SendAsync("""{"type":"video-request","source":"camera","maxWidth":"wide","paused":1}""");
        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].Width == 320);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
        CapturedLog ignored = Assert.Single(logs.WithId(5065));
        Assert.DoesNotContain("wide", ignored.AllText, StringComparison.Ordinal);

        // Paused and back, twice at once.
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true}""");
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true}""");
        await UntilAsync(() => call.Video.State.SendPause == VideoPause.Requested);
        long written = call.Video.Statistics.Outbound.Source.Frames;
        await UntilAsync(() => call.Video.Statistics.Outbound.Source.Frames >= written + 5);
        long encoded = call.Video.Statistics.Outbound.Encodings[0].Frames;
        written = call.Video.Statistics.Outbound.Source.Frames;
        await UntilAsync(() => call.Video.Statistics.Outbound.Source.Frames >= written + 25);
        Assert.Equal(encoded, call.Video.Statistics.Outbound.Encodings[0].Frames);

        await control.SendAsync("""{"type":"video-request","source":"camera"}""");
        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].Frames >= encoded + 5);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
    }

    [Fact]
    public async Task APictureThatStandsStill_IsSentAgainAsAKeyframe_WhenThePageResumes()
    {
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        peer.AddScreen();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        await control.OpenedAsync();

        await using (new Sending(call.Video))
        {
            await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].Frames >= 3);
            await control.SendAsync("""{"type":"video-request","source":"camera","paused":true}""");
            await UntilAsync(() => call.Video.State.SendPause == VideoPause.Requested);
        }

        long keyframes = call.Video.Statistics.Outbound.Encodings[0].KeyFrames;
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":false}""");

        await UntilAsync(() => call.Video.Statistics.Outbound.Encodings[0].KeyFrames > keyframes);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public async Task MoreThanTwentyMessagesInASecond_CloseTheChannel_AndWhatItAskedEnds(int messages, bool closes)
    {
        var logs = new CapturingLoggerFactory();
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        peer.AddScreen();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options(logs));
        await peer.ConnectedAsync();
        await control.OpenedAsync();
        await control.SendAsync("""{"type":"video-request","source":"camera","paused":true}""");
        await UntilAsync(() => call.Video.State.SendPause == VideoPause.Requested);

        // Ones that say nothing count as well.
        for (int i = 2; i < messages; i++)
        {
            await control.SendAsync("{}");
        }

        await control.SendAsync("""{"type":"video-request","source":"screen","paused":true}""");
        if (closes)
        {
            await control.Channel.WaitForClosedAsync().WaitAsync(Timeout);
            await UntilAsync(() => call.Video.State.SendPause == VideoPause.None);
            Assert.Single(logs.WithId(5066));
        }
        else
        {
            await UntilAsync(() => call.Screen.State.SendPause == VideoPause.Requested);
            Assert.Equal(DataChannelState.Open, control.Channel.State);
            Assert.Empty(logs.WithId(5066));
        }

        Assert.Equal(CallState.Connected, call.State);
    }

    [Fact]
    public async Task APageWithoutTheChannel_IsSentThePictureAsBefore()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        BrowserPeer.Received seen = peer.ReceiveVideo(camera);
        Assert.DoesNotContain("m=application", call.LocalDescription.Sdp, StringComparison.Ordinal);

        await using var sending = new Sending(call.Video);
        await UntilAsync(() => seen.Marks.Length >= 1 && call.Video.Statistics.Outbound.Encodings[0].Frames >= 25);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
    }

    [Fact]
    public async Task TheDataSectionComesWithVideo_AlsoLater_AndAnAudioOfferHasNone()
    {
        await using var peer = new BrowserPeer(data: true);
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();

        // A page's own data channel on an audio call is refused, as by a call without video.
        Assert.Contains("\r\nm=application 0 ", call.LocalDescription.Sdp, StringComparison.Ordinal);

        ControlPeer control = ControlPeer.Open(peer.Connection);
        peer.AddVideo();
        await peer.OfferAsync();
        Assert.DoesNotContain("\r\nm=application 0 ", peer.Answer, StringComparison.Ordinal);
        Assert.Contains("\r\nm=application ", peer.Answer, StringComparison.Ordinal);
        await UntilAsync(() => control.Received.Count >= 2);
    }

    [Theory]
    [InlineData("\"maxWidth\":16,\"maxHeight\":8192,\"maxFrameRate\":0.1", false)]
    [InlineData("\"maxWidth\":8192,\"maxHeight\":16,\"maxFrameRate\":120", false)]
    [InlineData("\"maxWidth\":15", true)]
    [InlineData("\"maxWidth\":8193", true)]
    [InlineData("\"maxHeight\":15", true)]
    [InlineData("\"maxHeight\":8193", true)]
    [InlineData("\"maxFrameRate\":0.09", true)]
    [InlineData("\"maxFrameRate\":121", true)]
    public async Task AValueOutsideItsBounds_IsIgnoredAndSaid(string values, bool outside)
    {
        var logs = new CapturingLoggerFactory();
        await using var peer = new BrowserPeer(data: true);
        peer.AddVideo();
        peer.AddScreen();
        ControlPeer control = ControlPeer.Open(peer.Connection);
        WebRtcCall call = await peer.OfferAsync(Options(logs));
        await peer.ConnectedAsync();
        await control.OpenedAsync();

        await control.SendAsync($$"""{"type":"video-request","source":"camera",{{values}}}""");
        await control.SendAsync("""{"type":"video-request","source":"screen","paused":true}""");
        await UntilAsync(() => call.Screen.State.SendPause == VideoPause.Requested);
        Assert.Equal(outside ? 1 : 0, logs.WithId(5065).Count);
    }

    [Fact]
    public async Task AnOfferOfAConnection_HasTheDataSectionOnlyOnceItHasVideo()
    {
        await using var peer = new BrowserPeer(data: true, dataWithVideo: true);
        peer.AddAudio();
        await peer.Connection.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        Assert.DoesNotContain("m=application", (await peer.Connection.CreateOfferAsync()).Description.Sdp, StringComparison.Ordinal);
        Assert.True(await peer.Connection.RollbackLocalOfferAsync());

        peer.AddVideo();
        Assert.Contains("\r\nm=application ", (await peer.Connection.CreateOfferAsync()).Description.Sdp, StringComparison.Ordinal);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold.");
            await Task.Delay(20);
        }
    }

    // Writes a picture every 40 ms until disposed.
    private sealed class Sending : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task writing;

        public Sending(CallVideo video) => writing = Task.Run(async () =>
        {
            VideoFrame picture = WebRtcCallVideoTests.Picture(1);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
            while (!stop.IsCancellationRequested)
            {
                video.Outbound.TryWrite(picture);
                await timer.WaitForNextTickAsync();
            }
        });

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing;
            stop.Dispose();
        }
    }
}

/// <summary>The page's end of the control channel: what it sends, and the messages that reached it.</summary>
internal sealed class ControlPeer
{
    private readonly ConcurrentQueue<string> received = new();

    private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ControlPeer(Task<DataChannel> opening) => _ = ReadAsync(opening);

    public DataChannel Channel { get; private set; } = null!;

    public IReadOnlyCollection<string> Received => received;

    /// <summary>
    /// Creates the channel as a page does, before it offers, so that nothing sent on it arrives before there is somebody to
    /// take it. It opens once the two sides have a data section.
    /// </summary>
    public static ControlPeer Open(WebRtcPeerConnection connection) =>
        new(connection.OpenDataChannelAsync(new DataChannelOptions { Id = 100, Label = "hpd" }).AsTask());

    public Task OpenedAsync() => open.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public ValueTask SendAsync(string message) => Channel.SendAsync(message);

    private async Task ReadAsync(Task<DataChannel> opening)
    {
        try
        {
            Channel = await opening;
            open.TrySetResult();
            await foreach (DataChannelMessage message in Channel.ReadAsync())
            {
                received.Enqueue(Encoding.UTF8.GetString(message.Data.Span));
            }
        }
        catch (Exception ex)
        {
            open.TrySetException(ex);
        }
    }
}
