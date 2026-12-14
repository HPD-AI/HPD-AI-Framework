using Xunit;
using System.Runtime.InteropServices;

/// <summary>
/// Probes once per process for the Linux sandbox backend's bubblewrap dependency.
/// Mirrors the product probe (LinuxProcessIsolationBackend: a command lookup for "bwrap",
/// reason "bubblewrap (bwrap) is not installed"); that backend is internal to another
/// assembly, so the lookup is repeated here as a PATH search. Non-Linux hosts use other
/// backends and are never skipped.
/// </summary>
internal static class BubblewrapAvailability
{
    public const string MissingReason = "bubblewrap (bwrap) is not installed";

    private static readonly Lazy<bool> Available = new(Probe);

    public static bool IsMissing => !Available.Value;

    private static bool Probe()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return true;
        var path = System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, "bwrap")));
    }
}

/// <summary>[Fact] that is skipped (not failed) when the sandbox backend needs bwrap and it is missing.</summary>
internal sealed class RequiresBubblewrapFactAttribute : FactAttribute
{
    public RequiresBubblewrapFactAttribute()
    {
        if (BubblewrapAvailability.IsMissing) Skip = BubblewrapAvailability.MissingReason;
    }
}

/// <summary>[Theory] that is skipped (not failed) when the sandbox backend needs bwrap and it is missing.</summary>
internal sealed class RequiresBubblewrapTheoryAttribute : TheoryAttribute
{
    public RequiresBubblewrapTheoryAttribute()
    {
        if (BubblewrapAvailability.IsMissing) Skip = BubblewrapAvailability.MissingReason;
    }
}
