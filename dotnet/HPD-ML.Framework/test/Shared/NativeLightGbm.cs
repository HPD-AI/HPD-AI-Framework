namespace HPD.ML.LightGBM.Tests;

using System.Runtime.InteropServices;

/// <summary>
/// Tests that train with the real library. They are skipped, with the reason, only on a platform HPD-ML-LightGBM
/// brings no library for. Anywhere else a library that does not load makes them fail. On Arm, build it first with
/// eng/lightgbm/build-native.sh.
/// </summary>
internal static class NativeLightGbm
{
    public static string? SkipReason { get; } =
        RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            Architecture.Arm64 => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            _ => false,
        }
            ? null
            : $"HPD-ML-LightGBM brings no native library for {RuntimeInformation.RuntimeIdentifier}.";
}

internal sealed class NativeFactAttribute : FactAttribute
{
    public NativeFactAttribute() => Skip = NativeLightGbm.SkipReason;
}

internal sealed class NativeTheoryAttribute : TheoryAttribute
{
    public NativeTheoryAttribute() => Skip = NativeLightGbm.SkipReason;
}
