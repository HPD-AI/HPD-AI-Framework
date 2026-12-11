using BenchmarkDotNet.Attributes;

namespace HPD.Agent.Harness.Coding.TUI.Benchmarks;

[MemoryDiagnoser]
public class CodingCommandStreamingBenchmark
{
    [Params(100, 1_000, 10_000)]
    public int Chunks { get; set; }

    [Benchmark(Baseline = true)]
    public CodingBenchmarkState StdoutOnly()
    {
        var state = CodingBenchmarkScenarios.CreateState();
        CodingBenchmarkScenarios.PopulateCommand(state, Chunks);
        return state;
    }

    [Benchmark]
    public CodingBenchmarkState StderrOnly()
    {
        var state = CodingBenchmarkScenarios.CreateState();
        CodingBenchmarkScenarios.PopulateCommand(
            state,
            Chunks,
            ExecuteCommandStreamKind.Stderr);
        return state;
    }

    [Benchmark]
    public CodingBenchmarkState MixedStreams()
    {
        var state = CodingBenchmarkScenarios.CreateState();
        state.Apply(CodingBenchmarkScenarios.Started("dotnet test"));
        for (var i = 0; i < Chunks; i++)
        {
            var stream = i % 2 == 0 ? ExecuteCommandStreamKind.Stdout : ExecuteCommandStreamKind.Stderr;
            state.Apply(CodingBenchmarkScenarios.Output($"line {i:D5} {new string('x', 80)}\n", stream));
        }

        return state;
    }
}
