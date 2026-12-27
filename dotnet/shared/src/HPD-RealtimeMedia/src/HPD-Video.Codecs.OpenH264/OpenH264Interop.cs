#nullable enable

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HPD.Video.Codecs.OpenH264;

// Mirrors of the structures of OpenH264 2.7's codec_app_def.h and codec_def.h. C++ bool is one byte; enums are int. The
// layouts are the same on linux, macOS and Windows for x64 and arm64, and the tests pin their sizes and offsets.

[StructLayout(LayoutKind.Sequential)]
internal struct OpenH264Version
{
    public uint Major;
    public uint Minor;
    public uint Revision;
    public uint Reserved;
}

[InlineArray(35)]
internal struct SliceMacroblockCounts
{
    private uint first;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SSliceArgument
{
    public int SliceMode;
    public uint SliceNum;
    public SliceMacroblockCounts SliceMbNum;
    public uint SliceSizeConstraint;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SSpatialLayerConfig
{
    public int VideoWidth;
    public int VideoHeight;
    public float FrameRate;
    public int SpatialBitrate;
    public int MaxSpatialBitrate;
    public int ProfileIdc;
    public int LevelIdc;
    public int DLayerQp;
    public SSliceArgument SliceArgument;
    public byte VideoSignalTypePresent;
    public byte VideoFormat;
    public byte FullRange;
    public byte ColorDescriptionPresent;
    public byte ColorPrimaries;
    public byte TransferCharacteristics;
    public byte ColorMatrix;
    public byte AspectRatioPresent;
    public int AspectRatio;
    public ushort AspectRatioExtWidth;
    public ushort AspectRatioExtHeight;
}

[InlineArray(4)]
internal struct SpatialLayers
{
    private SSpatialLayerConfig first;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SEncParamExt
{
    public int UsageType;
    public int PicWidth;
    public int PicHeight;
    public int TargetBitrate;
    public int RcMode;
    public float MaxFrameRate;
    public int TemporalLayerNum;
    public int SpatialLayerNum;
    public SpatialLayers SpatialLayers;
    public int ComplexityMode;
    public uint IntraPeriod;
    public int NumRefFrame;
    public int SpsPpsIdStrategy;
    public byte PrefixNalAddingCtrl;
    public byte EnableSsei;
    public byte SimulcastAvc;
    public int PaddingFlag;
    public int EntropyCodingModeFlag;
    public byte EnableFrameSkip;
    public int MaxBitrate;
    public int MaxQp;
    public int MinQp;
    public uint MaxNalSize;
    public byte EnableLongTermReference;
    public int LtrRefNum;
    public uint LtrMarkPeriod;
    public ushort MultipleThreadIdc;
    public byte UseLoadBalancing;
    public int LoopFilterDisableIdc;
    public int LoopFilterAlphaC0Offset;
    public int LoopFilterBetaOffset;
    public byte EnableDenoise;
    public byte EnableBackgroundDetection;
    public byte EnableAdaptiveQuant;
    public byte EnableFrameCroppingFlag;
    public byte EnableSceneChangeDetect;
    public byte IsLosslessLink;
    public byte FixRcOverShoot;
    public int IdrBitrateRatio;
    public byte PsnrY;
    public byte PsnrU;
    public byte PsnrV;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SSourcePicture
{
    public int ColorFormat;
    public fixed int Stride[4];
    public byte* Data0;
    public byte* Data1;
    public byte* Data2;
    public byte* Data3;
    public int PicWidth;
    public int PicHeight;
    public long TimeStamp;
    public byte PsnrY;
    public byte PsnrU;
    public byte PsnrV;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SLayerBSInfo
{
    public byte TemporalId;
    public byte SpatialId;
    public byte QualityId;
    public int FrameType;
    public byte LayerType;
    public int SubSeqId;
    public int NalCount;
    public int* NalLengthInByte;
    public byte* BsBuf;
    public fixed float Psnr[3];
}

[InlineArray(128)]
internal struct LayerInfos
{
    private SLayerBSInfo first;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SFrameBSInfo
{
    public int LayerNum;
    public LayerInfos LayerInfo;
    public int FrameType;
    public int FrameSizeInBytes;
    public long TimeStamp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SBitrateInfo
{
    public int Layer;
    public int Bitrate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SVideoProperty
{
    public uint Size;
    public int VideoBsType;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SDecodingParam
{
    public byte* FileNameRestructed;
    public uint CpuLoad;
    public byte TargetDqLayer;
    public int ErrorConcealment;
    public byte ParseOnly;
    public SVideoProperty VideoProperty;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SBufferInfo
{
    public int BufferStatus;
    public ulong InBsTimeStamp;
    public ulong OutYuvTimeStamp;
    public int Width;
    public int Height;
    public int Format;
    public int StrideY;
    public int StrideUV;
    public byte* Dst0;
    public byte* Dst1;
    public byte* Dst2;
}
