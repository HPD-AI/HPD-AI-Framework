#nullable enable

namespace HPD.Video.Codecs.Vpx.Tests;

public sealed class Vp8EncoderTests
{
    private readonly FakeProviders providers = new();
    private readonly EncodedSink sink = new();

    [Fact]
    public void Encode_BeforeConfigure_IsNotConfigured()
    {
        using var lease = new Disposer(new Vp8Encoder(providers));

        Assert.Equal(VideoCodecStatus.NotConfigured, lease.Encoder.Encode(Video.Frame(640, 360), sink));
    }

    [Fact]
    public async Task Disposed_RefusesConfigureAndEncode()
    {
        var encoder = Configured();
        await encoder.DisposeAsync();
        await encoder.DisposeAsync();

        Assert.True(providers.Encoders[0].Disposed);
        Assert.Equal(VideoCodecStatus.Disposed, encoder.Configure(Video.Configuration()));
        Assert.Equal(VideoCodecStatus.Disposed, encoder.Encode(Video.Frame(640, 360), sink));
    }

    public static TheoryData<VideoEncoderConfiguration, VideoCodecStatus> Refusals => new()
    {
        { Video.Configuration() with { Format = new EncodedVideoFormat { Encoding = VideoEncoding.H264 } }, VideoCodecStatus.UnsupportedFormat },
        { Video.Configuration() with { ScalabilityMode = (VideoScalabilityMode)9 }, VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration(0, 360), VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration(640, 16384), VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration(frameRate: 0), VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration(frameRate: double.NaN), VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration() with { Threads = -1 }, VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration() with { KeyFrameInterval = 0 }, VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration() with { ContentHint = (VideoContentHint)9 }, VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration() with { PeerLimits = VideoEncoderLimits.FromVp8(maxFs: 396) }, VideoCodecStatus.UnsupportedConfiguration },
        { Video.Configuration() with { PeerLimits = VideoEncoderLimits.FromVp8(maxFr: 15) }, VideoCodecStatus.UnsupportedConfiguration },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Configure_Refuses_AndKeepsThePreviousEncoder(VideoEncoderConfiguration configuration, VideoCodecStatus expected)
    {
        var encoder = Configured();

        Assert.Equal(expected, encoder.Configure(configuration));
        Assert.Single(providers.Encoders);
        Assert.False(providers.Encoders[0].Disposed);
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Video.Frame(640, 360), sink));
    }

    [Theory]
    [InlineData(640, 360, 16, 0, 1)]
    [InlineData(640, 480, 16, 0, 1)]
    [InlineData(1280, 720, 2, 0, 1)]
    [InlineData(1280, 720, 4, 0, 2)]
    [InlineData(1280, 720, 6, 0, 3)]
    [InlineData(1920, 1080, 8, 0, 3)]
    [InlineData(1920, 1080, 16, 0, 8)]
    [InlineData(1920, 1080, 16, 2, 2)]
    public void Threads_FollowSizeAndProcessors(int width, int height, int processors, int cap, int expected) =>
        Assert.Equal(expected, Vp8Encoder.ChooseThreads(width, height, processors, cap));

    [Fact]
    public void Encode_GivesASyntheticClock_WhateverTheFrameTimes()
    {
        var encoder = Configured();
        FakeEncoderProvider provider = providers.Encoders[0];

        foreach (uint timestamp in new uint[] { 90, 100_000, 100_001 })
        {
            Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Video.Frame(640, 360, timestamp: timestamp), sink));
            Assert.Equal(timestamp, sink.Last.RtpTimestamp);
            Assert.Equal(3000u, provider.LastDuration);
        }

        Assert.Equal(6000, provider.LastPresentationTime);
    }

    [Fact]
    public void Output_CarriesTheFrameFacts()
    {
        var encoder = Configured();
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.True(sink.Last.IsKeyFrame);
        Assert.Equal((640, 360), (sink.Last.Width, sink.Last.Height));
        Assert.False(sink.Last.CodecInfo.Vp8!.Value.NonReference);

        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.False(sink.Last.IsKeyFrame);
        Assert.True(sink.Last.CodecInfo.Vp8!.Value.NonReference);
    }

    [Fact]
    public async Task Rates_AreRecordedFromAnyThread_AndAppliedBeforeTheNextFrame()
    {
        var encoder = Configured();
        FakeEncoderProvider provider = providers.Encoders[0];
        Assert.Equal(300_000, provider.Bitrate);

        await Task.Run(() => encoder.SetRates(new VideoEncoderRates(800_000, 15)));
        Assert.Equal(0, provider.RateChanges);

        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal((800_000, 15.0, 1), (provider.Bitrate, provider.FrameRate, provider.RateChanges));
        Assert.Equal(6000u, provider.LastDuration);

        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal(1, provider.RateChanges);

        encoder.SetRates(new VideoEncoderRates(0, 90));
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal((encoder.Info.MinBitrate, 30.0), (provider.Bitrate, provider.FrameRate));

        encoder.SetRates(new VideoEncoderRates(long.MaxValue, double.NaN));
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal((encoder.Info.MaxBitrate, 30.0), (provider.Bitrate, provider.FrameRate));
    }

    [Fact]
    public void Rates_SetBeforeConfigure_AreTheStartingRates_AndRespectThePeer()
    {
        var encoder = new Vp8Encoder(providers);
        encoder.SetRates(new VideoEncoderRates(2_000_000, 20));
        encoder.Configure(Video.Configuration() with { PeerLimits = new VideoEncoderLimits { MaxBitrate = 500_000 } });

        Assert.Equal(500_000, providers.Encoders[0].Settings.Rates.TotalBitrate);
        Assert.Equal(20, providers.Encoders[0].Settings.Rates.FrameRate);
    }

    [Fact]
    public void KeyFrameRequests_Coalesce_AndOutlastADroppedFrame()
    {
        var encoder = Configured();
        FakeEncoderProvider provider = providers.Encoders[0];
        encoder.Encode(Video.Frame(640, 360), sink);
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.False(provider.LastForced);

        encoder.RequestKeyFrame();
        encoder.RequestKeyFrame();
        provider.Drop = true;
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Video.Frame(640, 360, timestamp: 42), sink));
        Assert.Equal((1, 42u), (sink.Drops, sink.LastDropped));
        Assert.Equal(2, sink.Count);

        provider.Drop = false;
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.True(provider.LastForced);
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.False(provider.LastForced);
    }

    [Fact]
    public void RefusedOutput_IsBackpressure_AndTheNextFrameIsAKeyFrame()
    {
        var encoder = Configured();
        encoder.Encode(Video.Frame(640, 360), sink);

        sink.Refuse = true;
        Assert.Equal(VideoCodecStatus.SinkBackpressure, encoder.Encode(Video.Frame(640, 360), sink));
        sink.Refuse = false;
        encoder.Encode(Video.Frame(640, 360), sink);

        Assert.True(sink.Last.IsKeyFrame);
    }

    [Fact]
    public void ProviderFailure_IsReturned_AndKeepsTheKeyFrameRequest()
    {
        var encoder = Configured();
        providers.Encoders[0].Status = VideoCodecStatus.InvalidInput;
        Assert.Equal(VideoCodecStatus.InvalidInput, encoder.Encode(Video.Frame(640, 360), sink));

        providers.Encoders[0].Status = VideoCodecStatus.Success;
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.True(sink.Last.IsKeyFrame);
    }

    [Fact]
    public void NewSize_IsConfiguredAgain_WithANewProviderAndAKeyFrame()
    {
        var encoder = Configured();
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal(VideoCodecStatus.InvalidInput, encoder.Encode(Video.Frame(320, 180), sink));

        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(Video.Configuration(320, 180)));
        Assert.True(providers.Encoders[0].Disposed);
        encoder.Encode(Video.Frame(320, 180), sink);
        Assert.True(sink.Last.IsKeyFrame);
        Assert.Equal(0, providers.Encoders[1].LastPresentationTime);
    }

    [Fact]
    public void ProviderRefusal_IsUnsupportedConfiguration_WithItsReason()
    {
        providers.Refuse = true;
        var factory = new VpxCodecFactory(providers);

        Assert.False(factory.TryCreateEncoder(Video.Vp8, Video.Configuration(), out IVideoEncoder? encoder, out string? reason));
        Assert.Null(encoder);
        Assert.Equal("refused by the fake", reason);
    }

    [Fact]
    public async Task Factory_CreatesConfiguredCodecs_AndSaysWhyNot()
    {
        var factory = new VpxCodecFactory(providers);
        VideoCodecCapability capability = Assert.Single(factory.Capabilities);
        Assert.True(capability is { Encoding: VideoEncoding.Vp8, CanEncode: true, CanDecode: true });

        Assert.True(factory.TryCreateEncoder(Video.Vp8, Video.Configuration(), out IVideoEncoder? encoder, out _));
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Video.Frame(640, 360), sink));
        await encoder.DisposeAsync();
        Assert.True(factory.TryCreateDecoder(Video.Vp8, out IVideoDecoder? decoder, out _));
        await decoder.DisposeAsync();
        Assert.True(providers.Decoder.Disposed);

        var h264 = new EncodedVideoFormat { Encoding = VideoEncoding.H264 };
        Assert.False(factory.TryCreateEncoder(h264, Video.Configuration(), out _, out string? reason));
        Assert.Contains("VP8", reason, StringComparison.Ordinal);
        Assert.False(factory.TryCreateDecoder(h264, out _, out _));
        Assert.False(factory.TryCreateEncoder(Video.Vp8, Video.Configuration() with { ScalabilityMode = (VideoScalabilityMode)9 }, out _, out reason));
        Assert.Contains("scalability", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TemporalLayers_FollowThePattern_WhichWaitsForAFrameTheEncoderDropped()
    {
        var encoder = new Vp8Encoder(providers);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(Video.Configuration() with { ScalabilityMode = VideoScalabilityMode.L1T3 }));
        FakeEncoderProvider provider = providers.Encoders[0];
        Assert.Equal(VideoEncoderRates.Divide(VideoScalabilityMode.L1T3, 300_000, 30), provider.Rates);

        var layers = new List<byte>();
        for (int i = 0; i < 7; i++)
        {
            provider.Drop = i == 2;
            encoder.Encode(Video.Frame(640, 360), sink);
            Assert.Equal(i is 2 or 3 ? 1 : provider.LastStep.Layers.TemporalId, provider.LastStep.Layers.TemporalId);
            if (i != 2)
            {
                layers.Add(sink.Last.Layers.TemporalId);
                Assert.Equal(provider.LastStep.Dependencies, sink.Last.Dependencies);
            }
        }

        Assert.Equal([0, 2, 1, 2, 0, 2], layers);

        // Rates of the encoder's own layers are given as they are, others are divided.
        var own = new VideoEncoderRates([100_000, 50_000, 60_000], 3, 30);
        encoder.SetRates(own);
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal(own, provider.Rates);
        encoder.SetRates(new VideoEncoderRates(500_000, 30));
        encoder.Encode(Video.Frame(640, 360), sink);
        Assert.Equal(VideoEncoderRates.Divide(VideoScalabilityMode.L1T3, 500_000, 30), provider.Rates);
    }

    [Fact]
    public void SteadyState_AllocatesNothingPerFrame()
    {
        var encoder = Configured();
        var frame = Video.Frame(640, 360);
        Assert.Equal(0, SteadyState.AllocatedBytes(() =>
        {
            encoder.SetRates(new VideoEncoderRates(0, 30));
            encoder.RequestKeyFrame();
            encoder.Encode(frame, sink);
        }));
    }

    private Vp8Encoder Configured()
    {
        var encoder = new Vp8Encoder(providers);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(Video.Configuration()));
        return encoder;
    }

    private sealed class Disposer(Vp8Encoder encoder) : IDisposable
    {
        public Vp8Encoder Encoder { get; } = encoder;

        public void Dispose() => Encoder.Dispose();
    }
}
