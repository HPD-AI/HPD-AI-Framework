namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Runtime.InteropServices;

/// <summary>
/// Nothing is written outside its buffer. <see cref="ICompiled"/> takes whole arrays, which leave no room for guards, so
/// this goes one level down: to each operation of the built-in engine, with every buffer between numbers that must stay.
/// Tests of kernels belong beside these, when there are kernels.
/// </summary>
public class OperationBufferTests
{
    public static TheoryData<string> OperationNames => [.. Engines.Operations.Select(o => o.ToString())];

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void NothingIsWrittenOutside_OutputAndScratch(string operation)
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
                foreach (bool alone in new[] { false, true })
                {
                    Check(step, [.. step.Inputs.Select(x => values[x])], values[step], alone, inPlace: -1, made.Name);
                    if (CpuOperation.IsInPlace(step.Op))
                        for (int i = 0; i < step.Inputs.Length; i++)
                            if (step.Inputs[i].Length == step.Length)
                                Check(step, [.. step.Inputs.Select(x => values[x])], values[step], alone, i, made.Name);
                }
                checkedSteps++;
            }
        }
        // A loop and a reshape are not operations of their own, and a constant is only copied.
        Assert.True(checkedSteps > 0 || op is Op.Reshape or Op.Constant or Op.While);
    }

    private static void Check(Tensor step, float[][] inputs, float[] expected, bool alone, int inPlace, string name)
    {
        string where = $"{name}: {step.Op} of {step}{(alone ? ", alone" : "")}{(inPlace >= 0 ? $", over input {inPlace}" : "")}";
        var operation = new CpuOperation(step, alone);
        var given = inputs.Select(x => new Guarded(x.Length, x)).ToArray();
        var result = inPlace >= 0 ? given[inPlace] : new Guarded(step.Length);
        var scratch = new Guarded((int)operation.Scratch);

        ArraySegment<float> Input(int i) => i < given.Length ? given[i].Inside : default;
        operation.Compute(new(Input(0), Input(1), Input(2), result.Inside, scratch.Inside));

        result.CheckGuards(where + ", result");
        scratch.CheckGuards(where + ", scratch");
        for (int i = 0; i < given.Length; i++)
        {
            given[i].CheckGuards(where + $", input {i}");
            if (i != inPlace)
                Near.Check(inputs[i], [.. given[i].Inside], 0, where + $": input {i} was written over");
        }
        // A read outside an input brings in the NaN of its guards.
        Near.Check(expected, [.. result.Inside], ConformanceTests.IsExact(step.Op) ? 0 : 1e-5f, where);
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
        MemoryMarshal.Cast<float, int>(_all.AsSpan()).Fill(Pattern);
        Inside = new(_all, Width, length);
        numbers?.CopyTo(Inside.AsSpan());
    }

    public ArraySegment<float> Inside { get; }

    public void CheckGuards(string where)
    {
        var bits = MemoryMarshal.Cast<float, int>(_all.AsSpan());
        for (int i = 0; i < Width; i++)
        {
            Assert.True(bits[i] == Pattern, $"{where}: written {Width - i} numbers before the start.");
            Assert.True(bits[^(i + 1)] == Pattern, $"{where}: written {Width - i} numbers after the end.");
        }
    }
}
