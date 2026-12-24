#nullable enable

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Where the native libraries under test are. Only the tests read these variables.</summary>
internal static class Natives
{
    public static string? Vpx => Read("HPD_LIBVPX_PATH");

    public static string? OpenH264 => Read("HPD_OPENH264_PATH");

    public const string VpxSkip = "HPD_LIBVPX_PATH is not set: it names a libvpx 1.17 shared library.";

    public const string OpenH264Skip = "HPD_OPENH264_PATH is not set: it names an OpenH264 2.7 shared library.";

    private static string? Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}

public sealed class LibVpxFactAttribute : FactAttribute
{
    public LibVpxFactAttribute()
    {
        if (Natives.Vpx is null)
        {
            Skip = Natives.VpxSkip;
        }
    }
}

public sealed class OpenH264FactAttribute : FactAttribute
{
    public OpenH264FactAttribute()
    {
        if (Natives.OpenH264 is null)
        {
            Skip = Natives.OpenH264Skip;
        }
    }
}

public sealed class OpenH264TheoryAttribute : TheoryAttribute
{
    public OpenH264TheoryAttribute()
    {
        if (Natives.OpenH264 is null)
        {
            Skip = Natives.OpenH264Skip;
        }
    }
}

public sealed class LibVpxAndOpenH264TheoryAttribute : TheoryAttribute
{
    public LibVpxAndOpenH264TheoryAttribute()
    {
        Skip = Natives.Vpx is null ? Natives.VpxSkip : Natives.OpenH264 is null ? Natives.OpenH264Skip : null;
    }
}

/// <summary>A libvpx test that measures allocations, which mean something in Release only.</summary>
public sealed class ReleaseLibVpxFactAttribute : FactAttribute
{
    public ReleaseLibVpxFactAttribute()
    {
#if DEBUG
        Skip = "Allocations are measured in Release.";
#else
        Skip = Natives.Vpx is null ? Natives.VpxSkip : null;
#endif
    }
}

/// <summary>An OpenH264 test that measures allocations, which mean something in Release only.</summary>
public sealed class ReleaseOpenH264TheoryAttribute : TheoryAttribute
{
    public ReleaseOpenH264TheoryAttribute()
    {
#if DEBUG
        Skip = "Allocations are measured in Release.";
#else
        Skip = Natives.OpenH264 is null ? Natives.OpenH264Skip : null;
#endif
    }
}
