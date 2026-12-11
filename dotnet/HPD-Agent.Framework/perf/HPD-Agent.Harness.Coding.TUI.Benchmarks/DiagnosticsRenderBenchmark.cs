using BenchmarkDotNet.Attributes;

namespace HPD.Agent.Harness.Coding.TUI.Benchmarks;

[MemoryDiagnoser]
public class DiagnosticsRenderBenchmark
{
    private CodingBenchmarkState _none = null!;
    private CodingBenchmarkState _ten = null!;
    private CodingBenchmarkState _thousand = null!;

    [GlobalSetup]
    public void Setup()
    {
        _none = CodingBenchmarkScenarios.CreateState();

        _ten = CodingBenchmarkScenarios.CreateState();
        _ten.Apply(CodingBenchmarkScenarios.Diagnostics(10));

        _thousand = CodingBenchmarkScenarios.CreateState();
        _thousand.Apply(CodingBenchmarkScenarios.Diagnostics(1_000));
    }

    [Benchmark(Baseline = true)]
    public string NoDiagnostics()
        => CodingBenchmarkScenarios.RenderTranscript(_none, width: 100, height: 24);

    [Benchmark]
    public string TenDiagnostics()
        => CodingBenchmarkScenarios.RenderTranscript(_ten, width: 100, height: 48);

    [Benchmark]
    public string ThousandDiagnostics()
        => CodingBenchmarkScenarios.RenderTranscript(_thousand, width: 100, height: 48);
}
