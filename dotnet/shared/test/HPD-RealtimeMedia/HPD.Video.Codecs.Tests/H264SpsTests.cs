#nullable enable

namespace HPD.Video.Codecs.Tests;

public sealed class H264SpsTests
{
    // The first six were written by OpenH264 2.7.0, built from source, encoding one grey I420 frame at each size with
    // camera usage, 1 Mbit/s and 30 fps; the last two with uiProfileIdc set to High (100) and Main (77).
    public static TheoryData<string, int, int, int, int, H264Profile, H264Level> OpenH264Vectors => new()
    {
        { "6742c0288c680780227e5807844235", 1920, 1080, 1920, 1088, H264Profile.ConstrainedBaseline, H264Level.Level4 },
        { "6742c0208c68056061e6e01e1108d4", 1366, 768, 1376, 768, H264Profile.ConstrainedBaseline, H264Level.Level3_2 },
        { "6742c01e8c680a02ff9601e1108d40", 640, 360, 640, 368, H264Profile.ConstrainedBaseline, H264Level.Level3 },
        { "6742c01f8c6805005ba01e1108d4", 1280, 720, 1280, 720, H264Profile.ConstrainedBaseline, H264Level.Level3_1 },
        { "6742c0148c68141979e01e1108d4", 320, 180, 320, 192, H264Profile.ConstrainedBaseline, H264Level.Level2 },
        { "67640c1fac18d00a00b7403c2211a8", 1280, 720, 1280, 720, H264Profile.ConstrainedHigh, H264Level.Level3_1 },
        { "674d4c1f8c6805005ba01e1108d4", 1280, 720, 1280, 720, H264Profile.Main, H264Level.Level3_1 },
    };

    [Theory]
    [MemberData(nameof(OpenH264Vectors))]
    public void Parses_WhatOpenH264Writes(
        string hex, int width, int height, int codedWidth, int codedHeight, H264Profile profile, H264Level level)
    {
        Assert.True(H264Sps.TryParse(Convert.FromHexString(hex), out H264Sps sps));

        Assert.Equal((width, height), (sps.Width, sps.Height));
        Assert.Equal((codedWidth, codedHeight), (sps.CodedWidth, sps.CodedHeight));
        Assert.Equal(profile, sps.Profile);
        Assert.Equal(level, sps.Level);
        Assert.True(sps.IsSupportedFormat);
        Assert.True(sps.FrameMacroblocksOnly);
        Assert.Equal(0, sps.Id);
    }

    [Fact]
    public void Crops_EightLinesOf1080p()
    {
        var spec = new SpsSpec { WidthInMbs = 120, HeightInMapUnits = 68, LevelIdc = 40, Crop = (0, 0, 0, 4) };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal((1920, 1080), (sps.Width, sps.Height));
        Assert.Equal((1920, 1088), (sps.CodedWidth, sps.CodedHeight));
    }

    [Fact]
    public void Crops_BothSides()
    {
        var spec = new SpsSpec { WidthInMbs = 10, HeightInMapUnits = 10, Crop = (1, 2, 3, 4) };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal((160 - 6, 160 - 14), (sps.Width, sps.Height));
        Assert.Equal((160, 160), (sps.CodedWidth, sps.CodedHeight));
    }

    [Fact]
    public void Skips_HighProfileScalingLists()
    {
        var spec = new SpsSpec
        {
            ProfileIdc = 100,
            ProfileIop = 0,
            LevelIdc = 40,
            ScalingLists = [true, false, true, false, false, true, true, true],
            WidthInMbs = 120,
            HeightInMapUnits = 68,
            PicOrderCountType = 0,
            Log2MaxPocLsbMinus4 = 2,
            MaxRefFrames = 4,
            Crop = (0, 0, 0, 4),
        };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal((1920, 1080), (sps.Width, sps.Height));
        Assert.Equal(H264Profile.High, sps.Profile);
        Assert.Equal(4, sps.MaxReferenceFrames);
        Assert.True(sps.IsSupportedFormat);
        Assert.Equal((1920, 1088), (sps.CodedWidth, sps.CodedHeight));
    }

    [Fact]
    public void Skips_AScalingListThatEndsEarly()
    {
        // delta_scale -8 takes nextScale to zero at once: the rest of the list is not coded.
        var writer = new NalBitWriter().Bits(100, 8).Bits(0, 8).Bits(30, 8).Ue(0).Ue(1).Ue(0).Ue(0).Flag(false).Flag(true)
            .Flag(true).Se(-8);
        for (int list = 1; list < 8; list++)
        {
            writer.Flag(false);
        }

        byte[] nal = writer.Ue(0).Ue(2).Ue(1).Flag(false).Ue(39).Ue(22).Flag(true).Flag(true).Flag(false).Flag(false).ToNalUnit(0x67);

        Assert.True(H264Sps.TryParse(nal, out H264Sps sps));
        Assert.Equal((640, 368), (sps.Width, sps.Height));
    }

    [Fact]
    public void Parses_PictureOrderCountType1()
    {
        var spec = new SpsSpec { PicOrderCountType = 1, RefFrameOffsets = [2, -2, 100_000, -100_000] };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal(1, sps.PictureOrderCountType);
        Assert.Equal((640, 368), (sps.Width, sps.Height));
    }

    [Fact]
    public void Parses_AnInterlacedStream()
    {
        // Field coding doubles both the height in macroblocks and the vertical crop unit.
        var spec = new SpsSpec { ProfileIdc = 77, ProfileIop = 0, WidthInMbs = 120, HeightInMapUnits = 34, FrameMbsOnly = false, Crop = (0, 0, 0, 2) };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.False(sps.FrameMacroblocksOnly);
        Assert.Equal((1920, 1080), (sps.Width, sps.Height));
        Assert.Equal((1920, 1088), (sps.CodedWidth, sps.CodedHeight));
    }

    [Theory]
    [InlineData(0u, false, 0u, 158, 157)] // 4:0:0: crop unit 1x1
    [InlineData(3u, false, 0u, 158, 157)] // 4:4:4: crop unit 1x1
    [InlineData(3u, true, 0u, 158, 157)] // separate colour planes: ChromaArrayType 0
    [InlineData(2u, false, 0u, 156, 157)] // 4:2:2: crop unit 2x1
    [InlineData(1u, false, 2u, 156, 154)] // 4:2:0 with 10-bit samples
    public void Reports_AnUnsupportedFormatWithItsRightSize(uint chroma, bool separate, uint depthMinus8, int width, int height)
    {
        var spec = new SpsSpec
        {
            ProfileIdc = 244,
            ProfileIop = 0,
            ChromaFormat = chroma,
            SeparateColourPlane = separate,
            BitDepthLumaMinus8 = depthMinus8,
            BitDepthChromaMinus8 = depthMinus8,
            WidthInMbs = 10,
            HeightInMapUnits = 10,
            Crop = (1, 1, 2, 1),
        };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.False(sps.IsSupportedFormat);
        Assert.Equal((int)chroma, sps.ChromaFormatIdc);
        Assert.Equal(separate, sps.SeparateColourPlane);
        Assert.Equal((width, height), (sps.Width, sps.Height));
        Assert.Equal((160, 160), (sps.CodedWidth, sps.CodedHeight));
    }

    [Fact]
    public void Parses_TwelveScalingListsFor444()
    {
        var spec = new SpsSpec { ProfileIdc = 244, ProfileIop = 0, ChromaFormat = 3, ScalingLists = [.. Enumerable.Repeat(true, 12)] };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal((640, 368), (sps.Width, sps.Height));
    }

    [Theory]
    [InlineData(66, 0xF0, 11, H264Level.Level1b)]
    [InlineData(66, 0xC0, 11, H264Level.Level1_1)]
    [InlineData(77, 0x10, 11, H264Level.Level1b)]
    [InlineData(100, 0x10, 11, H264Level.Level1_1)]
    [InlineData(100, 0x00, 9, H264Level.Level1b)]
    [InlineData(66, 0xC0, 10, H264Level.Level1)]
    public void Reads_Level1b(byte profile, byte iop, byte levelIdc, H264Level level)
    {
        var spec = new SpsSpec { ProfileIdc = profile, ProfileIop = iop, LevelIdc = levelIdc, WidthInMbs = 11, HeightInMapUnits = 9 };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal(level, sps.Level);
    }

    [Fact]
    public void Accepts_TheLargestPictureOfLevel52()
    {
        var spec = new SpsSpec { WidthInMbs = 256, HeightInMapUnits = 144, LevelIdc = 52 };

        Assert.True(H264Sps.TryParse(spec.Build(), out H264Sps sps));

        Assert.Equal((4096, 2304), (sps.Width, sps.Height));
    }

    public static TheoryData<string> Malformed
    {
        get
        {
            var data = new TheoryData<string>();
            SpsSpec[] specs =
            [
                new() { Id = 32 },
                new() { ProfileIdc = 100, ProfileIop = 0, ChromaFormat = 4 },
                new() { ProfileIdc = 110, ProfileIop = 0, BitDepthLumaMinus8 = 7 },
                new() { ProfileIdc = 100, ProfileIop = 0, ScalingLists = [true], ScalingDelta = 128 },
                new() { Log2MaxFrameNumMinus4 = 13 },
                new() { PicOrderCountType = 3 },
                new() { PicOrderCountType = 0, Log2MaxPocLsbMinus4 = 13 },
                new() { PicOrderCountType = 1, RefFrameOffsets = new int[256] },
                new() { MaxRefFrames = 17 },
                new() { WidthInMbs = 544 },
                new() { HeightInMapUnits = 544 },
                new() { WidthInMbs = 257, HeightInMapUnits = 144 },
                new() { HeightInMapUnits = 272, FrameMbsOnly = false },
                new() { Crop = (160, 160, 0, 0) },
                new() { Crop = (0, 0, uint.MaxValue - 1, uint.MaxValue - 1) },
            ];
            foreach (SpsSpec spec in specs)
            {
                data.Add(Convert.ToHexString(spec.Build()));
            }

            data.Add(""); // nothing
            data.Add("67"); // a header alone
            data.Add("e742c01f8c6805005ba01e1108d4"); // forbidden_zero_bit
            data.Add("6842c01f8c6805005ba01e1108d4"); // not an SPS
            data.Add("6742c01f000000000000"); // an Exp-Golomb code that never ends
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Malformed))]
    public void Refuses_AMalformedUnit(string hex) => Assert.False(H264Sps.TryParse(Convert.FromHexString(hex), out _));

    [Fact]
    public void Refuses_EveryTruncation()
    {
        // The last two bytes of this unit hold the end of the crop offsets, the VUI flag and the trailing bits.
        byte[] nal = new SpsSpec { PicOrderCountType = 1, RefFrameOffsets = [5], Crop = (0, 0, 0, 4) }.Build();

        for (int length = 0; length < nal.Length - 1; length++)
        {
            Assert.False(H264Sps.TryParse(nal.AsSpan(0, length), out _), $"length {length}");
        }
    }

    [Fact]
    public void Survives_RandomInput()
    {
        var random = new Random(264);
        byte[] buffer = new byte[96];
        byte[][] seeds = [Convert.FromHexString("6742c01f8c6805005ba01e1108d4"), new SpsSpec { ProfileIdc = 100, ProfileIop = 0, ScalingLists = [true] }.Build()];
        for (int i = 0; i < 100_000; i++)
        {
            int length = random.Next(buffer.Length);
            random.NextBytes(buffer);
            if (i % 2 == 0)
            {
                byte[] seed = seeds[i / 2 % seeds.Length];
                length = Math.Min(length, seed.Length);
                seed.AsSpan(0, length).CopyTo(buffer);
                if (length > 1)
                {
                    buffer[random.Next(1, length)] ^= (byte)(1 << random.Next(8));
                }
            }
            else if (length > 0)
            {
                buffer[0] = 0x67;
            }

            if (H264Sps.TryParse(buffer.AsSpan(0, length), out H264Sps sps))
            {
                Assert.InRange(sps.Width, 1, 543 * 16);
                Assert.InRange(sps.Height, 1, 543 * 16);
            }
        }
    }

    [Fact]
    public void Parsing_AllocatesNothing()
    {
        byte[] plain = Convert.FromHexString("6742c0288c680780227e5807844235");
        byte[] lists = new SpsSpec { ProfileIdc = 100, ProfileIop = 0, ScalingLists = [true, true, true], PicOrderCountType = 1, RefFrameOffsets = [1, 2] }.Build();
        byte[] pps = Convert.FromHexString("68ce3c80");
        H264Sps.TryParse(plain, out _);
        H264Sps.TryParse(lists, out _);
        H264Pps.TryParse(pps, out _);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int parsed = 0;
        for (int i = 0; i < 1_000; i++)
        {
            parsed += H264Sps.TryParse(plain, out _) ? 1 : 0;
            parsed += H264Sps.TryParse(lists, out _) ? 1 : 0;
            parsed += H264Pps.TryParse(pps, out _) ? 1 : 0;
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(3_000, parsed);
    }
}
