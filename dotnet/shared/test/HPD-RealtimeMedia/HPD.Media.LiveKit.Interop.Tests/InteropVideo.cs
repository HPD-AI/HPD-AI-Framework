#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Calls.LiveKit;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>The video of HPD's own room client as a participant: joining to watch, publishing, and what arrives.</summary>
internal static class InteropVideo
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>Joins with video codecs, subscribing to what agents publish.</summary>
    public static Task<InteropParticipant> JoinAsync(
        Uri url, string room, string identity, ITestOutputHelper output, bool relayOnly = false, bool screenSound = false) =>
        InteropParticipant.JoinAsync(url, room, identity, output, options =>
        {
            var agent = new LiveKitTrackSubscription { Participants = p => p.Kind == LiveKitParticipantKind.Agent };
            return options with
            {
                PeerConnection = options.PeerConnection with
                {
                    FormatRules = options.PeerConnection.FormatRules.With(VideoSdpFormatRules.Default),
                    Codecs = new RtpCodecCapabilities
                    {
                        Audio = InteropParticipant.OpusOnly,
                        Video = LiveKitMedia.VideoCapabilities(RealtimeMediaDefaults.Video)
                    },
                    IcePolicy = relayOnly ? IceGatheringPolicy.RelayOnly : options.PeerConnection.IcePolicy
                },
                Subscriptions = new LiveKitSubscriptions
                {
                    Audio = screenSound ? agent with { Sources = [LiveKitTrackSource.Microphone, LiveKitTrackSource.ScreenShareAudio] } : agent,
                    Video = agent
                }
            };
        });

    public static RtpVideoMediaMap Map(WebRtcTransceiver transceiver)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        return HPD.Calls.Rtp.RtpVideoChannel.CreateMediaMap(
            negotiated.LocalSection, negotiated.RemoteSection, negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
            negotiated.Direction, transceiver.Mid, negotiated.Generation)!;
    }

    public static async Task UntilAsync(Func<bool> condition, string because, TimeSpan? within = null)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < (within ?? Timeout), because);
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// A moving picture of blocks: enough that a size uses its bitrate, the same from run to run.
    /// </summary>
    public static VideoFrame[] Moving(int width, int height, int count = 30)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
        var frames = new VideoFrame[count];
        var random = new Random(7);
        int block = Math.Max(width / 80, 4);
        byte[] blocks = new byte[(width / block + 1 + count) * (height / block + 1)];
        random.NextBytes(blocks);
        int across = width / block + 1 + count;
        for (int f = 0; f < count; f++)
        {
            byte[] data = new byte[format.ByteLength];
            data.AsSpan().Fill(128);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    data[y * width + x] = blocks[y / block * across + x / block + f];
                }
            }

            frames[f] = VideoFrame.CreateContiguous(format, data);
        }

        return frames;
    }

    /// <summary>Writes the pictures in turn, <paramref name="rate"/> a second, until cancelled.</summary>
    public static async Task WriteAsync(IVideoFrameSink sink, VideoFrame[] pictures, CancellationToken cancellationToken, int rate = 25)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / rate));
        int next = 0;
        try
        {
            do
            {
                sink.TryWrite(pictures[next++ % pictures.Length]);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Counts the pictures that a sink takes.</summary>
    public sealed class Counted(IVideoFrameSink sink) : IVideoFrameSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public bool TryWrite(in VideoFrame frame)
        {
            if (!sink.TryWrite(frame))
            {
                return false;
            }

            Interlocked.Increment(ref count);
            return true;
        }
    }

    /// <summary>One picture that arrived.</summary>
    public readonly record struct Arrived(long At, int Width, int Height, byte Luma = 0, TimeSpan? CaptureTime = null);

    /// <summary>What arrives of one video, with the time of each picture.</summary>
    public sealed class Sink : IOwnedVideoFrameSink
    {
        private readonly ConcurrentQueue<Arrived> arrived = new();
        private int count;
        private volatile byte luma;
        private volatile int width;

        public int Count => Volatile.Read(ref count);

        public byte Luma => luma;

        /// <summary>Gets the width of the last picture.</summary>
        public int Width => width;

        public IReadOnlyList<Arrived> All => [.. arrived];

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            using (frame)
            {
                luma = frame.Frame.Y.Data.Span[0];
                width = frame.Frame.Format.Width;
                arrived.Enqueue(new Arrived(
                    Stopwatch.GetTimestamp(), frame.Frame.Format.Width, frame.Frame.Format.Height, frame.Frame.Y.Data.Span[0],
                    frame.Frame.CaptureTime));
                Interlocked.Increment(ref count);
            }

            return true;
        }

        /// <summary>The longest time without a picture between <paramref name="from"/> and <paramref name="to"/>.</summary>
        public TimeSpan LongestGap(long from, long to)
        {
            long last = from;
            long longest = 0;
            foreach (Arrived one in arrived)
            {
                if (one.At < from || one.At > to)
                {
                    continue;
                }

                longest = Math.Max(longest, one.At - last);
                last = one.At;
            }

            return Stopwatch.GetElapsedTime(0, Math.Max(longest, to - last));
        }
    }

    /// <summary>A participant's view of the agent's picture: subscribed, asked for, and decoded.</summary>
    public sealed class Viewer : IAsyncDisposable
    {
        private readonly InteropParticipant participant;
        private VideoPipeline? pipeline;

        private Viewer(InteropParticipant participant) => this.participant = participant;

        public Sink Seen { get; } = new();

        public LiveKitRemoteTrack Track { get; private set; } = null!;

        /// <summary>Waits for the next video track an agent publishes, asks for it and decodes it.</summary>
        public static async Task<Viewer> WatchAsync(InteropParticipant participant, LiveKitTrackSettings? settings = null, string? name = null)
        {
            var viewer = new Viewer(participant);
            await viewer.FollowAsync(settings ?? new LiveKitTrackSettings(), name);
            return viewer;
        }

        public async Task FollowAsync(LiveKitTrackSettings settings, string? name = null)
        {
            string? before = Track?.TrackSid;
            LiveKitRemoteTrack track = (await participant.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(
                e => e.Track.Kind == LiveKitTrackType.Video && e.Track.TrackSid != before && (name is null || e.Track.Info.Name == name),
                Timeout)).Track;
            Track = track;
            if (pipeline is not null)
            {
                await pipeline.DisposeAsync();
            }

            await participant.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
            pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = track.Transceiver.Receiver,
                MediaMap = Map(track.Transceiver),
                Codecs = RealtimeMediaDefaults.Video.Codecs,
                InboundSink = Seen
            });
            await AskAsync(settings);
        }

        public Task AskAsync(LiveKitTrackSettings settings) => participant.Room.SetTrackSettingsAsync(Track.TrackSid, settings);

        public async ValueTask DisposeAsync()
        {
            if (pipeline is not null)
            {
                await pipeline.DisposeAsync();
            }
        }
    }

    /// <summary>A published camera or screen of a participant.</summary>
    public sealed class Source : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private VideoPipeline pipeline = null!;
        private Task writing = Task.CompletedTask;
        private Counted written = null!;

        /// <summary>Gets how many pictures the pipeline has taken.</summary>
        public int Written => written.Count;

        public static async Task<Source> StartAsync(
            InteropParticipant participant, LiveKitTrackSource source, VideoFrame[] pictures, string? stream = null)
        {
            int width = pictures[0].Format.Width;
            int height = pictures[0].Format.Height;
            IReadOnlyList<VideoSendSize> sizes = VideoSendSizes.For(width, height, new VideoSendOptions());
            LiveKitLocalTrack track = await participant.Room.PublishTrackAsync(new LiveKitVideoTrackOptions
            {
                Cid = participant.Identity + "-" + source,
                Source = source,
                StreamId = stream,
                Sizes = [.. sizes.Select(size => new LiveKitVideoSize
                {
                    Width = size.Width,
                    Height = size.Height,
                    ScaleResolutionDownBy = size.ScaleResolutionDownBy
                })]
            });
            var sending = new Source();
            sending.pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = track.Transceiver.Sender,
                MediaMap = Map(track.Transceiver),
                Codecs = RealtimeMediaDefaults.Video.Codecs
            });
            sending.written = new Counted(sending.pipeline.OutboundVideo!);
            sending.writing = WriteAsync(sending.written, pictures, sending.stop.Token);
            return sending;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing;
            await pipeline.DisposeAsync();
        }
    }
}
