#nullable enable

using System.Runtime.CompilerServices;

namespace HPD.Video.Codecs.OpenH264.Tests;

// The expected sizes and offsets were printed by a C program compiled against OpenH264 v2.7.0's codec_app_def.h.
public sealed class LayoutTests
{
    private static int At<T, TField>(ref T value, ref TField field) =>
        (int)Unsafe.ByteOffset(ref Unsafe.As<T, byte>(ref value), ref Unsafe.As<TField, byte>(ref field));

    [Fact]
    public void EncoderParameters()
    {
        Assert.Equal(924, Unsafe.SizeOf<SEncParamExt>());
        SEncParamExt p = default;
        Assert.Equal(
            [0, 4, 8, 12, 16, 20, 24, 28, 32],
            [At(ref p, ref p.UsageType), At(ref p, ref p.PicWidth), At(ref p, ref p.PicHeight), At(ref p, ref p.TargetBitrate),
             At(ref p, ref p.RcMode), At(ref p, ref p.MaxFrameRate), At(ref p, ref p.TemporalLayerNum),
             At(ref p, ref p.SpatialLayerNum), At(ref p, ref p.SpatialLayers)]);
        Assert.Equal(
            [832, 836, 840, 844, 852, 856, 860, 864, 876, 892, 896, 908, 916, 920],
            [At(ref p, ref p.ComplexityMode), At(ref p, ref p.IntraPeriod), At(ref p, ref p.NumRefFrame),
             At(ref p, ref p.SpsPpsIdStrategy), At(ref p, ref p.PaddingFlag), At(ref p, ref p.EntropyCodingModeFlag),
             At(ref p, ref p.EnableFrameSkip), At(ref p, ref p.MaxBitrate), At(ref p, ref p.MaxNalSize),
             At(ref p, ref p.MultipleThreadIdc), At(ref p, ref p.LoopFilterDisableIdc), At(ref p, ref p.EnableDenoise),
             At(ref p, ref p.IdrBitrateRatio), At(ref p, ref p.PsnrY)]);
    }

    [Fact]
    public void LayerAndSliceConfiguration()
    {
        Assert.Equal(200, Unsafe.SizeOf<SSpatialLayerConfig>());
        Assert.Equal(152, Unsafe.SizeOf<SSliceArgument>());
        SSpatialLayerConfig layer = default;
        Assert.Equal(
            [24, 32, 184, 192, 198],
            [At(ref layer, ref layer.LevelIdc), At(ref layer, ref layer.SliceArgument), At(ref layer, ref layer.VideoSignalTypePresent),
             At(ref layer, ref layer.AspectRatio), At(ref layer, ref layer.AspectRatioExtHeight)]);
        SSliceArgument slice = default;
        Assert.Equal(148, At(ref slice, ref slice.SliceSizeConstraint));
    }

    [Fact]
    public unsafe void PicturesAndBitstreams()
    {
        Assert.Equal(80, Unsafe.SizeOf<SSourcePicture>());
        SSourcePicture source = default;
        Assert.Equal(4, (int)((byte*)source.Stride - (byte*)&source));
        Assert.Equal(24, (int)((byte*)&source.Data0 - (byte*)&source));
        Assert.Equal(56, At(ref source, ref source.PicWidth));
        Assert.Equal(64, At(ref source, ref source.TimeStamp));

        Assert.Equal(56, Unsafe.SizeOf<SLayerBSInfo>());
        SLayerBSInfo layer = default;
        Assert.Equal(16, At(ref layer, ref layer.NalCount));
        Assert.Equal(24, (int)((byte*)&layer.NalLengthInByte - (byte*)&layer));
        Assert.Equal(32, (int)((byte*)&layer.BsBuf - (byte*)&layer));

        Assert.Equal(7192, Unsafe.SizeOf<SFrameBSInfo>());
        SFrameBSInfo* frame = stackalloc SFrameBSInfo[1];
        Assert.Equal(8, (int)((byte*)&frame->LayerInfo - (byte*)frame));
        Assert.Equal(7176, (int)((byte*)&frame->FrameType - (byte*)frame));
        Assert.Equal(8, Unsafe.SizeOf<SBitrateInfo>());
    }

    [Fact]
    public unsafe void Decoder()
    {
        Assert.Equal(32, Unsafe.SizeOf<SDecodingParam>());
        SDecodingParam param = default;
        Assert.Equal(16, At(ref param, ref param.ErrorConcealment));
        Assert.Equal(20, At(ref param, ref param.ParseOnly));
        Assert.Equal(24, At(ref param, ref param.VideoProperty));

        Assert.Equal(72, Unsafe.SizeOf<SBufferInfo>());
        SBufferInfo info = default;
        Assert.Equal(24, At(ref info, ref info.Width));
        Assert.Equal(36, At(ref info, ref info.StrideY));
        Assert.Equal(48, (int)((byte*)&info.Dst0 - (byte*)&info));
        Assert.Equal(16, Unsafe.SizeOf<OpenH264Version>());
    }

    [Theory]
    [InlineData(2u, 7u, true)]
    [InlineData(2u, 9u, true)]
    [InlineData(2u, 6u, false)]
    [InlineData(3u, 7u, false)]
    [InlineData(1u, 9u, false)]
    public void VersionGate(uint major, uint minor, bool supported) =>
        Assert.Equal(supported, LibOpenH264.IsSupported(new OpenH264Version { Major = major, Minor = minor }));
}
