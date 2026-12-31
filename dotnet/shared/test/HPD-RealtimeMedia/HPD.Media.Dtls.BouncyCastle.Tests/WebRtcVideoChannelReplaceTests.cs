#nullable enable

using HPD.Buffers;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The sender of an <see cref="RtpVideoChannel"/> replaced, as when a browser call's video moves to another section: the
/// picture goes on to the new sender without being written again.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    [Fact]
    public async Task AStillPicture_GoesOnToTheSenderThatReplacesItsOwn()
    {
        await using ReplaceRig rig = await ReplaceRig.CreateAsync();
        rig.Call.Camera.SetSendPaused(VideoPause.Requested, false);
        await rig.SendOnAsync(0);
        Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(5)));
        await rig.SeenAsync(0, 5);

        await rig.SendOnAsync(1);
        await rig.SeenAsync(1, 5);

        // Counted once as written, never as skipped.
        VideoSourceStatistics source = rig.Call.Video.Statistics.Outbound.Source;
        Assert.Equal((1L, 0L), (source.Frames, source.SkippedFrames));

        // And again, from the pipeline that only ever sent it again.
        await rig.SendOnAsync(2);
        await rig.SeenAsync(2, 5);
        await rig.CloseAsync();
    }

    [Fact]
    public async Task APicture_IsNotShownAgain_OnASenderThatComesAfterATimeWithNone()
    {
        await using ReplaceRig rig = await ReplaceRig.CreateAsync();
        await rig.SendOnAsync(0);
        Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(5)));
        await rig.SeenAsync(0, 5);

        await rig.Channel.UpdateAsync(null, null);
        await rig.SendOnAsync(1);
        Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(8)));
        await rig.SeenAsync(1, 8);

        Assert.DoesNotContain((byte)5, rig.Marks(1));
        await rig.CloseAsync();
    }

    [Fact]
    public async Task APicture_OnItsWayToANewSender_IsDroppedWhenTheSectionGoesAway()
    {
        await using ReplaceRig rig = await ReplaceRig.CreateAsync();
        await rig.SendOnAsync(0);
        Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(5)));
        await rig.SeenAsync(0, 5);

        // The section goes before the picture has reached the sender that replaced the first one.
        Task replaced = rig.SendOnAsync(1);
        Task gone = rig.Channel.UpdateAsync(null, null);
        Task back = rig.SendOnAsync(2);
        await Task.WhenAll(replaced, gone, back);

        // Given back, not held by any pipeline for a repeat.
        await UntilPictureAsync(() => rig.AllReturned);
        await rig.CloseAsync();
    }

    [Fact]
    public async Task ReplacingSenders_WhileFramesAreWritten_NeverShowsAnOlderPictureAfterANewer_AndReturnsEveryFrame()
    {
        await using ReplaceRig rig = await ReplaceRig.CreateAsync();
        await rig.SendOnAsync(0);
        byte mark = 0;
        for (int round = 1; round < ReplaceRig.Sections; round++)
        {
            Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(++mark)));
            Task replaced = rig.SendOnAsync(round);
            Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(++mark)));
            await replaced;
            await rig.SeenAsync(round, mark);
            Assert.Equal(rig.Marks(round).Order(), rig.Marks(round));
        }

        await rig.CloseAsync();
    }

    [Theory]
    [InlineData("disposed")]
    [InlineData("ended")]
    [InlineData("start failed")]
    public async Task AReplacement_ThatCannotGoOn_StillReturnsThePicture(string how)
    {
        await using ReplaceRig rig = await ReplaceRig.CreateAsync();
        await rig.SendOnAsync(0);
        Assert.True(rig.Call.Video.Outbound.TryWrite(rig.Picture(5)));
        await rig.SeenAsync(0, 5);

        switch (how)
        {
            case "disposed":
                Task replaced = rig.SendOnAsync(1);
                await rig.Channel.DisposeAsync();
                await replaced;
                break;
            case "ended":
                Task over = rig.SendOnAsync(1);
                await rig.Call.HangUpAsync();
                await over;
                break;
            default:
                // An audio sender: the pipeline refuses it as it starts.
                await rig.SendOnAudioAsync();
                await UntilPictureAsync(() => !rig.Call.Video.State.CanSend);
                break;
        }

        await rig.CloseAsync();
    }

    private static async Task UntilPictureAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold.");
            await Task.Delay(20);
        }
    }

    // Two connected peers with several video sections; a channel sends on one of them at a time.
    private sealed class ReplaceRig : IAsyncDisposable
    {
        public const int Sections = 6;

        private static readonly VideoFrameFormat Shape = new() { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 240 };

        private readonly FakeVideoCodecs codecs = new();
        private readonly List<BrowserPeer.Received> seen = [];
        private readonly List<VideoPipeline> receiving = [];
        private WebRtcPeerConnection offerer = null!;
        private WebRtcPeerConnection answerer = null!;
        private int rented;
        private int returned;

        public WebRtcCallVideoReceiveTests.ChannelCall Call { get; } = new();

        public RtpVideoChannel Channel { get; private set; } = null!;

        public static async Task<ReplaceRig> CreateAsync()
        {
            var rig = new ReplaceRig
            {
                offerer = WebRtcPeerConnection.Create(VideoOptions(Vp8)),
                answerer = WebRtcPeerConnection.Create(VideoOptions(Vp8))
            };
            for (int i = 0; i < Sections; i++)
            {
                AddVideo(rig.offerer);
            }

            Add(rig.offerer);
            await NegotiateAsync(rig.offerer, rig.answerer);
            await Task.WhenAll(rig.offerer.WaitForConnectedAsync(), rig.answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
            for (int i = 0; i < Sections; i++)
            {
                WebRtcTransceiver transceiver = rig.answerer.Transceivers[i];
                var received = new BrowserPeer.Received();
                rig.seen.Add(received);
                rig.receiving.Add(VideoPipeline.Start(new VideoPipelineOptions
                {
                    Receiver = transceiver.Receiver,
                    MediaMap = Map(transceiver),
                    Codecs = rig.codecs,
                    InboundSink = received
                }));
            }

            rig.Channel = new RtpVideoChannel(
                rig.Call.Camera,
                new RtpVideoOptions { Codecs = rig.codecs },
                RtpVideoRole.Camera,
                new RtpVideoBudget(null),
                new RtpCaptureTimeline(TimeProvider.System),
                TimeProvider.System);
            rig.Channel.Start();
            return rig;
        }

        public Task SendOnAsync(int section)
        {
            WebRtcTransceiver transceiver = offerer.Transceivers[section];
            return Channel.UpdateAsync((Map(transceiver), transceiver.Sender), null);
        }

        public Task SendOnAudioAsync() =>
            Channel.UpdateAsync((Map(offerer.Transceivers[0]), offerer.Transceivers[Sections].Sender), null);

        public byte[] Marks(int section) => seen[section].Marks;

        public bool AllReturned => Volatile.Read(ref returned) == Volatile.Read(ref rented);

        public Task SeenAsync(int section, byte mark) => UntilPictureAsync(() => seen[section].Marks.Contains(mark));

        public OwnedVideoFrame Picture(byte mark)
        {
            var lease = new Lease(this, new byte[Shape.ByteLength]);
            lease.Memory.Span.Fill(mark);
            Interlocked.Increment(ref rented);
            return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(Shape, lease.Memory), Lease = lease };
        }

        // Ends the channel and the call: every picture has come back, once.
        public async Task CloseAsync()
        {
            await Channel.DisposeAsync();
            await Call.DisposeAsync();
            await UntilPictureAsync(() => AllReturned);
        }

        public async ValueTask DisposeAsync()
        {
            await Channel.DisposeAsync();
            await Call.DisposeAsync();
            foreach (VideoPipeline pipeline in receiving)
            {
                await pipeline.DisposeAsync();
            }

            await offerer.DisposeAsync();
            await answerer.DisposeAsync();
        }

        private static RtpVideoMediaMap Map(WebRtcTransceiver transceiver)
        {
            WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
            return RtpVideoChannel.CreateMediaMap(
                negotiated.LocalSection, negotiated.RemoteSection, negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
                negotiated.Direction, transceiver.Mid, negotiated.Generation)!;
        }

        private sealed class Lease(ReplaceRig owner, byte[] buffer) : IByteBufferLease
        {
            private int disposed;

            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                Assert.Equal(0, Interlocked.Exchange(ref disposed, 1));
                Interlocked.Increment(ref owner.returned);
            }
        }
    }
}
