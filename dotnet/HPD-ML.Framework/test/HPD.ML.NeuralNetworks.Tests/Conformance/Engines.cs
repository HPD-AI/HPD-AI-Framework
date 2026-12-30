namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Reflection;
using Xunit.Sdk;

/// <summary>An engine that the suite is run against.</summary>
/// <param name="Name">How it is named in test names and in the table.</param>
/// <param name="Make">A new one of it. Not called if it is missing something.</param>
/// <param name="Against">What it is compared with: the built-in engine, or for that one itself <see cref="PlainEngine"/>.</param>
/// <param name="Distance">
/// How far its numbers may be from those, as a part of the largest number of the same output (at least 1). 0 means the
/// same bits.
/// </param>
/// <param name="OwnDistance">
/// The same, but from its own numbers when a row is computed among others, or with another number of cores.
/// </param>
/// <param name="FlushesSubnormals">
/// Whether it takes numbers below the smallest normal float for 0, and gives 0 for them, as XLA does on the CPU.
/// <see cref="ConformanceTests.SpecialNumbers"/> then tries the smallest normal ones in their place.
/// </param>
/// <param name="Missing">
/// Why it cannot run here, such as "no NVIDIA GPU", or null if it can. Its tests are then reported as skipped.
/// </param>
internal sealed record EngineUnderTest(
    string Name, Func<IEngine> Make, Func<IEngine> Against, float Distance, Func<string?>? Missing = null, float OwnDistance = 0, bool FlushesSubnormals = false, float LoopDistance = 0)
{
    /// <summary>The same engine, with the distances that hold for this operation.</summary>
    public EngineUnderTest For(Op op)
        => op == Op.While && LoopDistance > 0 ? this with { Distance = LoopDistance, OwnDistance = LoopDistance } : this;
}

internal static class Engines
{
    /// <summary>Another engine is run through the whole suite by adding one line here.</summary>
    public static readonly EngineUnderTest[] All =
    [
#if HPD_ML_MKL
        // The built-in engine with the MKL package, here for every matrix product, whatever its size. MKL adds up in
        // its own order, which depends on the sizes of a call, and so on how it is divided. So a row alone is not the same
        // bits as among others, and after a few matrix products that difference grows.
        new("mkl", () => new CpuEngine([new Mkl.MklKernel(0), .. Kernels.All]), () => new CpuEngine(), 1e-5f, MklTests.Missing, OwnDistance: 2e-4f),
#elif HPD_ML_PJRT
        // XLA adds up in its own order, and has its own Exp and its like. It runs on the device of the plugin that
        // HPD_ML_PJRT names: only a plugin for the CPU has been tried.
        new("pjrt", () => new Pjrt.PjrtEngine(cache: new Pjrt.ProgramCache(null)), () => new CpuEngine(), 1e-5f, PjrtTests.Missing, OwnDistance: 1e-5f, FlushesSubnormals: PjrtTests.OnCpu(),
            // A GPU's rounding in a loop's matrix products adds up: on a Tesla T4 it was 1.1e-5 apart after three of them.
            LoopDistance: PjrtTests.OnCpu() ? 0 : 2e-5f),
#elif HPD_ML_MLX
        // MLX adds up in its own order, and has its own Exp and its like. On a Mac it runs on the graphics processor,
        // elsewhere on the CPU with the library that HPD_ML_MLX names. A graphics processor takes numbers below the
        // smallest normal one for 0.
        new("mlx", () => new Mlx.MlxEngine(), () => new CpuEngine(), 1e-5f, MlxTests.Missing, OwnDistance: 1e-5f, FlushesSubnormals: OperatingSystem.IsMacOS()),
#else
        // It adds floats up in another way than the plain one does. So its own bits are held in Bits.txt.
        new("built-in", () => new CpuEngine(), () => new PlainEngine(), 1e-5f),
        // new("name", () => new TheEngine(), () => new CpuEngine(), distance, () => its hardware is there ? null : "why not"),
#endif
    ];

    public static EngineUnderTest Named(string name) => All.Single(e => e.Name == name);

    // Without those between devices, which only a planned program has: DevicesTests covers them. And without a user's own,
    // which means what its declaration says: UserOperationTests covers that.
    public static readonly Op[] Operations = [.. Enum.GetValues<Op>().Except([Op.Input, Op.Weight, .. Ops.BetweenDevices, Op.User])];
}

/// <summary>A row of a theory for every engine that can run here, and for each of the values, if there are any.</summary>
internal sealed class EveryEngineAttribute(bool everyOperation = false) : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
        => Rows(Engines.All.Where(e => e.Missing?.Invoke() is null), everyOperation);

    internal static IEnumerable<object[]> Rows(IEnumerable<EngineUnderTest> engines, bool everyOperation)
        => engines.SelectMany(e => everyOperation
            ? Engines.Operations.Select(op => new object[] { e.Name, op.ToString() })
            : [[e.Name]]);
}

/// <summary>The rows of the engines that cannot run here. xunit reports them as skipped, with the reason.</summary>
internal sealed class MissingEngineAttribute : DataAttribute
{
    private readonly bool _everyOperation;

    public MissingEngineAttribute(bool everyOperation = false)
    {
        _everyOperation = everyOperation;
        string[] reasons = [.. Engines.All.Select(e => e.Missing?.Invoke() is { } why ? $"{e.Name}: {why}" : null).OfType<string>()];
        if (reasons.Length > 0)
            Skip = "Not run. " + string.Join("; ", reasons);
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
        => EveryEngineAttribute.Rows(Engines.All.Where(e => e.Missing?.Invoke() is not null), _everyOperation);
}
