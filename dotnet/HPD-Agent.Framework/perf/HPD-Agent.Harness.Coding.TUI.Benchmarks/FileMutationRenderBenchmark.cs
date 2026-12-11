using BenchmarkDotNet.Attributes;

namespace HPD.Agent.Harness.Coding.TUI.Benchmarks;

[MemoryDiagnoser]
public class FileMutationRenderBenchmark
{
    private CodingBenchmarkState _smallDiff = null!;
    private CodingBenchmarkState _largeDiff = null!;
    private CodingBenchmarkState _withDiagnostics = null!;

    [GlobalSetup]
    public void Setup()
    {
        _smallDiff = CodingBenchmarkScenarios.CreateState();
        _smallDiff.Apply(CodingBenchmarkScenarios.Mutation(hunkCount: 1, linesPerHunk: 8));

        _largeDiff = CodingBenchmarkScenarios.CreateState();
        _largeDiff.Apply(CodingBenchmarkScenarios.Mutation(hunkCount: 20, linesPerHunk: 20));

        _withDiagnostics = CodingBenchmarkScenarios.CreateState();
        _withDiagnostics.Apply(CodingBenchmarkScenarios.Mutation(hunkCount: 20, linesPerHunk: 20));
        _withDiagnostics.Apply(CodingBenchmarkScenarios.Diagnostics(1_000));
    }

    [Benchmark(Baseline = true)]
    public string SmallDiff()
        => CodingBenchmarkScenarios.RenderTranscript(_smallDiff, width: 100, height: 48);

    [Benchmark]
    public string LargeDiff()
        => CodingBenchmarkScenarios.RenderTranscript(_largeDiff, width: 100, height: 80);

    [Benchmark]
    public string AttachedDiagnostics()
        => CodingBenchmarkScenarios.RenderTranscript(_withDiagnostics, width: 100, height: 80);
}
