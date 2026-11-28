#nullable enable

namespace HPD.Audio.Carriers.Tests;

/// <summary>Deterministic paced-playout tests: one read is one 20 ms frame of playout time.</summary>
public sealed class CarrierPlayoutBufferTests
{
    private const int Frame = 160;
    private static readonly short[] Tone = TestAudio.Tone(Frame * 200);
    private readonly short[] output = new short[Frame];

    [Fact]
    public void Playout_WaitsForTheInitialDelay_ThenPlaysFrameByFrame()
    {
        var buffer = new CarrierPlayoutBuffer(new CarrierPlayoutOptions(), 8000, Frame);

        buffer.Write(Tone.AsSpan(0, Frame));
        Assert.Equal(CarrierPlayoutStep.Waiting, buffer.Read(output));
        buffer.Write(Tone.AsSpan(Frame, Frame));
        Assert.Equal(CarrierPlayoutStep.Waiting, buffer.Read(output));
        buffer.Write(Tone.AsSpan(2 * Frame, Frame));
        Assert.Equal(CarrierPlayoutStep.Played, buffer.Read(output));

        Assert.Equal(Tone.AsSpan(0, Frame).ToArray(), output);
        Assert.Equal(TimeSpan.FromMilliseconds(40), buffer.Level);
    }

    [Fact]
    public void StallThenBurst_ConcealsAtMost320ms_AndTheLevelReturnsWithinTwoSeconds()
    {
        var buffer = new CarrierPlayoutBuffer(new CarrierPlayoutOptions(), 8000, Frame);
        int next = 0;

        // Steady arrival: one frame per read.
        for (int i = 0; i < 50; i++)
        {
            buffer.Write(Tone.AsSpan(next++ % 200 * Frame, Frame));
            buffer.Read(output);
        }

        // A 300 ms stall, then the 15 frames it held arrive at once.
        long concealedBefore = buffer.ConcealedSamples;
        for (int i = 0; i < 15; i++)
        {
            buffer.Read(output);
        }

        for (int i = 0; i < 15; i++)
        {
            buffer.Write(Tone.AsSpan(next++ % 200 * Frame, Frame));
        }

        TimeSpan concealed = TimeSpan.FromSeconds((buffer.ConcealedSamples - concealedBefore) / 8000.0);
        Assert.InRange(concealed, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(320));
        Assert.Equal(1, buffer.Underruns);
        Assert.Equal(TimeSpan.FromMilliseconds(80), buffer.Target);

        int reads = 0;
        while (buffer.Level > buffer.Target + TimeSpan.FromMilliseconds(40))
        {
            buffer.Write(Tone.AsSpan(next++ % 200 * Frame, Frame));
            buffer.Read(output);
            Assert.True(++reads <= 100, $"The level is {buffer.Level.TotalMilliseconds} ms after 2 s.");
        }

        Assert.True(buffer.DroppedForLatency > 0);
    }

    [Fact]
    public void Overfull_DropsQuietFramesAfter500ms_BeforeLoudOnes()
    {
        var buffer = new CarrierPlayoutBuffer(new CarrierPlayoutOptions(), 8000, Frame);
        short[] silence = new short[Frame];

        // Ten frames over the target, alternating tone and silence, kept topped up.
        for (int i = 0; i < 13; i++)
        {
            buffer.Write(i % 2 == 0 ? Tone.AsSpan(0, Frame) : silence);
        }

        int reads = 0;
        while (buffer.DroppedForLatency == 0)
        {
            buffer.Write(reads % 2 == 0 ? Tone.AsSpan(0, Frame) : silence);
            buffer.Read(output);
            reads++;
        }

        // Quiet frames go once the level has been high for 500 ms, not waiting the full second.
        Assert.InRange(reads, 25, 27);
    }

    [Fact]
    public void Target_RisesOnUnderrun_AndDecaysWithoutOne()
    {
        var buffer = new CarrierPlayoutBuffer(new CarrierPlayoutOptions(), 8000, Frame);
        for (int i = 0; i < 3; i++)
        {
            buffer.Write(Tone.AsSpan(0, Frame));
        }

        for (int i = 0; i < 4; i++)
        {
            buffer.Read(output);
        }

        Assert.Equal(CarrierPlayoutStep.Concealed, buffer.Read(output));
        Assert.Equal(1, buffer.Underruns);
        Assert.Equal(TimeSpan.FromMilliseconds(80), buffer.Target);

        // 20 s of steady playout lowers the target by 10 ms.
        for (int i = 0; i < 5; i++)
        {
            buffer.Write(Tone.AsSpan(0, Frame));
        }

        for (int i = 0; i < 1000; i++)
        {
            buffer.Write(Tone.AsSpan(0, Frame));
            Assert.NotEqual(CarrierPlayoutStep.Concealed, buffer.Read(output));
        }

        Assert.Equal(TimeSpan.FromMilliseconds(70), buffer.Target);
    }

    [Fact]
    public void Playout_DoesNotAllocate()
    {
        var buffer = new CarrierPlayoutBuffer(new CarrierPlayoutOptions(), 8000, Frame);
        for (int i = 0; i < 100; i++)
        {
            buffer.Write(Tone.AsSpan(0, Frame));
            buffer.Read(output);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            if (i % 50 != 0)
            {
                buffer.Write(Tone.AsSpan(0, Frame));
            }

            buffer.Read(output);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
