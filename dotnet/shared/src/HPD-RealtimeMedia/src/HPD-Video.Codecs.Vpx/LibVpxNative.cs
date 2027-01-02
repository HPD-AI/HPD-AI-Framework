#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace HPD.Video.Codecs.Vpx;

// Where the fields of vpx_codec_cx_pkt_t's compressed frame are. duration is an unsigned long, which is 4 bytes on win64.
internal readonly record struct Vp8PacketLayout(int Buffer, int Size, int PresentationTime, int Duration, int DurationSize, int Flags)
{
    // Linux and macOS (LP64).
    public static Vp8PacketLayout Lp64 => new(8, 16, 24, 32, 8, 40);

    // Windows (LLP64).
    public static Vp8PacketLayout Win64 => new(8, 16, 24, 32, 4, 36);
}

// libvpx 1.17.0: ABI versions, constants and the offsets of the structures the binding reads and writes (the same on the five
// supported platforms, except the packet's).
internal static unsafe class LibVpxAbi
{
    public const int EncoderAbiVersion = 39;
    public const int DecoderAbiVersion = 12;

    // vpx_codec_ctx_t is 56 bytes, vpx_codec_enc_cfg_t 504 and vpx_image_t 136; each buffer has room to spare.
    public const int ContextSize = 64;
    public const int ConfigBufferSize = 1024;
    public const int ImageBufferSize = 256;

    // vpx_codec_enc_cfg_t offsets.
    public const int Threads = 4;
    public const int Width = 12;
    public const int Height = 16;
    public const int TimebaseNumerator = 28;
    public const int TimebaseDenominator = 32;
    public const int ErrorResilient = 36;
    public const int Pass = 40;
    public const int LagInFrames = 44;
    public const int DropFrameThreshold = 48;
    public const int ResizeAllowed = 52;
    public const int EndUsage = 72;
    public const int TargetBitrate = 112;
    public const int MinQuantizer = 116;
    public const int MaxQuantizer = 120;
    public const int UndershootPercent = 124;
    public const int OvershootPercent = 128;
    public const int BufferSize = 132;
    public const int BufferInitialSize = 136;
    public const int BufferOptimalSize = 140;
    public const int KeyFrameMode = 160;
    public const int KeyFrameMinDistance = 164;
    public const int KeyFrameMaxDistance = 168;
    public const int TemporalLayers = 216;
    public const int TemporalTargetBitrates = 220;
    public const int TemporalRateDecimators = 240;
    public const int TemporalPeriodicity = 260;
    public const int TemporalLayerIds = 264;

    // vpx_image_t offsets.
    public const int ImageFormat = 0;
    public const int ImageDisplayWidth = 24;
    public const int ImageDisplayHeight = 28;
    public const int ImagePlanes = 48;
    public const int ImageStrides = 80;

    public const int FormatI420 = 0x102;
    public const int FormatNv12 = 0x109;

    public const uint OnePass = 0;
    public const uint ConstantBitrate = 1;
    public const uint KeyFramesDisabled = 0;
    public const uint KeyFramesAutomatic = 1;
    public const uint BufferSizeMilliseconds = 1000;
    public const uint BufferInitialMilliseconds = 500;
    public const uint BufferOptimalMilliseconds = 600;

    // Of error_resilient: no frame changes the probabilities that the next one starts from, so any may be left out.
    public const uint ErrorResilientDefault = 1;

    // Frame flags (vpx_encoder.h, vp8cx.h). libvpx's three pictures are called last, golden and alternative.
    public const int ForceKeyFrame = 1;
    public const int NoReferenceGolden = 1 << 17;
    public const int NoUpdateLast = 1 << 18;
    public const int NoUpdateEntropy = 1 << 20;
    public const int NoReferenceAlternative = 1 << 21;
    public const int NoUpdateGolden = 1 << 22;
    public const int NoUpdateAlternative = 1 << 23;
    public const int CompressedFramePacket = 0;
    public const uint FrameIsKey = 1;
    public const uint FrameIsDroppable = 2;

    // Control ids (vp8cx.h, vp8dx.h).
    public const int SetCpuUsed = 13;
    public const int SetNoiseSensitivity = 15;
    public const int SetStaticThreshold = 17;
    public const int SetTokenPartitions = 18;
    public const int SetMaxIntraBitratePercent = 26;
    public const int SetScreenContentMode = 31;
    public const int SetTemporalLayerId = 30;
    public const int GetFrameCorrupted = 257;

    public static Vp8PacketLayout PlatformPacketLayout { get; } =
        OperatingSystem.IsWindows() ? Vp8PacketLayout.Win64 : Vp8PacketLayout.Lp64;

    public static Vp8EncodedPacket ReadPacket(byte* packet, Vp8PacketLayout layout)
    {
        byte* data = *(byte**)(packet + layout.Buffer);
        int length = checked((int)*(nuint*)(packet + layout.Size));
        uint flags = *(uint*)(packet + layout.Flags);
        return new Vp8EncodedPacket(new ReadOnlySpan<byte>(data, length), (flags & FrameIsKey) != 0, (flags & FrameIsDroppable) != 0);
    }
}

// The libvpx entry points as unmanaged function pointers resolved from a loaded library. long and unsigned long are CLong and
// CULong: 4 bytes on Windows, pointer-sized elsewhere.
internal sealed unsafe class LibVpxNative : IDisposable
{
    public const int Ok = 0;

    // vpx_codec_control_ is variadic. On Apple arm64, variadic arguments are passed on the stack while fixed arguments use
    // registers, so the call pads the remaining argument registers and the value lands in the first stack slot.
    private static readonly bool VariadicArgumentsOnStack =
        (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsMacCatalyst()) &&
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private readonly IntPtr library;
    private readonly delegate* unmanaged[Cdecl]<IntPtr> versionString;
    private readonly delegate* unmanaged[Cdecl]<IntPtr> encoderInterface;
    private readonly delegate* unmanaged[Cdecl]<IntPtr> decoderInterface;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, int> encoderConfigDefault;
    private readonly delegate* unmanaged[Cdecl]<void*, IntPtr, byte*, CLong, int, int> encoderInit;
    private readonly delegate* unmanaged[Cdecl]<void*, byte*, int> encoderConfigSet;
    private readonly delegate* unmanaged[Cdecl]<void*, byte*, long, CULong, CLong, CULong, int> encode;
    private readonly delegate* unmanaged[Cdecl]<void*, void**, byte*> getData;
    private readonly delegate* unmanaged[Cdecl]<void*, IntPtr, void*, CLong, int, int> decoderInit;
    private readonly delegate* unmanaged[Cdecl]<void*, byte*, uint, void*, CLong, int> decode;
    private readonly delegate* unmanaged[Cdecl]<void*, void**, byte*> getFrame;
    private readonly delegate* unmanaged[Cdecl]<void*, int> destroy;
    private readonly delegate* unmanaged[Cdecl]<int, IntPtr> errorString;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, uint, uint, uint, byte*, byte*> wrapImage;
    private readonly IntPtr control;
    private bool disposed;

    private LibVpxNative(IntPtr library)
    {
        this.library = library;
        versionString = (delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_version_str");
        encoderInterface = (delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_vp8_cx");
        decoderInterface = (delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_vp8_dx");
        encoderConfigDefault = (delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, int>)Export("vpx_codec_enc_config_default");
        encoderInit = (delegate* unmanaged[Cdecl]<void*, IntPtr, byte*, CLong, int, int>)Export("vpx_codec_enc_init_ver");
        encoderConfigSet = (delegate* unmanaged[Cdecl]<void*, byte*, int>)Export("vpx_codec_enc_config_set");
        encode = (delegate* unmanaged[Cdecl]<void*, byte*, long, CULong, CLong, CULong, int>)Export("vpx_codec_encode");
        getData = (delegate* unmanaged[Cdecl]<void*, void**, byte*>)Export("vpx_codec_get_cx_data");
        decoderInit = (delegate* unmanaged[Cdecl]<void*, IntPtr, void*, CLong, int, int>)Export("vpx_codec_dec_init_ver");
        decode = (delegate* unmanaged[Cdecl]<void*, byte*, uint, void*, CLong, int>)Export("vpx_codec_decode");
        getFrame = (delegate* unmanaged[Cdecl]<void*, void**, byte*>)Export("vpx_codec_get_frame");
        destroy = (delegate* unmanaged[Cdecl]<void*, int>)Export("vpx_codec_destroy");
        errorString = (delegate* unmanaged[Cdecl]<int, IntPtr>)Export("vpx_codec_err_to_string");
        wrapImage = (delegate* unmanaged[Cdecl]<byte*, int, uint, uint, uint, byte*, byte*>)Export("vpx_img_wrap");
        control = Export("vpx_codec_control_");
    }

    public string Version => Marshal.PtrToStringUTF8(versionString()) ?? string.Empty;

    public static bool TryLoad(
        string? path,
        [NotNullWhen(true)] out LibVpxNative? native,
        [NotNullWhen(false)] out string? error)
    {
        native = null;
        IntPtr handle;
        if (path is not null)
        {
            if (!NativeLibrary.TryLoad(path, out handle))
            {
                error = $"libvpx could not be loaded from '{path}'.";
                return false;
            }
        }
        else if (!TryLoadBundled(out handle) && !TryLoadSystem(out handle))
        {
            error = "libvpx was not found: reference HPD-Video.Codecs.Vpx.Native, install libvpx 1.17, or set LibVpxOptions.LibraryPath.";
            return false;
        }

        LibVpxNative loaded;
        try
        {
            loaded = new LibVpxNative(handle);
        }
        catch (EntryPointNotFoundException ex)
        {
            NativeLibrary.Free(handle);
            error = $"The loaded library is not a libvpx with VP8: {ex.Message}";
            return false;
        }

        // The version comes first: the structures and the calls below assume it.
        string version = loaded.Version;
        error = IsSupportedVersion(version)
            ? loaded.CheckAbi(LibVpxAbi.EncoderAbiVersion, LibVpxAbi.DecoderAbiVersion)
            : $"libvpx {version} is not supported: this binding is for libvpx 1.17.";
        if (error is not null)
        {
            loaded.Dispose();
            return false;
        }

        native = loaded;
        return true;
    }

    public static bool IsSupportedVersion(string version)
    {
        ReadOnlySpan<char> number = version.AsSpan().TrimStart('v');
        return number.StartsWith("1.17", StringComparison.Ordinal) && (number.Length == 4 || number[4] is '.' or '-');
    }

    // Initialises an encoder and a decoder at the given ABI versions, and reports why the library refused either.
    public string? CheckAbi(int encoderAbiVersion, int decoderAbiVersion)
    {
        byte* config = (byte*)NativeMemory.AllocZeroed(LibVpxAbi.ConfigBufferSize);
        void* context = NativeMemory.AllocZeroed(LibVpxAbi.ContextSize);
        try
        {
            int status = EncoderConfigDefault(config);
            if (status != Ok)
            {
                return $"libvpx gave no VP8 encoder configuration: {ErrorString(status)}.";
            }

            status = EncoderInit(context, config, encoderAbiVersion);
            if (status != Ok)
            {
                return $"libvpx refused encoder ABI {encoderAbiVersion}: {ErrorString(status)}.";
            }

            Destroy(context);
            NativeMemory.Clear(context, LibVpxAbi.ContextSize);
            status = DecoderInit(context, decoderAbiVersion);
            if (status != Ok)
            {
                return $"libvpx refused decoder ABI {decoderAbiVersion}: {ErrorString(status)}.";
            }

            Destroy(context);
            return null;
        }
        finally
        {
            NativeMemory.Free(context);
            NativeMemory.Free(config);
        }
    }

    public int EncoderConfigDefault(byte* config) => encoderConfigDefault(encoderInterface(), config, 0);

    public int EncoderInit(void* context, byte* config, int abiVersion) =>
        encoderInit(context, encoderInterface(), config, new CLong(0), abiVersion);

    public int EncoderConfigSet(void* context, byte* config) => encoderConfigSet(context, config);

    // The deadline is VPX_DL_REALTIME.
    public int Encode(void* context, byte* image, long presentationTime, uint duration, int flags) =>
        encode(context, image, presentationTime, new CULong(duration), new CLong(flags), new CULong(1u));

    public byte* GetData(void* context, void** iterator) => getData(context, iterator);

    public int DecoderInit(void* context, int abiVersion)
    {
        // vpx_codec_dec_cfg_t: threads, width, height; the size comes from the stream.
        uint* config = stackalloc uint[3] { 1, 0, 0 };
        return decoderInit(context, decoderInterface(), config, new CLong(0), abiVersion);
    }

    public int Decode(void* context, byte* data, uint length) => decode(context, data, length, null, new CLong(0));

    public byte* GetFrame(void* context, void** iterator) => getFrame(context, iterator);

    public int Destroy(void* context) => destroy(context);

    public byte* WrapImage(byte* image, int format, uint width, uint height, uint alignment, byte* data) =>
        wrapImage(image, format, width, height, alignment, data);

    public string ErrorString(int status) => Marshal.PtrToStringUTF8(errorString(status)) ?? $"error {status}";

    /// <summary>Calls <c>vpx_codec_control_(ctx, id, int value)</c>.</summary>
    public int Control(void* context, int id, int value)
    {
        if (VariadicArgumentsOnStack)
        {
            var call = (delegate* unmanaged[Cdecl]<void*, int, long, long, long, long, long, long, int, int>)control;
            return call(context, id, 0, 0, 0, 0, 0, 0, value);
        }

        var plain = (delegate* unmanaged[Cdecl]<void*, int, int, int>)control;
        return plain(context, id, value);
    }

    /// <summary>Calls <c>vpx_codec_control_(ctx, id, int* value)</c>.</summary>
    public int ControlGet(void* context, int id, int* value)
    {
        if (VariadicArgumentsOnStack)
        {
            var call = (delegate* unmanaged[Cdecl]<void*, int, long, long, long, long, long, long, int*, int>)control;
            return call(context, id, 0, 0, 0, 0, 0, 0, value);
        }

        var plain = (delegate* unmanaged[Cdecl]<void*, int, int*, int>)control;
        return plain(context, id, value);
    }

    public void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            NativeLibrary.Free(library);
        }
    }

    private IntPtr Export(string name) => NativeLibrary.GetExport(library, name);

    // The HPD-Video.Codecs.Vpx.Native build: in runtimes/<rid>/native under the application (a project reference copies it
    // there), or wherever the application's own native probing puts a package's native assets.
    private static bool TryLoadBundled(out IntPtr handle)
    {
        string file = OperatingSystem.IsWindows() ? "vpx.dll" : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "libvpx.dylib" : "libvpx.so";
        string runtimes = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file);
        if (File.Exists(runtimes) && NativeLibrary.TryLoad(runtimes, out handle))
        {
            return true;
        }

        return NativeLibrary.TryLoad("vpx", typeof(LibVpxNative).Assembly, DllImportSearchPath.AssemblyDirectory, out handle);
    }

    private static bool TryLoadSystem(out IntPtr handle)
    {
        ReadOnlySpan<string> names = OperatingSystem.IsWindows()
            ? ["vpx.dll"]
            : OperatingSystem.IsMacOS() ? ["libvpx.12.dylib", "libvpx.dylib"] : ["libvpx.so.12", "libvpx.so"];
        foreach (string name in names)
        {
            if (NativeLibrary.TryLoad(name, out handle))
            {
                return true;
            }
        }

        handle = IntPtr.Zero;
        return false;
    }
}
