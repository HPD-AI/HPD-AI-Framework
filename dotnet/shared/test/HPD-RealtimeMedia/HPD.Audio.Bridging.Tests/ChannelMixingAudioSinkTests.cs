#nullable enable

using HPD.Audio.Primitives;

namespace HPD.Audio.Bridging.Tests;

public sealed class ChannelMixingAudioSinkTests
{
    [Fact]
    public async Task StereoToMono_AveragesWithoutOverflow()
    {
        var target = new RecordingSink(Formats.Pcm(8000, 1));
        var sink = new ChannelMixingAudioSink(target, Formats.Pcm(8000, 2));
        short[] stereo = [1000, -200, short.MaxValue, short.MaxValue, short.MinValue, short.MinValue, short.MaxValue, short.MinValue, 3, 4, -3, -4];

        await sink.WriteAsync(Frame(stereo, Formats.Pcm(8000, 2)));

        Assert.Equal([400, short.MaxValue, short.MinValue, -1, 3, -4], target.Samples());
        Assert.Equal(Formats.Pcm(8000, 1), Assert.Single(target.FrameFormats));
    }

    [Fact]
    public void MonoToStereo_CopiesTheChannelToBoth()
    {
        var target = new RecordingSink(Formats.Pcm(48000, 2));
        var sink = new ChannelMixingAudioSink(target, Formats.Pcm(48000, 1));

        Assert.True(sink.TryWrite(Frame([5, short.MinValue, short.MaxValue], Formats.Pcm(48000, 1))));

        Assert.Equal([5, 5, short.MinValue, short.MinValue, short.MaxValue, short.MaxValue], target.Samples());
    }

    [Fact]
    public async Task RefusesFramesInAnotherFormat()
    {
        var target = new RecordingSink(Formats.Pcm(8000, 1));
        var sink = new ChannelMixingAudioSink(target, Formats.Pcm(8000, 2));

        Assert.False(sink.TryWrite(Frame([1, 2], Formats.Pcm(16000, 2))));
        await Assert.ThrowsAsync<AudioSinkException>(async () => await sink.WriteAsync(Frame([1], Formats.Pcm(8000, 1))));
        Assert.Equal(0, target.Frames);
    }

    [Fact]
    public void Constructor_RequiresTheSameRateAndMonoOrStereo()
    {
        Assert.Throws<ArgumentException>(() => new ChannelMixingAudioSink(new RecordingSink(Formats.Pcm(8000, 1)), Formats.Pcm(16000, 2)));
        Assert.Throws<ArgumentException>(() => new ChannelMixingAudioSink(new RecordingSink(Formats.Pcm(8000, 6)), Formats.Pcm(8000, 2)));
    }

    [Fact]
    public async Task QueueAndClear_PassThroughToTheTarget()
    {
        var target = new RecordingSink(Formats.Pcm(8000, 1)) { QueuedDuration = TimeSpan.FromMilliseconds(80) };
        var sink = new ChannelMixingAudioSink(target, Formats.Pcm(8000, 2));

        Assert.Equal(TimeSpan.FromMilliseconds(80), sink.QueuedDuration);
        await sink.ClearAsync();
        Assert.Equal(1, target.Clears);
    }

    private static AudioFrame Frame(short[] interleaved, AudioFormat format)
    {
        byte[] bytes = new byte[interleaved.Length * 2];
        Buffer.BlockCopy(interleaved, 0, bytes, 0, bytes.Length);
        return new AudioFrame { Data = bytes, Format = format, SamplesPerChannel = interleaved.Length / format.ChannelCount };
    }
}
