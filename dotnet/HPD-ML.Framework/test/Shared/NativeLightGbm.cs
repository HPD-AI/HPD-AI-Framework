namespace HPD.ML.LightGBM.Tests;

using System.Runtime.InteropServices;

/// <summary>
/// Tests that train with the real library. They are skipped, with the reason, only on a platform the LightGBM
/// package has no library for. Anywhere else a library that does not load makes them fail.
/// </summary>
internal static class NativeLightGbm
{
    public static string? SkipReason { get; } =
        RuntimeInformation.ProcessArchitecture == Architecture.X64
        && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            ? null
            : $"The LightGBM package has no native library for {RuntimeInformation.RuntimeIdentifier}.";
}

internal sealed class NativeFactAttribute : FactAttribute
{
    public NativeFactAttribute() => Skip = NativeLightGbm.SkipReason;
}

internal sealed class NativeTheoryAttribute : TheoryAttribute
{
    public NativeTheoryAttribute() => Skip = NativeLightGbm.SkipReason;
}
