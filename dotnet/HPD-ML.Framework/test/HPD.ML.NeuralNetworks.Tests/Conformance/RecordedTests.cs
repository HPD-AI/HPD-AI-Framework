namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Files that are checked in: what each engine supports, and the bits that the built-in engine gives. Run the tests
/// with HPD_ML_WRITE=1 to write them again, and read the difference before committing it.
/// </summary>
public class RecordedTests
{
    private static bool Writes => Environment.GetEnvironmentVariable("HPD_ML_WRITE") == "1";

    private static void SameAs(string file, string now, [CallerFilePath] string here = "")
    {
        string copy = Path.Combine(AppContext.BaseDirectory, "Conformance", file);
        if (Writes)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(here)!, file), now);
            return;
        }
        Assert.Equal(File.ReadAllText(copy).ReplaceLineEndings("\n"), now);
    }

    /// <summary>One table for each engine, so that one that cannot run here does not leave the others unchecked.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void TheTable_SaysWhatTheEngineSupports(string engine)
    {
        var under = Engines.Named(engine);
        var table = new StringBuilder();
        table.Append($"# What the {engine} engine supports\n\n");
        table.Append("Written by `RecordedTests` from what the engine did with every case in `Cases.cs`. Do not edit it by hand.\n");
        if (under.Name == "built-in")
        {
            table.Append("\n## Its kernels\n\nThe first of them that accepts an operation is taken.\n\n");
            table.Append("| Kernel | Operations | Element types |\n|---|---|---|\n");
            var steps = Engines.Operations.SelectMany(Cases.Every).SelectMany(c => c.WithGradients.Steps).Where(s => s.Inputs.Length > 0)
                .Concat(TernaryTests.Steps).Concat(Int8Tests.Steps).ToArray();
            foreach (var kernel in Kernels.All)
            {
                var takes = steps.Where(s => kernel.Accepts(s, Processor.Here)).ToArray();
                string ops = string.Join(", ", takes.Select(s => s.Op).Distinct().Order());
                table.Append($"| {kernel.Name} | {(kernel is PlainKernel ? "all, and it says what they mean" : ops)} | {string.Join(", ", takes.SelectMany(s => s.Inputs.Select(x => x.Type).Append(s.Type)).Distinct().Order())} |\n");
            }
            table.Append("\n## Its operations\n\n");
        }
        else
            table.Append('\n');
        table.Append("| Operation | Computes | Gradient |\n|---|---|---|\n");
        var program = under.Make();
        foreach (var op in Engines.Operations)
        {
            bool computes = Cases.Every(op).All(c => Works(program, c.Forward, c));
            // With nothing to say about its inputs, a gradient graph has only the result itself.
            var gradients = Cases.Every(op).Select(c => (Case: c, Graph: c.WithGradients)).ToArray();
            string gradient = gradients.All(g => g.Graph.Outputs.Length == 1) ? "none"
                : gradients.All(g => Works(program, g.Graph, g.Case)) ? "yes" : "no";
            table.Append($"| {op} | {(computes ? "yes" : "no")} | {gradient} |\n");
        }
        SameAs($"Support-{engine}.md", table.ToString());

        static bool Works(IEngine engine, Graph graph, Built made)
        {
            try
            {
                engine.Prepared(graph).Run(made.Numbers());
                return true;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The plain definitions say what an operation means, but not in which order an engine adds floats up. These bits do:
    /// a change to the built-in engine must not change them. Left out are the cases that use Exp, Log, Tanh or Sigmoid,
    /// whose last bits come from the C library of the machine.
    /// </summary>
    [Fact]
    public void TheBuiltInEngine_GivesTheRecordedBits()
    {
        var engine = new CpuEngine();
        var now = new StringBuilder();
        foreach (var op in Engines.Operations)
        foreach (var made in Cases.Every(op))
        {
            var graph = made.WithGradients;
            if (UsesTheCLibrary(graph))
                continue;
            var outputs = engine.Prepared(graph).Run(made.Numbers());
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var output in outputs)
                hash.AppendData(MemoryMarshal.AsBytes(output.AsSpan()));
            now.Append($"{op} | {made.Name} | {Convert.ToHexString(hash.GetHashAndReset())[..16]}\n");
        }
        foreach (var (op, name, graph, numbers) in Int8Tests.Recorded)
        {
            var program = engine.Prepared(graph);
            var held = program.Hold();
            var weight = new CpuHeld(numbers[1].Length);
            weight.Write(StoredWeight.Of(numbers[1]));
            held[0] = weight;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(MemoryMarshal.AsBytes(program.Run([numbers[0]], held)[0].AsSpan()));
            now.Append($"{op} | {name} | {Convert.ToHexString(hash.GetHashAndReset())[..16]}\n");
        }
        SameAs("Bits.txt", now.ToString());

        static bool UsesTheCLibrary(Graph graph)
            => graph.Steps.Any(t => t.Op is Op.Exp or Op.Log or Op.Tanh or Op.Sigmoid or Op.Cos or Op.Sin or Op.Power
                || (t.Loop is { } loop && (UsesTheCLibrary(loop.Going) || UsesTheCLibrary(loop.Body))));
    }
}
