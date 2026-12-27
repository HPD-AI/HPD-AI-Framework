#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// Creates OpenH264 providers over a library loaded at run time from <see cref="OpenH264Options.LibraryPath"/> or the
/// system names. HPD bundles no OpenH264 binary.
/// </summary>
/// <remarks>
/// The library must be version 2.7 or later of major version 2. It is bound through unmanaged function pointers, the C
/// form of its interfaces, which stay Native AOT compatible.
/// </remarks>
public sealed class LibOpenH264ProviderFactory : IOpenH264ProviderFactory, IDisposable
{
    private const string Hint =
        "HPD ships no OpenH264 binary. Supply one through OpenH264Options.LibraryPath; see the HPD-Video.Codecs.OpenH264 README, section Licence and patents.";

    private readonly LibOpenH264 library;

    private LibOpenH264ProviderFactory(LibOpenH264 library) => this.library = library;

    /// <inheritdoc />
    public string Implementation => library.Implementation;

    /// <summary>Attempts to load OpenH264.</summary>
    /// <param name="options">Where the library is.</param>
    /// <param name="factory">The factory, which the caller disposes after its providers.</param>
    /// <param name="error">Why loading failed.</param>
    /// <param name="logger">Where the outcome is logged.</param>
    public static bool TryCreate(
        OpenH264Options? options,
        [NotNullWhen(true)] out LibOpenH264ProviderFactory? factory,
        [NotNullWhen(false)] out string? error,
        ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        factory = null;
        if (!LibOpenH264.TryLoad(options?.LibraryPath, out LibOpenH264? library, out error))
        {
            error = $"{error} {Hint}";
            OpenH264Log.LibraryRefused(logger, error);
            return false;
        }

        OpenH264Log.LibraryLoaded(logger, library.Implementation);
        factory = new LibOpenH264ProviderFactory(library);
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateEncoderProvider(
        in OpenH264EncoderSettings settings,
        [NotNullWhen(true)] out IOpenH264EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        provider = LibOpenH264EncoderProvider.TryOpen(library, settings, out reason);
        return provider is not null;
    }

    /// <inheritdoc />
    public bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IOpenH264DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        provider = LibOpenH264DecoderProvider.TryOpen(library, out reason);
        return provider is not null;
    }

    /// <summary>Releases the library. Providers created earlier must be disposed first.</summary>
    public void Dispose() => library.Dispose();
}

/// <summary>The exported functions of OpenH264.</summary>
internal sealed unsafe class LibOpenH264 : IDisposable
{
    private const int TestedMajor = 2;
    private const int MinimumMinor = 7;

    private readonly delegate* unmanaged[Cdecl]<void****, int> createEncoder;
    private readonly delegate* unmanaged[Cdecl]<void***, void> destroyEncoder;
    private readonly delegate* unmanaged[Cdecl]<void****, CLong> createDecoder;
    private readonly delegate* unmanaged[Cdecl]<void***, void> destroyDecoder;
    private IntPtr handle;

    private LibOpenH264(IntPtr handle)
    {
        this.handle = handle;
        createEncoder = (delegate* unmanaged[Cdecl]<void****, int>)NativeLibrary.GetExport(handle, "WelsCreateSVCEncoder");
        destroyEncoder = (delegate* unmanaged[Cdecl]<void***, void>)NativeLibrary.GetExport(handle, "WelsDestroySVCEncoder");
        createDecoder = (delegate* unmanaged[Cdecl]<void****, CLong>)NativeLibrary.GetExport(handle, "WelsCreateDecoder");
        destroyDecoder = (delegate* unmanaged[Cdecl]<void***, void>)NativeLibrary.GetExport(handle, "WelsDestroyDecoder");
        var getVersion = (delegate* unmanaged[Cdecl]<OpenH264Version*, void>)NativeLibrary.GetExport(handle, "WelsGetCodecVersionEx");
        OpenH264Version version;
        getVersion(&version);
        Version = version;
        Implementation = $"OpenH264 {version.Major}.{version.Minor}.{version.Revision}";
    }

    public OpenH264Version Version { get; }

    public string Implementation { get; }

    internal static bool IsSupported(in OpenH264Version version) => version.Major == TestedMajor && version.Minor >= MinimumMinor;

    public static bool TryLoad(string? path, [NotNullWhen(true)] out LibOpenH264? library, [NotNullWhen(false)] out string? error)
    {
        library = null;
        IntPtr handle = IntPtr.Zero;
        if (path is not null)
        {
            if (!NativeLibrary.TryLoad(path, out handle))
            {
                error = $"OpenH264 could not be loaded from '{path}'.";
                return false;
            }
        }
        else
        {
            foreach (string name in SystemNames())
            {
                if (NativeLibrary.TryLoad(name, out handle))
                {
                    break;
                }
            }

            if (handle == IntPtr.Zero)
            {
                error = "No OpenH264 library was found.";
                return false;
            }
        }

        LibOpenH264 loaded;
        try
        {
            loaded = new LibOpenH264(handle);
        }
        catch (EntryPointNotFoundException exception)
        {
            NativeLibrary.Free(handle);
            error = $"The loaded library is not OpenH264: {exception.Message}";
            return false;
        }

        if (!IsSupported(loaded.Version))
        {
            error = $"{loaded.Implementation} is not supported: version {TestedMajor}.{MinimumMinor} or later of {TestedMajor}.x is needed.";
            loaded.Dispose();
            return false;
        }

        library = loaded;
        error = null;
        return true;
    }

    public void*** CreateEncoder()
    {
        void*** encoder = null;
        return createEncoder(&encoder) == 0 ? encoder : null;
    }

    public void DestroyEncoder(void*** encoder) => destroyEncoder(encoder);

    public void*** CreateDecoder()
    {
        void*** decoder = null;
        return createDecoder(&decoder).Value == 0 ? decoder : null;
    }

    public void DestroyDecoder(void*** decoder) => destroyDecoder(decoder);

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            NativeLibrary.Free(handle);
            handle = IntPtr.Zero;
        }
    }

    private static string[] SystemNames() =>
        OperatingSystem.IsWindows() ? ["openh264.dll", "openh264-2.7.0-win64.dll"]
        : OperatingSystem.IsMacOS() ? ["libopenh264.8.dylib", "libopenh264.dylib"]
        : ["libopenh264.so.8", "libopenh264.so"];
}

// An encoder object is a pointer to a pointer to its function table; the slots are in the order of codec_api.h.
internal sealed unsafe class LibOpenH264EncoderProvider : IOpenH264EncoderProvider
{
    private const int InitializeExt = 1;
    private const int GetDefaultParams = 2;
    private const int Uninitialize = 3;
    private const int EncodeFrame = 4;
    private const int ForceIntraFrame = 6;
    private const int SetOption = 7;

    private const int OptionDataFormat = 0;
    private const int OptionFrameRate = 4;
    private const int OptionBitrate = 5;
    private const int OptionTraceLevel = 25;
    private const int VideoFormatI420 = 23;
    private const int AllSpatialLayers = 4;
    private const int FrameTypeSkip = 4;
    private const int RcBitrateMode = 1;
    private const int ConstantSpsPpsId = 0;
    private const int FixedSliceCount = 1;
    private const int SizeLimitedSlices = 3;

    // More than the structure holds, so that a later 2.x with a longer one stays inside it.
    private const int ParameterBytes = 4096;

    private readonly LibOpenH264 library;
    private readonly int width;
    private readonly int height;
    private void*** encoder;
    private SFrameBSInfo* frameInfo;
    private byte[] output = new byte[64 * 1024];

    private LibOpenH264EncoderProvider(LibOpenH264 library, void*** encoder, int width, int height)
    {
        this.library = library;
        this.encoder = encoder;
        this.width = width;
        this.height = height;
        frameInfo = (SFrameBSInfo*)NativeMemory.AllocZeroed((nuint)sizeof(SFrameBSInfo));
    }

    public static LibOpenH264EncoderProvider? TryOpen(LibOpenH264 library, in OpenH264EncoderSettings settings, out string? reason)
    {
        void*** encoder = library.CreateEncoder();
        if (encoder is null)
        {
            reason = "OpenH264 could not create an encoder.";
            return null;
        }

        var provider = new LibOpenH264EncoderProvider(library, encoder, settings.Width, settings.Height);
        int result = provider.Initialize(settings);
        if (result != 0)
        {
            provider.Dispose();
            reason = $"OpenH264 refused the encoder parameters ({result}).";
            return null;
        }

        reason = null;
        return provider;
    }

    internal static byte LevelIdc(H264Level level) => level switch
    {
        H264Level.Level1 => 10,
        H264Level.Level1b => 9,
        H264Level.Level1_1 => 11,
        H264Level.Level1_2 => 12,
        H264Level.Level1_3 => 13,
        H264Level.Level2 => 20,
        H264Level.Level2_1 => 21,
        H264Level.Level2_2 => 22,
        H264Level.Level3 => 30,
        H264Level.Level3_1 => 31,
        H264Level.Level3_2 => 32,
        H264Level.Level4 => 40,
        H264Level.Level4_1 => 41,
        H264Level.Level4_2 => 42,
        H264Level.Level5 => 50,
        H264Level.Level5_1 => 51,
        _ => 52, // OpenH264 stops at 5.2; a lower level than negotiated is allowed.
    };

    public VideoCodecStatus SetRates(int bitrate, double frameRate)
    {
        if (encoder is null)
        {
            return VideoCodecStatus.Disposed;
        }

        float rate = (float)frameRate;
        var info = new SBitrateInfo { Layer = AllSpatialLayers, Bitrate = bitrate };
        return Option(OptionFrameRate, &rate) == 0 && Option(OptionBitrate, &info) == 0
            ? VideoCodecStatus.Success
            : VideoCodecStatus.UnsupportedConfiguration;
    }

    public VideoCodecStatus ForceKeyFrame()
    {
        if (encoder is null)
        {
            return VideoCodecStatus.Disposed;
        }

        // The C table declares two arguments, but the function behind it takes a third, the layer; -1 means all.
        var force = (delegate* unmanaged[Cdecl]<void***, byte, int, int>)(*encoder)[ForceIntraFrame];
        return force(encoder, 1, -1) == 0 ? VideoCodecStatus.Success : VideoCodecStatus.InvalidInput;
    }

    public VideoCodecStatus Encode(in VideoFrame frame, long timestampMilliseconds, out ReadOnlyMemory<byte> accessUnit)
    {
        accessUnit = default;
        if (encoder is null)
        {
            return VideoCodecStatus.Disposed;
        }

        if (frame.Format.Width != width || frame.Format.Height != height)
        {
            return VideoCodecStatus.InvalidInput;
        }

        frameInfo->LayerNum = 0;
        frameInfo->FrameType = 0;
        int result;
        fixed (byte* y = frame.Y.Data.Span)
        fixed (byte* u = frame.U.Data.Span)
        fixed (byte* v = frame.V.Data.Span)
        {
            var picture = new SSourcePicture
            {
                ColorFormat = VideoFormatI420,
                Data0 = y,
                Data1 = u,
                Data2 = v,
                PicWidth = width,
                PicHeight = height,
                TimeStamp = timestampMilliseconds,
            };
            picture.Stride[0] = frame.Y.Stride;
            picture.Stride[1] = frame.U.Stride;
            picture.Stride[2] = frame.V.Stride;
            var encode = (delegate* unmanaged[Cdecl]<void***, SSourcePicture*, SFrameBSInfo*, int>)(*encoder)[EncodeFrame];
            result = encode(encoder, &picture, frameInfo);
        }

        if (result != 0)
        {
            return VideoCodecStatus.InvalidInput;
        }

        if (frameInfo->FrameType == FrameTypeSkip)
        {
            return VideoCodecStatus.Success;
        }

        // Each layer is its NAL units back to back, start codes included.
        int length = 0;
        for (int layer = 0; layer < frameInfo->LayerNum; layer++)
        {
            ref SLayerBSInfo info = ref frameInfo->LayerInfo[layer];
            int bytes = 0;
            for (int nal = 0; nal < info.NalCount; nal++)
            {
                bytes += info.NalLengthInByte[nal];
            }

            if (length + bytes > output.Length)
            {
                Array.Resize(ref output, Math.Max(output.Length * 2, length + bytes));
            }

            new ReadOnlySpan<byte>(info.BsBuf, bytes).CopyTo(output.AsSpan(length));
            length += bytes;
        }

        accessUnit = output.AsMemory(0, length);
        return VideoCodecStatus.Success;
    }

    public void Dispose()
    {
        if (encoder is not null)
        {
            ((delegate* unmanaged[Cdecl]<void***, int>)(*encoder)[Uninitialize])(encoder);
            library.DestroyEncoder(encoder);
            encoder = null;
            NativeMemory.Free(frameInfo);
            frameInfo = null;
        }
    }

    private int Initialize(in OpenH264EncoderSettings settings)
    {
        // The library's own log goes to standard error; errors are reported through statuses here.
        int quiet = 0;
        Option(OptionTraceLevel, &quiet);

        void* buffer = NativeMemory.AllocZeroed(ParameterBytes);
        try
        {
            var parameters = (SEncParamExt*)buffer;
            int result = ((delegate* unmanaged[Cdecl]<void***, SEncParamExt*, int>)(*encoder)[GetDefaultParams])(encoder, parameters);
            if (result != 0)
            {
                return result;
            }

            parameters->UsageType = settings.ScreenContent ? 1 : 0;
            parameters->PicWidth = settings.Width;
            parameters->PicHeight = settings.Height;
            parameters->TargetBitrate = settings.Bitrate;
            parameters->MaxBitrate = 0; // Unspecified.
            parameters->RcMode = RcBitrateMode;
            parameters->MaxFrameRate = (float)settings.FrameRate;
            parameters->EnableFrameSkip = 1;
            parameters->IntraPeriod = (uint)settings.KeyFrameInterval;
            parameters->SpsPpsIdStrategy = ConstantSpsPpsId;
            parameters->MaxNalSize = 0;
            parameters->MultipleThreadIdc = (ushort)settings.Threads;
            parameters->TemporalLayerNum = 1;
            parameters->SpatialLayerNum = 1;

            ref SSpatialLayerConfig layer = ref parameters->SpatialLayers[0];
            layer.VideoWidth = settings.Width;
            layer.VideoHeight = settings.Height;
            layer.FrameRate = (float)settings.FrameRate;
            layer.SpatialBitrate = settings.Bitrate;
            layer.MaxSpatialBitrate = 0;
            layer.LevelIdc = settings.Level is H264Level level ? LevelIdc(level) : 0;
            layer.SliceArgument.SliceNum = 1;
            if (settings.Mode == H264PacketizationMode.SingleNal)
            {
                layer.SliceArgument.SliceMode = SizeLimitedSlices;
                layer.SliceArgument.SliceSizeConstraint = (uint)settings.MaxSliceSize;
            }
            else
            {
                layer.SliceArgument.SliceMode = FixedSliceCount;
            }

            result = ((delegate* unmanaged[Cdecl]<void***, SEncParamExt*, int>)(*encoder)[InitializeExt])(encoder, parameters);
            if (result != 0)
            {
                return result;
            }

            int format = VideoFormatI420;
            return Option(OptionDataFormat, &format);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    private int Option(int option, void* value) =>
        ((delegate* unmanaged[Cdecl]<void***, int, void*, int>)(*encoder)[SetOption])(encoder, option, value);
}

// The decoder's long returns are 32 bits on 64-bit Windows, which CLong follows.
internal sealed unsafe class LibOpenH264DecoderProvider : IOpenH264DecoderProvider
{
    private const int Initialize = 0;
    private const int Uninitialize = 1;
    private const int DecodeFrameNoDelay = 3;
    private const int SetOption = 8;

    private const int OptionTraceLevel = 9;
    private const int ErrorConcealmentDisabled = 0;
    private const int BitstreamAvc = 0;
    private const int VideoFormatI420 = 23;

    private readonly LibOpenH264 library;
    private void*** decoder;

    private LibOpenH264DecoderProvider(LibOpenH264 library, void*** decoder)
    {
        this.library = library;
        this.decoder = decoder;
    }

    public static LibOpenH264DecoderProvider? TryOpen(LibOpenH264 library, out string? reason)
    {
        void*** decoder = library.CreateDecoder();
        if (decoder is null)
        {
            reason = "OpenH264 could not create a decoder.";
            return null;
        }

        int quiet = 0;
        ((delegate* unmanaged[Cdecl]<void***, int, void*, CLong>)(*decoder)[SetOption])(decoder, OptionTraceLevel, &quiet);

        var parameters = new SDecodingParam
        {
            ErrorConcealment = ErrorConcealmentDisabled,
            ParseOnly = 0,
            TargetDqLayer = byte.MaxValue,
            VideoProperty = new SVideoProperty { Size = (uint)sizeof(SVideoProperty), VideoBsType = BitstreamAvc },
        };
        CLong result = ((delegate* unmanaged[Cdecl]<void***, SDecodingParam*, CLong>)(*decoder)[Initialize])(decoder, &parameters);
        if (result.Value != 0)
        {
            library.DestroyDecoder(decoder);
            reason = $"OpenH264 refused the decoder parameters ({result.Value}).";
            return null;
        }

        reason = null;
        return new LibOpenH264DecoderProvider(library, decoder);
    }

    public OpenH264DecodingState Decode(ReadOnlySpan<byte> accessUnit, out OpenH264Picture picture)
    {
        picture = default;
        if (decoder is null)
        {
            return OpenH264DecodingState.InitialOptExpected;
        }

        byte** planes = stackalloc byte*[3];
        planes[0] = planes[1] = planes[2] = null;
        SBufferInfo info = default;
        OpenH264DecodingState state;
        fixed (byte* source = accessUnit)
        {
            var decode = (delegate* unmanaged[Cdecl]<void***, byte*, int, byte**, SBufferInfo*, int>)(*decoder)[DecodeFrameNoDelay];
            state = (OpenH264DecodingState)decode(decoder, source, accessUnit.Length, planes, &info);
        }

        if (info.BufferStatus != 1 || info.Width <= 0 || info.Height <= 0 || planes[0] is null)
        {
            return state;
        }

        if (info.Format != VideoFormatI420)
        {
            return state | OpenH264DecodingState.InvalidArgument;
        }

        int chromaWidth = (info.Width + 1) / 2;
        int chromaHeight = (info.Height + 1) / 2;
        int lumaLength = (info.StrideY * (info.Height - 1)) + info.Width;
        int chromaLength = (info.StrideUV * (chromaHeight - 1)) + chromaWidth;
        picture = new OpenH264Picture(
            info.Width,
            info.Height,
            new ReadOnlySpan<byte>(planes[0], lumaLength),
            info.StrideY,
            new ReadOnlySpan<byte>(planes[1], chromaLength),
            new ReadOnlySpan<byte>(planes[2], chromaLength),
            info.StrideUV);
        return state;
    }

    public void Dispose()
    {
        if (decoder is not null)
        {
            ((delegate* unmanaged[Cdecl]<void***, CLong>)(*decoder)[Uninitialize])(decoder);
            library.DestroyDecoder(decoder);
            decoder = null;
        }
    }
}
