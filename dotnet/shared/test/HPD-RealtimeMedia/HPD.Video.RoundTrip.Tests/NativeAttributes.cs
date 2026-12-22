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
