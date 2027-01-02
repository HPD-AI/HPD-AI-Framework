#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Opus;

/// <summary>
/// Configures <see cref="LibOpusCodecProviderFactory"/>.
/// </summary>
public sealed class LibOpusOptions
{
    /// <summary>
    /// Gets the explicit path to the libopus shared library. When null, the libopus bundled by
    /// <c>HPD-Audio.Codecs.Opus.Native</c> is used if the application has it, and otherwise the
    /// platform library search with the usual names (<c>opus</c>, <c>libopus.so.0</c>, <c>libopus.0.dylib</c>).
    /// </summary>
    public string? LibraryPath { get; init; }

    /// <summary>Gets the encoder complexity, 0 (fastest) to 10 (best).</summary>
    public int Complexity { get; init; } = 9;

    /// <summary>
    /// Gets the packet loss percentage the encoder plans for when in-band FEC is negotiated.
    /// libopus only adds FEC data when this is above zero.
    /// </summary>
    public int ExpectedPacketLossPercent { get; init; } = 10;
}

/// <summary>
/// Creates Opus encoder and decoder providers backed by the native libopus library, loaded at
/// runtime: an explicit <see cref="LibOpusOptions.LibraryPath"/>, else the build bundled by
/// <c>HPD-Audio.Codecs.Opus.Native</c>, else a system libopus.
/// </summary>
/// <remarks>
/// <para>
/// The library is bound through unmanaged function pointers, which stay Native AOT compatible and
/// let a missing library fail in <see cref="TryCreate"/> instead of as a type-load error.
/// </para>
/// <para>
/// <c>opus_encoder_ctl</c> is a C variadic function. On Apple arm64, variadic arguments are passed
/// on the stack while fixed arguments use registers, so a plain three-argument binding would hand
/// libopus a garbage value. There the call pads the eight argument registers so the value lands in
/// the first stack slot; elsewhere the plain binding matches the platform ABI.
/// </para>
/// </remarks>
public sealed unsafe class LibOpusCodecProviderFactory : IOpusCodecProviderFactory, IDisposable
{
    private const int DefaultSpeechBitrate = 32_000;
    private const int DefaultMusicBitrate = 96_000;

    private readonly LibOpusOptions options;
    private readonly LibOpusNative native;

    private LibOpusCodecProviderFactory(LibOpusOptions options, LibOpusNative native)
    {
        this.options = options;
        this.native = native;
        Version = native.GetVersion();
    }

    /// <summary>Gets the libopus version string, for example <c>libopus 1.4</c>.</summary>
    public string Version { get; }

    /// <summary>
    /// Gets a value indicating whether the loaded libopus exports <c>opus_packet_has_lbrr</c>
    /// (libopus 1.5 and later), so decoders can tell whether a packet carries in-band FEC (LBRR) data.
    /// Without it, <see cref="IOpusDecoderProvider.PacketHasLbrr"/> returns null and FEC recovery is
    /// attempted on every packet, as libopus before 1.5 requires.
    /// </summary>
    public bool CanInspectLbrr => native.CanInspectLbrr;

    /// <summary>Attempts to load libopus and create a factory.</summary>
    /// <param name="options">The library location and encoder settings.</param>
    /// <param name="factory">The factory on success.</param>
    /// <param name="error">Why loading failed, or null on success.</param>
    public static bool TryCreate(LibOpusOptions? options, out LibOpusCodecProviderFactory? factory, out string? error) =>
        TryCreateCore(options, resolveOptionalExports: true, out factory, out error);

    /// <summary>
    /// Loads libopus; <paramref name="resolveOptionalExports"/> false skips the exports added after
    /// libopus 1.0, so the factory behaves as it does on an older library.
    /// </summary>
    internal static bool TryCreateCore(LibOpusOptions? options, bool resolveOptionalExports, out LibOpusCodecProviderFactory? factory, out string? error)
    {
        options ??= new LibOpusOptions();
        factory = null;
        if (!LibOpusNative.TryLoad(options.LibraryPath, resolveOptionalExports, out LibOpusNative? native, out error))
        {
            return false;
        }

        factory = new LibOpusCodecProviderFactory(options, native!);
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateDecoderProvider(in EncodedAudioFormat format, OpusCodecOptions options, out IOpusDecoderProvider provider)
    {
        provider = null!;
        if (!IsSupportedRate(format.SampleRate) || format.ChannelCount is not (1 or 2))
        {
            return false;
        }

        IntPtr decoder = native.CreateDecoder(format.SampleRate, format.ChannelCount, out int error);
        if (decoder == IntPtr.Zero || error != LibOpusNative.Ok)
        {
            return false;
        }

        provider = new LibOpusDecoderProvider(native, decoder, format.SampleRate, format.ChannelCount);
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateEncoderProvider(
        in AudioFormat inputFormat,
        in EncodedAudioFormat outputFormat,
        OpusCodecOptions options,
        AudioEncodingOptions encoding,
        out IOpusEncoderProvider provider)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        encoding.Validate();
        provider = null!;
        if (!IsSupportedRate(inputFormat.SampleRate) || inputFormat.ChannelCount is not (1 or 2))
        {
            return false;
        }

        // Music gets libopus' general audio mode, at its own rate, and is sent through every silence: DTX is a permission of
        // the peer, not a demand.
        bool music = encoding.Content == AudioContent.Music;
        int bitrate = encoding.Bitrate ?? (music ? DefaultMusicBitrate : DefaultSpeechBitrate);
        IntPtr encoder = native.CreateEncoder(
            inputFormat.SampleRate, inputFormat.ChannelCount, music ? LibOpusNative.ApplicationAudio : LibOpusNative.ApplicationVoip, out int error);
        if (encoder == IntPtr.Zero || error != LibOpusNative.Ok)
        {
            return false;
        }

        bool fec = TryGetBoolean(outputFormat, EncodedAudioParameter.OpusUseInBandFec);
        bool dtx = !music && TryGetBoolean(outputFormat, EncodedAudioParameter.OpusDtx);
        if (native.EncoderCtl(encoder, LibOpusNative.SetBitrateRequest, bitrate) != LibOpusNative.Ok ||
            native.EncoderCtl(encoder, LibOpusNative.SetComplexityRequest, this.options.Complexity) != LibOpusNative.Ok ||
            !TrySetInBandFec(encoder, fec, music) ||
            // Told from the first packet: left to find out, libopus codes music as speech for its first few hundred milliseconds.
            (music && native.EncoderCtl(encoder, LibOpusNative.SetSignalRequest, LibOpusNative.SignalMusic) != LibOpusNative.Ok) ||
            native.EncoderCtl(encoder, LibOpusNative.SetPacketLossPercRequest, fec ? this.options.ExpectedPacketLossPercent : 0) != LibOpusNative.Ok ||
            native.EncoderCtl(encoder, LibOpusNative.SetDtxRequest, dtx ? 1 : 0) != LibOpusNative.Ok)
        {
            native.DestroyEncoder(encoder);
            return false;
        }

        provider = new LibOpusEncoderProvider(native, encoder, inputFormat, outputFormat, bitrate);
        return true;
    }

    // The plain setting makes libopus leave its music coding for its speech coding once it plans for loss, to have FEC to
    // send. Value 2 (libopus 1.5) adds FEC without that; an older library refuses it and takes the plain one.
    private bool TrySetInBandFec(IntPtr encoder, bool fec, bool music) =>
        (fec && music && native.EncoderCtl(encoder, LibOpusNative.SetInbandFecRequest, 2) == LibOpusNative.Ok) ||
        native.EncoderCtl(encoder, LibOpusNative.SetInbandFecRequest, fec ? 1 : 0) == LibOpusNative.Ok;

    /// <summary>Releases the library handle. Providers created earlier must be disposed first.</summary>
    public void Dispose()
    {
        native.Dispose();
    }

    /// <summary>Reads an encoder setting back; used to verify the variadic call binding.</summary>
    internal static int GetEncoderSetting(IOpusEncoderProvider provider, int getRequest)
    {
        var libOpus = (LibOpusEncoderProvider)provider;
        return libOpus.GetSetting(getRequest);
    }

    private static bool IsSupportedRate(int sampleRate) => sampleRate is 8000 or 12000 or 16000 or 24000 or 48000;

    private static bool TryGetBoolean(in EncodedAudioFormat format, EncodedAudioParameter parameter)
    {
        return format.Parameters is { } parameters &&
            parameters.TryGet(parameter, out EncodedAudioFormatParameter value) &&
            value.BooleanValue;
    }
}

internal sealed unsafe class LibOpusDecoderProvider : IOpusDecoderProvider
{
    private readonly LibOpusNative native;
    private readonly int sampleRate;
    private readonly int channels;
    private IntPtr decoder;

    public LibOpusDecoderProvider(LibOpusNative native, IntPtr decoder, int sampleRate, int channels)
    {
        this.native = native;
        this.decoder = decoder;
        this.sampleRate = sampleRate;
        this.channels = channels;
        OutputFormat = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = sampleRate, ChannelCount = channels };
    }

    public AudioFormat OutputFormat { get; }

    public bool? PacketHasLbrr(ReadOnlySpan<byte> packet) => native.PacketHasLbrr(packet);

    public AudioCodecStatus Decode(
        ReadOnlySpan<byte> payload,
        DecodeMode mode,
        TimeSpan duration,
        bool inBandFecNegotiated,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (decoder == IntPtr.Zero)
        {
            return AudioCodecStatus.Disposed;
        }

        int capacity = destination.Length / (2 * channels);
        int frameSize;
        bool decodeFec = false;
        switch (mode)
        {
            case DecodeMode.Primary:
                // The packet says how long it is; offer the whole destination.
                frameSize = capacity;
                break;
            case DecodeMode.ConcealLoss:
                frameSize = SamplesFor(duration);
                payload = default;
                break;
            case DecodeMode.RecoverPreviousFromFec:
                // RFC 6716 section 2.1.7: decode the next packet's FEC data for the lost one.
                frameSize = SamplesFor(duration);
                decodeFec = inBandFecNegotiated;
                break;
            default:
                return AudioCodecStatus.InvalidInput;
        }

        if (frameSize <= 0)
        {
            return AudioCodecStatus.InvalidInput;
        }

        if (frameSize > capacity)
        {
            return AudioCodecStatus.DestinationTooSmall;
        }

        int samples;
        fixed (byte* data = payload)
        fixed (byte* pcm = destination)
        {
            samples = native.Decode(
                decoder,
                payload.IsEmpty ? null : data,
                payload.Length,
                (short*)pcm,
                frameSize,
                decodeFec ? 1 : 0);
        }

        if (samples < 0)
        {
            return samples == LibOpusNative.BufferTooSmall ? AudioCodecStatus.DestinationTooSmall : AudioCodecStatus.InvalidInput;
        }

        bytesWritten = samples * channels * 2;
        return AudioCodecStatus.Success;
    }

    public void Dispose()
    {
        if (decoder != IntPtr.Zero)
        {
            native.DestroyDecoder(decoder);
            decoder = IntPtr.Zero;
        }
    }

    private int SamplesFor(TimeSpan duration)
    {
        // libopus frames are multiples of 2.5 ms; round to the nearest valid size.
        long samples = (long)Math.Round(duration.TotalSeconds * sampleRate);
        long quantum = sampleRate / 400;
        return (int)(Math.Max(quantum, Math.Round(samples / (double)quantum) * quantum));
    }
}

internal sealed unsafe class LibOpusEncoderProvider : IOpusEncoderProvider
{
    private readonly LibOpusNative native;
    private IntPtr encoder;

    public LibOpusEncoderProvider(LibOpusNative native, IntPtr encoder, AudioFormat inputFormat, EncodedAudioFormat outputFormat, int configuredBitrate)
    {
        this.native = native;
        this.encoder = encoder;
        ConfiguredBitrate = configuredBitrate;
        InputFormat = inputFormat;
        OutputFormat = outputFormat;
    }

    public AudioFormat InputFormat { get; }

    public EncodedAudioFormat OutputFormat { get; }

    public int ConfiguredBitrate { get; }

    public AudioCodecStatus SetBitrate(int bitrate)
    {
        if (encoder == IntPtr.Zero)
        {
            return AudioCodecStatus.Disposed;
        }

        return native.EncoderCtl(encoder, LibOpusNative.SetBitrateRequest, bitrate) == LibOpusNative.Ok
            ? AudioCodecStatus.Success
            : AudioCodecStatus.InvalidInput;
    }

    public AudioCodecStatus Encode(ReadOnlySpan<byte> pcm, int samplesPerChannel, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (encoder == IntPtr.Zero)
        {
            return AudioCodecStatus.Disposed;
        }

        // Opus frames are 2.5, 5, 10, 20, 40, or 60 ms.
        int sampleRate = InputFormat.SampleRate;
        if (samplesPerChannel * 400 % sampleRate != 0 ||
            samplesPerChannel * 400 / sampleRate is not (1 or 2 or 4 or 8 or 16 or 24) ||
            pcm.Length < samplesPerChannel * InputFormat.ChannelCount * 2)
        {
            return AudioCodecStatus.InvalidInput;
        }

        int written;
        fixed (byte* input = pcm)
        fixed (byte* output = destination)
        {
            written = native.Encode(encoder, (short*)input, samplesPerChannel, output, destination.Length);
        }

        if (written < 0)
        {
            return written == LibOpusNative.BufferTooSmall ? AudioCodecStatus.DestinationTooSmall : AudioCodecStatus.InvalidInput;
        }

        bytesWritten = written;
        return AudioCodecStatus.Success;
    }

    internal int GetSetting(int getRequest)
    {
        int value = int.MinValue;
        int status = native.EncoderCtlGet(encoder, getRequest, &value);
        return status == LibOpusNative.Ok ? value : int.MinValue;
    }

    public void Dispose()
    {
        if (encoder != IntPtr.Zero)
        {
            native.DestroyEncoder(encoder);
            encoder = IntPtr.Zero;
        }
    }
}

/// <summary>
/// The libopus entry points as unmanaged function pointers resolved from a loaded library.
/// </summary>
internal sealed unsafe class LibOpusNative : IDisposable
{
    internal const int Ok = 0;
    internal const int BufferTooSmall = -2;
    internal const int ApplicationVoip = 2048;
    internal const int ApplicationAudio = 2049;
    internal const int SetSignalRequest = 4024;
    internal const int SignalMusic = 3002;
    internal const int SetBitrateRequest = 4002;
    internal const int GetBitrateRequest = 4003;
    internal const int SetComplexityRequest = 4010;
    internal const int GetComplexityRequest = 4011;
    internal const int SetInbandFecRequest = 4012;
    internal const int GetInbandFecRequest = 4013;
    internal const int SetPacketLossPercRequest = 4014;
    internal const int GetPacketLossPercRequest = 4015;
    internal const int SetDtxRequest = 4016;
    internal const int GetDtxRequest = 4017;

    private static readonly bool VariadicArgumentsOnStack =
        OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsMacCatalyst()
            ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            : false;

    private readonly IntPtr library;
    private readonly delegate* unmanaged[Cdecl]<IntPtr> getVersionString;
    private readonly delegate* unmanaged[Cdecl]<int, int, int, int*, IntPtr> encoderCreate;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, short*, int, byte*, int, int> encode;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, void> encoderDestroy;
    private readonly delegate* unmanaged[Cdecl]<int, int, int*, IntPtr> decoderCreate;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, int, short*, int, int, int> decode;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, void> decoderDestroy;
    private readonly IntPtr encoderCtl;

    // int opus_packet_has_lbrr(const unsigned char packet[], opus_int32 len): libopus 1.5 and later.
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int> packetHasLbrr;
    private bool disposed;

    private LibOpusNative(IntPtr library, bool resolveOptionalExports)
    {
        this.library = library;
        getVersionString = (delegate* unmanaged[Cdecl]<IntPtr>)NativeLibrary.GetExport(library, "opus_get_version_string");
        encoderCreate = (delegate* unmanaged[Cdecl]<int, int, int, int*, IntPtr>)NativeLibrary.GetExport(library, "opus_encoder_create");
        encode = (delegate* unmanaged[Cdecl]<IntPtr, short*, int, byte*, int, int>)NativeLibrary.GetExport(library, "opus_encode");
        encoderDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(library, "opus_encoder_destroy");
        decoderCreate = (delegate* unmanaged[Cdecl]<int, int, int*, IntPtr>)NativeLibrary.GetExport(library, "opus_decoder_create");
        decode = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, short*, int, int, int>)NativeLibrary.GetExport(library, "opus_decode");
        decoderDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(library, "opus_decoder_destroy");
        encoderCtl = NativeLibrary.GetExport(library, "opus_encoder_ctl");
        if (resolveOptionalExports && NativeLibrary.TryGetExport(library, "opus_packet_has_lbrr", out IntPtr hasLbrr))
        {
            packetHasLbrr = (delegate* unmanaged[Cdecl]<byte*, int, int>)hasLbrr;
        }
    }

    /// <summary>Gets a value indicating whether <c>opus_packet_has_lbrr</c> is bound.</summary>
    public bool CanInspectLbrr => packetHasLbrr != null;

    public static bool TryLoad(string? path, out LibOpusNative? native, out string? error) =>
        TryLoad(path, resolveOptionalExports: true, out native, out error);

    /// <summary>
    /// Loads libopus. <paramref name="resolveOptionalExports"/> false binds only the exports every
    /// libopus version has, which is how a library older than 1.5 behaves.
    /// </summary>
    internal static bool TryLoad(string? path, bool resolveOptionalExports, out LibOpusNative? native, out string? error)
    {
        native = null;
        error = null;
        IntPtr handle = IntPtr.Zero;
        if (path is not null)
        {
            if (!NativeLibrary.TryLoad(path, out handle))
            {
                error = $"libopus could not be loaded from '{path}'.";
                return false;
            }
        }
        else if (!TryLoadBundled(out handle) && !TryLoadSystem(out handle))
        {
            error = "libopus was not found: reference HPD-Audio.Codecs.Opus.Native, install libopus, or set LibOpusOptions.LibraryPath.";
            return false;
        }

        try
        {
            native = new LibOpusNative(handle, resolveOptionalExports);
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            NativeLibrary.Free(handle);
            error = $"The loaded library is not libopus: {ex.Message}";
            return false;
        }
    }

    // The HPD-Audio.Codecs.Opus.Native build: in runtimes/<rid>/native under the application (a
    // project reference copies it there), or wherever the application's own native probing puts a
    // package's native assets (deps.json directories, or beside a Native AOT executable).
    private static bool TryLoadBundled(out IntPtr handle)
    {
        string file = OperatingSystem.IsWindows() ? "opus.dll" : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "libopus.dylib" : "libopus.so";
        string runtimes = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file);
        if (File.Exists(runtimes) && NativeLibrary.TryLoad(runtimes, out handle))
        {
            return true;
        }

        return NativeLibrary.TryLoad("opus", typeof(LibOpusNative).Assembly, DllImportSearchPath.AssemblyDirectory, out handle);
    }

    private static bool TryLoadSystem(out IntPtr handle)
    {
        foreach (string name in new[] { "opus", "libopus.so.0", "libopus.0.dylib", "libopus.dylib", "opus.dll" })
        {
            if (NativeLibrary.TryLoad(name, out handle))
            {
                return true;
            }
        }

        handle = IntPtr.Zero;
        return false;
    }

    public string GetVersion() => Marshal.PtrToStringUTF8(getVersionString()) ?? "libopus";

    public IntPtr CreateEncoder(int sampleRate, int channels, int application, out int error)
    {
        int status;
        IntPtr encoder = encoderCreate(sampleRate, channels, application, &status);
        error = status;
        return encoder;
    }

    public int Encode(IntPtr encoder, short* pcm, int frameSize, byte* data, int maxDataBytes) =>
        encode(encoder, pcm, frameSize, data, maxDataBytes);

    public void DestroyEncoder(IntPtr encoder) => encoderDestroy(encoder);

    public IntPtr CreateDecoder(int sampleRate, int channels, out int error)
    {
        int status;
        IntPtr decoder = decoderCreate(sampleRate, channels, &status);
        error = status;
        return decoder;
    }

    public int Decode(IntPtr decoder, byte* data, int length, short* pcm, int frameSize, int decodeFec) =>
        decode(decoder, data, length, pcm, frameSize, decodeFec);

    public void DestroyDecoder(IntPtr decoder) => decoderDestroy(decoder);

    /// <summary>
    /// Calls <c>opus_packet_has_lbrr</c>: true when the packet's first frame carries LBRR data for
    /// the frame before it; null when the export is missing or the packet is malformed.
    /// </summary>
    public bool? PacketHasLbrr(ReadOnlySpan<byte> packet)
    {
        if (packetHasLbrr == null || packet.IsEmpty)
        {
            return null;
        }

        int result;
        fixed (byte* data = packet)
        {
            result = packetHasLbrr(data, packet.Length);
        }

        return result switch
        {
            0 => false,
            > 0 => true,
            _ => null
        };
    }

    /// <summary>Calls <c>opus_encoder_ctl(st, request, int value)</c>.</summary>
    public int EncoderCtl(IntPtr encoder, int request, int value)
    {
        if (VariadicArgumentsOnStack)
        {
            // x0 = st, x1 = request, x2-x7 = padding, first stack slot = the variadic int (8 bytes).
            var call = (delegate* unmanaged[Cdecl]<IntPtr, int, long, long, long, long, long, long, long, int>)encoderCtl;
            return call(encoder, request, 0, 0, 0, 0, 0, 0, value);
        }

        var plain = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int>)encoderCtl;
        return plain(encoder, request, value);
    }

    /// <summary>Calls <c>opus_encoder_ctl(st, request, int* value)</c>.</summary>
    public int EncoderCtlGet(IntPtr encoder, int request, int* value)
    {
        if (VariadicArgumentsOnStack)
        {
            var call = (delegate* unmanaged[Cdecl]<IntPtr, int, long, long, long, long, long, long, int*, int>)encoderCtl;
            return call(encoder, request, 0, 0, 0, 0, 0, 0, value);
        }

        var plain = (delegate* unmanaged[Cdecl]<IntPtr, int, int*, int>)encoderCtl;
        return plain(encoder, request, value);
    }

    public void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            NativeLibrary.Free(library);
        }
    }
}
