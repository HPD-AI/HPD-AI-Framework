#nullable enable

using System.Collections.Concurrent;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// What the room reports about video while video subscription is not enabled (design V-S1 section 8.1): the track metadata
/// is real data, the sections the server asks for are ignored, and the log says why.
/// </summary>
public sealed class RoomVideoScopeTests
{
    [Fact]
    public async Task VideoTrackInfo_CarriesTheRoomsSizeLayersAndCodecs_AndIsNotSubscribed()
    {
        var camera = new TrackInfo
        {
            Sid = "TR_cam",
            Type = TrackType.Video,
            Source = TrackSource.Camera,
            Name = "camera",
            Width = 1280,
            Height = 720,
            MimeType = "video/vp8",
            Mid = "7",
            Stream = "bob|TR_cam"
        };
        camera.Layers.Add(new VideoLayer { Quality = VideoQuality.Low, Width = 320, Height = 180, Bitrate = 150_000 });
        camera.Layers.Add(new VideoLayer { Quality = VideoQuality.High, Width = 1280, Height = 720, Bitrate = 2_500_000 });
        camera.Codecs.Add(new SimulcastCodecInfo { MimeType = "video/vp8", Cid = "cid-vp8" });
        camera.Codecs.Add(new SimulcastCodecInfo { MimeType = "video/h264", Cid = "cid-h264" });
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_mic"), camera]));

        await using RoomHarness harness = await RoomHarness.StartAsync(join: join);

        LiveKitParticipantInfo bob = Assert.Single(harness.Room.Participants);
        LiveKitTrackInfo video = Assert.Single(bob.Tracks, t => t.Sid == "TR_cam");
        Assert.Equal(LiveKitTrackType.Video, video.Type);
        Assert.Equal(1280, video.Width);
        Assert.Equal(720, video.Height);
        Assert.Equal(
            [
                new LiveKitVideoLayer(LiveKitVideoQuality.Low, 320, 180, 150_000),
                new LiveKitVideoLayer(LiveKitVideoQuality.High, 1280, 720, 2_500_000)
            ],
            video.Layers);
        Assert.Equal([new LiveKitTrackCodec("video/vp8", "cid-vp8"), new LiveKitTrackCodec("video/h264", "cid-h264")], video.Codecs);

        // The audio track has no video data, and only it is subscribed.
        LiveKitTrackInfo audio = Assert.Single(bob.Tracks, t => t.Sid == "TR_mic");
        Assert.Equal(0, audio.Width);
        Assert.Equal(0, audio.Height);
        Assert.Empty(audio.Layers);
        Assert.Empty(audio.Codecs);
        Assert.DoesNotContain(harness.Room.RemoteTracks, t => t.TrackSid == "TR_cam");
    }

    [Fact]
    public void TrackInfoMapping_KeepsTheLayerValues_AndClampsWhatDoesNotFitAnInt()
    {
        var info = new TrackInfo { Sid = "TR_x", Type = TrackType.Video, Width = uint.MaxValue, Height = 1 };
        info.Layers.Add(new VideoLayer { Quality = VideoQuality.Off, Width = 2, Height = 3, Bitrate = uint.MaxValue });

        LiveKitTrackInfo mapped = LiveKitModelMapping.ToTrackInfo(info);

        Assert.Equal(int.MaxValue, mapped.Width);
        Assert.Equal(1, mapped.Height);
        Assert.Equal(new LiveKitVideoLayer(LiveKitVideoQuality.Off, 2, 3, int.MaxValue), Assert.Single(mapped.Layers));
        Assert.Empty(mapped.Codecs);
    }

    [Fact]
    public async Task VideoSectionsRequirement_IsLoggedAsVideoSubscriptionNotEnabled_WithoutAudioClientWording()
    {
        var logs = new CapturingLog();
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { LoggerFactory = logs });
        SessionDescription first = await harness.NextOfferAsync();
        await harness.AnswerAsync(first);

        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1, NumVideos = 2 } });
        await harness.NextOfferAsync();

        (int _, LogLevel level, string text) = Assert.Single(logs.Entries, e => e.Id == 5445);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal("LiveKit: the server asks for 2 video receive sections; video subscription is not enabled, so none are added.", text);
        Assert.DoesNotContain("audio client", text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CapturingLog : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<(int Id, LogLevel Level, string Text)> Entries { get; } = new();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((eventId.Id, logLevel, formatter(state, exception)));

        public void Dispose()
        {
        }
    }
}
