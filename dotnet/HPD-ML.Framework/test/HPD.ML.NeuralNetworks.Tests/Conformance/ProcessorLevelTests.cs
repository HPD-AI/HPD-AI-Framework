namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// The level of processor that the suite ran at. One run is at one level, so CI runs the suite once for each: it turns
/// instructions off with DOTNET_EnableAVX512=0 or DOTNET_EnableAVX2=0, and says in HPD_ML_LEVEL what it meant. A level
/// that a run is not at shows as skipped.
/// </summary>
public class ProcessorLevelTests
{
    internal const string Avx512 = "avx512", NoAvx512 = "no-avx512", NoAvx2 = "no-avx2", Arm = "arm";

    // Vector512, not Avx512F: the kernels ask the runtime what it uses, and on some processors that have AVX-512 it uses 256
    // bits.
    internal static string Here
        => AdvSimd.IsSupported ? Arm
            : Vector512.IsHardwareAccelerated ? Avx512
            : Avx2.IsSupported ? NoAvx512
            : NoAvx2;

    [Fact]
    public void TheLevel_IsTheOneAskedFor()
    {
        if (Environment.GetEnvironmentVariable("HPD_ML_LEVEL") is not { Length: > 0 } asked)
            return;
        // Fails if the runtime did not listen, or does not know the name any more.
        Assert.True(asked == Here, $"HPD_ML_LEVEL asks for {asked}, but this run is at {Here} ({RuntimeInformation.ProcessArchitecture}).");
    }

    [LevelFact(Avx512)]
    public void RanWithAvx512() => Assert.True(Vector512.IsHardwareAccelerated);

    [LevelFact(NoAvx512)]
    public void RanWithoutAvx512() => Assert.False(Vector512.IsHardwareAccelerated);

    [LevelFact(NoAvx2)]
    public void RanWithoutAvx2() => Assert.False(Avx2.IsSupported || Vector512.IsHardwareAccelerated);

    [LevelFact(Arm)]
    public void RanOnArm() => Assert.True(Vector128.IsHardwareAccelerated);
}

internal sealed class LevelFactAttribute : FactAttribute
{
    public LevelFactAttribute(string level)
    {
        if (level != ProcessorLevelTests.Here)
            Skip = $"This run is at the level {ProcessorLevelTests.Here}, not {level}.";
    }
}
