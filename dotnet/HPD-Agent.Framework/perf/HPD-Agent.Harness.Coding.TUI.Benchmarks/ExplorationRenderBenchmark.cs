using BenchmarkDotNet.Attributes;

namespace HPD.Agent.Harness.Coding.TUI.Benchmarks;

[MemoryDiagnoser]
public class ExplorationRenderBenchmark
{
    private CodingBenchmarkState _oneRead = null!;
    private CodingBenchmarkState _manyReads = null!;

    [GlobalSetup]
    public void Setup()
    {
        _oneRead = CodingBenchmarkScenarios.CreateState();
        CodingBenchmarkScenarios.PopulateExploration(_oneRead, operations: 1);

        _manyReads = CodingBenchmarkScenarios.CreateState();
        CodingBenchmarkScenarios.PopulateExploration(_manyReads, operations: 100);
    }

    [Benchmark(Baseline = true)]
    public string OneRead()
        => CodingBenchmarkScenarios.RenderTranscript(_oneRead, width: 100, height: 24);

    [Benchmark]
    public string ManyReadsCoalesced()
        => CodingBenchmarkScenarios.RenderTranscript(_manyReads, width: 100, height: 48);
}
