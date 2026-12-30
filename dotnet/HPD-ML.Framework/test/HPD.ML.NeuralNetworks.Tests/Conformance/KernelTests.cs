namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// Every kernel, one level below <see cref="IEngine"/>: on each operation of the cases that it accepts, it gives the
/// bits of the plain kernel, on any number of tiles, and writes nothing outside its output, its scratch and what it
/// prepares. A new kernel gets all of it from its place in <see cref="Kernels.All"/>. The kernel of a native package
/// is held to a stated distance instead, in the tests of that package.
/// </summary>
public class KernelTests
{
    private static readonly (IKernel Kernel, float Distance)[] Tested =
    [
        .. Kernels.All.Select(k => (k, 0f)),
#if HPD_ML_MKL
        // Without the library this suite has nothing of it to run, and MklTests shows as skipped.
        .. MklTests.Missing() is null ? new (IKernel, float)[] { (new Mkl.MklKernel(0), 1e-5f) } : [],
#endif
    ];

    public static TheoryData<string> OperationNames => [.. Engines.Operations.Select(o => o.ToString())];

    public static TheoryData<string> KernelNames => [.. Tested.Select(k => k.Kernel.Name)];

    private static readonly PlainKernel Plain = (PlainKernel)Kernels.All[^1];

    [Fact]
    public void ThePlainKernel_IsLast_AndAcceptsEveryOperation()
        => Assert.All(Engines.Operations.Except([Op.Reshape, Op.While]), op => Assert.All(
            Cases.Every(op).SelectMany(c => c.WithGradients.Steps).Where(s => s.Op == op),
            step => Assert.True(Plain.Accepts(step, Processor.Here))));

    [Fact]
    public void EveryKernel_AcceptsSomeCase()
    {
        var steps = Engines.Operations.SelectMany(Cases.Every).SelectMany(c => c.WithGradients.Steps).Where(s => s.Inputs.Length > 0)
            .Concat(TernaryTests.Steps).Concat(SmallWeightTests.Steps).Concat(UserOperationTests.Steps).ToArray();
        Assert.All(Tested, k => Assert.Contains(steps, s => k.Kernel.Accepts(s, Processor.Here)));
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void AgreesWithThePlainKernel_AndWritesNothingOutside(string operation)
    {
        var op = Enum.Parse<Op>(operation);
        int checkedSteps = 0;
        foreach (var made in Cases.Every(op))
        {
            var graph = made.WithGradients;
            var values = PlainEngine.Evaluate(graph, made.Numbers());
            foreach (var step in graph.Steps)
            {
                // Inputs are given, a reshape and a constant store nothing, and a loop is made of other steps.
                if (graph.Inputs.Contains(step) || step.Op is Op.Reshape or Op.Constant or Op.While)
                    continue;
                Check(step, [.. step.Inputs.Select(x => values[x])], made.Name, ordinary: true);
                checkedSteps++;
            }
        }
        // A loop and a reshape are not operations of their own, and a constant is only copied.
        Assert.True(checkedSteps > 0 || op is Op.Reshape or Op.Constant or Op.While);
    }

    /// <summary>
    /// The numbers that go wrong first in a float kernel: the largest ones, whose sums are infinite, NaN, infinities
    /// next to the zeros around an image, and both zeros.
    /// </summary>
    [Theory]
    [MemberData(nameof(OperationNames))]
    public void AgreesWithThePlainKernel_OnTheWorstNumbers(string operation)
    {
        var op = Enum.Parse<Op>(operation);
        if (op is not (Op.MatMul or Op.Conv or Op.ConvInput or Op.ConvWeight or Op.MaxPool or Op.MaxPoolBack))
            return; // Only these have more than one kernel.
        float[][] worst =
        [
            [float.MaxValue, float.MaxValue, float.MaxValue, float.MinValue],
            [float.PositiveInfinity, 1, -1, 0, 2],
            [float.NaN, 1, -0f, 0, -1, 3, 0.5f],
            [-0f, 0f, -0f],
            [float.Epsilon, 1e-30f, -1e-30f, 1e30f, -1e30f]
        ];
        foreach (var made in Cases.Every(op).Where((_, i) => i % 3 == 0))
        foreach (var step in made.Forward.Steps.Concat(made.WithGradients.Steps).Distinct().Where(s => s.Op == op))
        foreach (var numbers in worst)
            Check(step, [.. step.Inputs.Select((x, i) => Enumerable.Range(0, x.Length).Select(k => numbers[(k + i) % numbers.Length]).ToArray())], made.Name, ordinary: false);
    }

    /// <summary>One step with every kernel that takes it, in every way that the engine may call it.</summary>
    /// <param name="ordinary">Whether the numbers are such that a sum can be added to without being lost in it.</param>
    private static void Check(Tensor step, float[][] inputs, string name, bool ordinary)
    {
        var expected = Call(Plain, step, inputs, mostTiles: 1, prepare: false, inPlace: -1, addTo: null, $"{name}: {step.Op} of {step}, plain");
        foreach (var (kernel, distance) in Tested.Where(k => k.Kernel.Accepts(step, Processor.Here)))
        {
            string where = $"{name}: {step.Op} of {step} with {kernel.Name}";
            var plan = kernel.Plan(step, 1, prepared: false);
            // Another order of adding up may overflow to infinity where the plain one gets NaN, or the other way
            // around. So for a kernel of a package, on the worst numbers, not being finite is all one.
            void Same(float[] wanted, float[] got, string at)
            {
                if (distance > 0 && !ordinary)
                    (wanted, got) = ([.. wanted.Select(Finite)], [.. got.Select(Finite)]);
                Near.Check(wanted, got, distance, at);
                static float Finite(float x) => float.IsFinite(x) ? x : float.NaN;
            }
            foreach (int tiles in new[] { 1, 2, 7, 64 })
                Same(expected, Call(kernel, step, inputs, tiles, false, -1, null, $"{where}, {tiles} tiles"), $"{where}, {tiles} tiles");
            if (kernel.Prepares(step) >= 0)
                foreach (int tiles in new[] { 1, 7 })
                    Same(expected, Call(kernel, step, inputs, tiles, true, -1, null, where + ", prepared"), where + ", prepared");
            for (int i = 0; i < step.Inputs.Length; i++)
                if (plan.WritesOver(i) && step.Inputs[i].Length == step.Length)
                    foreach (int tiles in new[] { 1, 7 })
                        Same(expected, Call(kernel, step, inputs, tiles, false, i, null, $"{where}, over input {i}"), $"{where}, over input {i}");
            if (plan.Adds)
            {
                // Into zeros it gives the sum itself, to the bit.
                Same(expected, Call(kernel, step, inputs, 7, false, -1, new float[step.Length], where + ", adding"), where + ", adding to zeros");
                // Into an output that holds something already, which must still be there afterwards.
                if (ordinary)
                {
                    float[] before = [.. Enumerable.Range(0, step.Length).Select(k => 10f + k % 7)];
                    Near.Check(
                        [.. before.Zip(expected, (a, b) => a + b)],
                        Call(kernel, step, inputs, 7, false, -1, before, where + ", adding"), 1e-4f, where + ", adding to numbers");
                }
            }
        }
    }

    private static float[] Call(IKernel kernel, Tensor step, float[][] inputs, int mostTiles, bool prepare, int inPlace, float[]? addTo, string where)
    {
        int ready = prepare ? kernel.Prepares(step) : -1;
        var plan = kernel.Plan(step, mostTiles, prepare);
        var given = inputs.Select(x => new Guarded(x.Length, x)).ToArray();
        var result = inPlace >= 0 ? given[inPlace] : new Guarded(step.Length);
        addTo?.CopyTo(result.Inside.AsSpan());
        var scratch = new Guarded(checked((int)((plan.Sizes.Scratch + 3) / sizeof(float))));
        var prepared = new Guarded(ready < 0 ? 0 : checked((int)(plan.Sizes.Prepared / sizeof(float))));
        var memory = default(ReadOnlyMemory<byte>);
        if (ready >= 0)
        {
            var bytes = new Guarded(prepared.Inside.Count);
            plan.Prepare(StoredWeight.Of(inputs[ready]), System.Runtime.InteropServices.MemoryMarshal.AsBytes(bytes.Inside.AsSpan()));
            bytes.CheckGuards(where + ", prepared");
            memory = StoredWeight.Of([.. bytes.Inside]).Values;
        }

        KernelValue Input(int i) => i < given.Length && i != ready && plan.Reads(i) ? given[i].Inside : default(ArraySegment<float>);
        Kernels.Call(plan, new(Input(0), Input(1), Input(2), result.Inside, scratch.Inside, memory, addTo is not null));

        result.CheckGuards(where + ", result");
        scratch.CheckGuards(where + ", scratch");
        for (int i = 0; i < given.Length; i++)
        {
            given[i].CheckGuards(where + $", input {i}");
            if (i != inPlace)
                Near.Check(inputs[i], [.. given[i].Inside], 0, where + $": input {i} was written over");
        }
        return [.. result.Inside];
    }
}

/// <summary>A buffer with numbers on both sides that must stay as they are. It starts full of NaN.</summary>
internal sealed class Guarded
{
    private const int Width = 64;
    private const int Pattern = 0x7FC0BEEF; // a NaN that no computation makes

    private readonly float[] _all;

    public Guarded(int length, float[]? numbers = null)
    {
        _all = new float[length + 2 * Width];
        System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(_all.AsSpan()).Fill(Pattern);
        Inside = new(_all, Width, length);
        numbers?.CopyTo(Inside.AsSpan());
    }

    public ArraySegment<float> Inside { get; }

    public void CheckGuards(string where)
    {
        var bits = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(_all.AsSpan());
        for (int i = 0; i < Width; i++)
        {
            Assert.True(bits[i] == Pattern, $"{where}: written {Width - i} numbers before the start.");
            Assert.True(bits[^(i + 1)] == Pattern, $"{where}: written {Width - i} numbers after the end.");
        }
    }
}
