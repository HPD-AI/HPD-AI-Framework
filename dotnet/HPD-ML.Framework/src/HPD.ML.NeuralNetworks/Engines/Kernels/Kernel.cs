namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// One way to do some operations. It may keep weights in any layout it likes: what it prepares is read by it alone.
/// The built-in engine takes the first kernel of <see cref="Kernels.InUse"/> that accepts, and the plain one is last.
/// </summary>
internal interface IKernel
{
    /// <summary>How a developer sees which kernel was taken.</summary>
    string Name { get; }

    /// <summary>Whether it does this operation, with these element types, shapes and instructions.</summary>
    bool Accepts(Tensor node, Processor processor);

    /// <summary>
    /// Whether it gives the same bits as the built-in kernels. One that does not is not used inside a loop, where the small
    /// differences of every round would add up.
    /// </summary>
    bool SameBits => true;

    /// <summary>Which input it can prepare when that one is a frozen weight, or -1.</summary>
    int Prepares(Tensor node) => -1;

    /// <summary>
    /// Whether that input is also laid out in the first run when it is a held weight that the program leaves as it is.
    /// Others wait for a second run, as such a weight may change before it.
    /// </summary>
    bool LaysOutAtOnce => false;

    /// <summary>Settles everything about one node that does not depend on the numbers.</summary>
    /// <param name="mostTiles">In how many parts it may be done: 1 where other cores do the same for other rows.</param>
    /// <param name="prepared">Whether the input that <see cref="Prepares"/> names will come prepared.</param>
    IKernelPlan Plan(Tensor node, int mostTiles, bool prepared);
}

/// <summary>Work in parts that do not need each other.</summary>
internal interface IParts
{
    void Run(in KernelCall call, int tile);
}

/// <summary>
/// A kernel for one node. It is run many times, by several threads at once, so it changes nothing about itself. It makes
/// no arrays in <see cref="Setup"/>, <see cref="IParts.Run"/> or <see cref="Finish"/>. The number of tiles may depend
/// on the number of cores, but no result does.
/// </summary>
internal interface IKernelPlan : IParts
{
    KernelSizes Sizes { get; }

    /// <summary>Whether it needs the numbers of this input. It does not get a prepared one.</summary>
    bool Reads(int input) => true;

    /// <summary>Whether the result may take the memory of this input, if that is as long as the result.</summary>
    bool WritesOver(int input) => false;

    /// <summary>Whether it can add its result to what the output holds. Others are never asked to.</summary>
    bool Adds => false;

    /// <summary>
    /// Says what <see cref="Prepare"/> writes: two plans of one kernel with equal values write the same from the same
    /// weight. Only a layout that has one is kept for a held weight.
    /// </summary>
    object? Layout => null;

    /// <summary>Makes its own layout of a frozen weight, <see cref="KernelSizes.Prepared"/> bytes of it.</summary>
    void Prepare(StoredWeight weight, Span<byte> prepared) => throw new NotSupportedException("This kernel prepares nothing.");

    /// <summary>Once per call, before the tiles.</summary>
    void Setup(in KernelCall call) { }

    /// <summary>Once per call, after all tiles, such as to add up what they found.</summary>
    void Finish(in KernelCall call) { }
}

/// <param name="Prepared">How many bytes a prepared weight takes.</param>
/// <param name="Scratch">How many bytes it needs to work in.</param>
/// <param name="Tiles">In how many parts it is run.</param>
internal readonly record struct KernelSizes(long Prepared, long Scratch, int Tiles);

/// <summary>An input or the output of a call.</summary>
/// <param name="Floats">
/// The memory, in places of 4 bytes, which is where the built-in engine puts values of every kind. For
/// <see cref="ElementType.Float32"/> these are the numbers.
/// </param>
/// <param name="Compact">What a value of another element type is, or null for a float one.</param>
internal readonly record struct KernelValue(ArraySegment<float> Floats, CompactNumbers? Compact = null)
{
    public ElementType Type => Compact?.Type ?? ElementType.Float32;

    /// <summary>The scales of a compact value, if it has any.</summary>
    public ReadOnlyMemory<float> Scales => Compact?.Scales ?? default;

    public Span<byte> Bytes => MemoryMarshal.AsBytes(Floats.AsSpan());

    public static implicit operator KernelValue(ArraySegment<float> numbers) => new(numbers);
}

/// <summary>The element type and the scales of a value that is not float, made once when a step is compiled.</summary>
internal sealed record CompactNumbers(ElementType Type, ReadOnlyMemory<float> Scales);

/// <summary>What one call may touch. The engine has planned all of it.</summary>
/// <param name="A">The first input, if there is one and the kernel reads it.</param>
/// <param name="B">The second one.</param>
/// <param name="C">The third one.</param>
/// <param name="D">The fourth one.</param>
/// <param name="Output">Whatever is in it is written over, unless <paramref name="Add"/> says otherwise.</param>
/// <param name="Scratch">Room to work in, as much as the plan asked for.</param>
/// <param name="Prepared">What <see cref="IKernelPlan.Prepare"/> wrote, or empty.</param>
/// <param name="Add">Whether the result is added into the output.</param>
/// <param name="All">Only for a <see cref="Chain"/>: the numbers of every step.</param>
internal readonly record struct KernelCall(
    KernelValue A, KernelValue B, KernelValue C, KernelValue Output, ArraySegment<float> Scratch,
    ReadOnlyMemory<byte> Prepared = default, bool Add = false, ArraySegment<float>[]? All = null, KernelValue D = default);

/// <summary>The instructions that may be used here.</summary>
internal readonly record struct Processor(bool Avx2, bool Avx512, bool AdvSimd)
{
    public static Processor Here { get; } = new(
        System.Runtime.Intrinsics.X86.Avx2.IsSupported, Vector512.IsHardwareAccelerated, System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported);
}

internal static class Kernels
{
    /// <summary>What says which kernels are taken: run the program with this environment variable set to 1.</summary>
    public const string Show = "HPD_ML_KERNELS";

    /// <summary>The first that accepts is taken. An ordinary list, so that it works ahead of time without reflection.</summary>
    public static readonly IKernel[] All = [new TernaryKernel(), new Int8Kernel(), new PanelKernel(), new FilterGradientKernel(), new PoolKernel(), new PlainKernel()];

    private static IKernel[] _inUse = All;

    /// <summary>Those of the engine packages that are installed, and then <see cref="All"/>.</summary>
    public static IKernel[] InUse => Volatile.Read(ref _inUse);

    /// <summary>Puts the kernel of an installed package before the built-in ones. Once for each type of kernel.</summary>
    public static void Install(IKernel kernel)
    {
        lock (All)
            if (!Array.Exists(_inUse, k => k.GetType() == kernel.GetType()))
                Volatile.Write(ref _inUse, [kernel, .. _inUse]);
    }

    /// <param name="among">The kernels to choose from, or null for those <see cref="InUse"/>.</param>
    public static IKernel For(Tensor node, IKernel[]? among = null)
        => Array.Find(among ?? InUse, k => k.Accepts(node, Processor.Here))
            ?? throw new NotSupportedException($"The built-in engine has no kernel for {node.Op} of {node.Type} numbers.");

    /// <summary>Whether a node and its inputs are all float, which is all that the first kernels take.</summary>
    public static bool IsFloat(Tensor node)
    {
        if (node.Type != ElementType.Float32)
            return false;
        foreach (var input in node.Inputs)
            if (input.Type != ElementType.Float32)
                return false;
        return true;
    }

    /// <summary>One call, from start to end.</summary>
    public static void Call(IKernelPlan plan, in KernelCall call)
    {
        plan.Setup(call);
        Cores.Run(plan, plan.Sizes.Tiles, call);
        plan.Finish(call);
    }
}
