#nullable enable

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Codecs.Vpx;

/// <summary>
/// Configures <see cref="LibVpxProviderFactory"/>.
/// </summary>
public sealed class LibVpxOptions
{
    /// <summary>
    /// Gets the explicit path to the libvpx shared library. When null, the libvpx bundled by
    /// <c>HPD-Video.Codecs.Vpx.Native</c> is used if the application has it, and otherwise the system's
    /// (<c>libvpx.so.12</c>, <c>libvpx.so</c>, or the platform's equivalent).
    /// </summary>
    public string? LibraryPath { get; init; }

    /// <summary>Gets where loading the library is logged; nowhere by default.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }
}

/// <summary>
/// Creates VP8 providers backed by the native libvpx library, loaded at run time.
/// </summary>
/// <remarks>
/// <para>
/// The library is bound through unmanaged function pointers, which stay Native AOT compatible and let a missing library fail in
/// <see cref="TryCreate"/> instead of as a type-load error. Only libvpx 1.17 is accepted, with encoder ABI 39 and decoder
/// ABI 12: the binding writes the library's structures by offset.
/// </para>
/// <para>
/// Providers created by the factory are disposed before the factory is: disposing it unloads the library.
/// </para>
/// </remarks>
public sealed class LibVpxProviderFactory : IVp8ProviderFactory, IDisposable
{
    private readonly LibVpxNative native;

    private LibVpxProviderFactory(LibVpxNative native)
    {
        this.native = native;
        Version = native.Version;
        Implementation = $"libvpx {Version}";
    }

    /// <summary>Gets the libvpx version string, for example <c>v1.17.0</c>.</summary>
    public string Version { get; }

    /// <inheritdoc />
    public string Implementation { get; }

    /// <summary>Attempts to load libvpx and create a factory.</summary>
    /// <param name="options">The library location.</param>
    /// <param name="factory">The factory on success.</param>
    /// <param name="error">Why loading failed, or null on success.</param>
    public static bool TryCreate(
        LibVpxOptions? options,
        [NotNullWhen(true)] out LibVpxProviderFactory? factory,
        [NotNullWhen(false)] out string? error)
    {
        options ??= new LibVpxOptions();
        ILogger logger = VpxCodecOptions.CreateLogger(options.LoggerFactory);
        factory = null;
        if (!LibVpxNative.TryLoad(options.LibraryPath, out LibVpxNative? native, out error))
        {
            VpxLog.LibraryRefused(logger, error);
            return false;
        }

        factory = new LibVpxProviderFactory(native);
        VpxLog.LibraryLoaded(logger, factory.Implementation);
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateEncoderProvider(
        in Vp8EncoderSettings settings,
        [NotNullWhen(true)] out IVp8EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        bool created = LibVpxEncoderProvider.TryCreate(native, settings, out LibVpxEncoderProvider? encoder, out reason);
        provider = encoder;
        return created;
    }

    /// <inheritdoc />
    public bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IVp8DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        bool created = LibVpxDecoderProvider.TryCreate(native, out LibVpxDecoderProvider? decoder, out reason);
        provider = decoder;
        return created;
    }

    /// <summary>Unloads the library.</summary>
    public void Dispose() => native.Dispose();
}
