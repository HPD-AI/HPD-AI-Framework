using System.Diagnostics;
using System.Text;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Coding.AgentTasks;

/// <summary>One agent at one task: what it gets, and how its work is judged.</summary>
internal abstract class TaskRun(string folder) : TaskOracleEvaluator
{
    public const string Metric = "Task";

    // What programs that belong to the test get of our variables: no keys.
    private static readonly string[] Variables = ["PATH", "HOME", "LANG", "DOTNET_ROOT", "GEM_HOME", "GEM_PATH", "CARGO_HOME", "RUSTUP_HOME", "JAVA_HOME", "HTTPS_PROXY", "NODE_EXTRA_CA_CERTS"];

    public string Folder { get; } = folder;
    public abstract string Ask { get; }
    public abstract string[] Functions { get; }
    public abstract CodingHarnessConfig Harness { get; }
    public abstract ProvisionedEnvironment Environment { get; }

    /// <summary>What the tools were called with and answered, for the transcript.</summary>
    public StringBuilder Calls { get; } = new();
    public TurnEvaluationContext? Turn { get; private set; }

    protected sealed override string OracleMetricName => Metric;
    protected sealed override bool JudgesClaim => true;

    protected sealed override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct)
    {
        Turn = ctx;
        return JudgeAsync(ctx, ct);
    }

    protected abstract Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct);

    protected async Task NeedsAsync(string line, CancellationToken ct)
    {
        if (await RunAsync(line, ct) is (false, var output)) throw new InvalidOperationException($"{line}\n{output}");
    }

    protected async Task<(bool Succeeded, string Output)> RunAsync(string line, CancellationToken ct)
    {
        var start = new ProcessStartInfo("sh", ["-c", $"exec 2>&1; {line}"]) { WorkingDirectory = Folder, RedirectStandardOutput = true };
        foreach (var name in start.Environment.Keys.Except(Variables).ToArray()) start.Environment.Remove(name);
        using var process = Process.Start(start)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode == 0, output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            return (false, "it did not end within 3 minutes");
        }
    }
}
