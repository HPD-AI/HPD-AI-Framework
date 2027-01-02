#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class DependencyDescriptorTests
{
    // L1T2 by hand, after appendix A.8.2: first and only packet, template 5, frame 0x0102; a structure and nothing custom; offset 5, two
    // targets; layers 0, 0, 1; the indications SS SS D-; references none, 2, 1; one chain (ns(3) of 1) for both, at 0, 2, 1; 640x360.
    private const string TwoLayers =
        "11 000101 0000000100000010 10000 000101 00001 00 01 11 10 10 10 10 01 00 0 1 0001 0 1 0000 0 10 0000 0010 0001 1 0000001001111111 0000000101100111";

    [Fact]
    public void ReadsAStructure_BitByBit()
    {
        byte[] bytes = Bits(TwoLayers);

        Assert.True(RtpDependencyDescriptor.TryRead(bytes, null, out RtpDependencyDescriptor first));
        Assert.Equal((true, true, (ushort)0x0102, 0, 0, 0), (first.StartOfFrame, first.EndOfFrame, first.FrameNumber, first.SpatialId, first.TemporalId, first.References.Count));
        Assert.Equal((640, 360), (first.Width, first.Height));
        RtpFrameDependencyStructure structure = first.AttachedStructure!;
        Assert.Equal((5, 2, 1, 3), (structure.TemplateIdOffset, structure.DecodeTargetCount, structure.ChainCount, structure.Templates.Count));
        Assert.Equal([0, 0], structure.ProtectedBy);
        Assert.Equal([RtpDecodeTargetIndication.Discardable, RtpDecodeTargetIndication.NotPresent], structure.Templates[2].Indications);

        // A frame of the upper layer, in three bytes.
        Assert.True(RtpDependencyDescriptor.TryRead(Bits("10 000111 0000000100000011"), structure, out RtpDependencyDescriptor next));
        Assert.Equal((true, false, 1, 1, 1), (next.StartOfFrame, next.EndOfFrame, next.TemporalId, next.References.Count, next.References[0]));
        Assert.Null(next.AttachedStructure);

        // References of its own, in the three widths; the targets and chains it also brings are passed over.
        Assert.True(RtpDependencyDescriptor.TryRead(
            Bits("01 000110 0000000100000100 01111 01 1010 01 0010 10 00100000 11 111111111111 00 00000011"), structure, out next));
        Assert.Equal([3, 33, 4096], Enumerable.Range(0, next.References.Count).Select(i => next.References[i]));
        Assert.Equal(0b01u, next.ActiveDecodeTargets);
    }

    [Fact]
    public void RefusesWhatItCannotKnow()
    {
        Assert.True(RtpDependencyDescriptor.TryRead(Bits(TwoLayers), null, out RtpDependencyDescriptor first));
        RtpFrameDependencyStructure structure = first.AttachedStructure!;

        Assert.False(RtpDependencyDescriptor.TryRead([], structure, out _));
        Assert.False(RtpDependencyDescriptor.TryRead([0xC5, 0], structure, out _));
        Assert.False(RtpDependencyDescriptor.TryRead(Bits("10 000111 0000000100000011"), null, out _)); // no structure yet
        Assert.False(RtpDependencyDescriptor.TryRead(Bits("10 001000 0000000100000011"), structure, out _)); // a template after the last
        Assert.False(RtpDependencyDescriptor.TryRead(Bits("10 000100 0000000100000011"), structure, out _)); // and before the first
        Assert.False(RtpDependencyDescriptor.TryRead(Bits("0" + TwoLayers[1..]), null, out _)); // a structure in the middle of a frame
        Assert.False(RtpDependencyDescriptor.TryRead(Bits("10 000110 0000000100000100 00010 01 0001 01"), structure, out _)); // cut off
    }

    [Fact]
    public void EveryTruncationAndBitError_IsReadOrRefused_AndNeverThrows()
    {
        byte[] whole = Bits(TwoLayers);
        Assert.True(RtpDependencyDescriptor.TryRead(whole, null, out RtpDependencyDescriptor first));
        for (int length = 0; length < whole.Length; length++)
        {
            Assert.False(RtpDependencyDescriptor.TryRead(whole.AsSpan(0, length), null, out _), $"{length} bytes");
        }

        var random = new Random(1);
        byte[] bytes = new byte[80];
        for (int i = 0; i < 200_000; i++)
        {
            int length = random.Next(bytes.Length);
            random.NextBytes(bytes.AsSpan(0, length));
            if (length >= whole.Length && i % 2 == 0)
            {
                whole.CopyTo(bytes, 0);
                bytes[random.Next(3, whole.Length)] ^= (byte)(1 << random.Next(8));
            }

            if (length > 3)
            {
                bytes[3] |= (byte)(i % 3 == 0 ? 0x80 : 0);
            }

            if (RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, length), i % 5 == 0 ? null : first.AttachedStructure, out RtpDependencyDescriptor read) &&
                read.AttachedStructure is { } structure)
            {
                // What was read of one can be used.
                RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, 3), structure, out _);
            }
        }
    }

    [Theory]
    [InlineData(VideoScalabilityMode.L1T1)]
    [InlineData(VideoScalabilityMode.L1T2)]
    [InlineData(VideoScalabilityMode.L1T3)]
    public void WhatIsWritten_SaysTheLayersAndReferencesOfEachFrame(VideoScalabilityMode mode)
    {
        var writer = new RtpDependencyDescriptorWriter();
        var pattern = new VideoTemporalPattern(mode);
        RtpFrameDependencyStructure? structure = null;
        ushort? number = null;
        byte[] bytes = new byte[RtpDependencyDescriptorWriter.MaxLength];
        Assert.False(writer.TryBegin(Frame(new VideoFrameDependencies(pattern.Layers, 1), default, false)));
        for (int i = 0; i < 300; i++)
        {
            bool key = i % 97 == 0;
            VideoTemporalStep step = pattern.Next(key);
            pattern.Encoded(key);
            Assert.True(writer.TryBegin(Frame(step.Dependencies, step.Layers, key, 320 + i)));

            for (int packet = 0; packet < 3; packet++)
            {
                bytes.AsSpan().Fill(0xEE);
                int length = writer.Write(packet == 0, packet == 2, bytes);
                Assert.Equal(writer.LengthOf(packet == 0), length);
                Assert.True(key && packet == 0 ? length is > 3 and <= RtpDependencyDescriptorWriter.MaxLength : length == 3);
                Assert.True(RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, length), structure, out RtpDependencyDescriptor read));
                structure = read.AttachedStructure ?? structure;
                Assert.Equal((packet == 0, packet == 2, key && packet == 0), (read.StartOfFrame, read.EndOfFrame, read.AttachedStructure is not null));
                Assert.Equal((step.Layers.TemporalId, step.Dependencies.ReferenceCount), (read.TemporalId, read.References.Count));
                Assert.Equal(key ? [] : [step.Dependencies.GetReference(0)], Enumerable.Range(0, read.References.Count).Select(at => read.References[at]));
                Assert.Equal((320 + (i / 97 * 97), 200), (read.Width, read.Height));
                Assert.Equal(number is { } last ? (ushort)(last + (packet == 0 ? 1 : 0)) : read.FrameNumber, read.FrameNumber);
                number = read.FrameNumber;
            }
        }
    }

    [Fact]
    public void AnotherOrderOfLayers_IsWrittenOut_AndTwoStructuresShareNoTemplate()
    {
        var writer = new RtpDependencyDescriptorWriter();
        byte[] bytes = new byte[RtpDependencyDescriptorWriter.MaxLength];
        Assert.True(writer.TryBegin(Frame(new VideoFrameDependencies(3), default, true)));
        Assert.True(RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, writer.Write(true, true, bytes)), null, out RtpDependencyDescriptor key));

        Assert.True(writer.TryBegin(Frame(new VideoFrameDependencies(3, 1, 300), new VideoLayerIds(0, 1, false), false)));
        int length = writer.Write(true, true, bytes);
        Assert.Equal(length, writer.Write(false, true, bytes.AsSpan().ToArray()));
        Assert.True(RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, length), key.AttachedStructure, out RtpDependencyDescriptor read));
        Assert.Equal((1, 2, 1, 300), (read.TemporalId, read.References.Count, read.References[0], read.References[1]));

        // The next keyframe has other ids, so a packet of its frames says nothing by the old structure.
        Assert.True(writer.TryBegin(Frame(new VideoFrameDependencies(3), default, true)));
        Assert.Equal(3, writer.Write(false, true, bytes));
        Assert.False(RtpDependencyDescriptor.TryRead(bytes.AsSpan(0, 3), key.AttachedStructure, out _));
    }

    private static EncodedVideoFrame Frame(VideoFrameDependencies dependencies, VideoLayerIds layers, bool key, int width = 320) => new()
    {
        Format = new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 },
        Data = new byte[1],
        IsKeyFrame = key,
        Width = width,
        Height = 200,
        Layers = layers,
        Dependencies = dependencies,
    };

    private static byte[] Bits(string text)
    {
        string bits = text.Replace(" ", string.Empty, StringComparison.Ordinal);
        byte[] bytes = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
        {
            bytes[i / 8] |= (byte)((bits[i] - '0') << (7 - (i % 8)));
        }

        return bytes;
    }
}
