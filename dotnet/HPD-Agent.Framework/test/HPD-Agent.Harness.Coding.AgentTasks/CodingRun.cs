using System.Diagnostics;
using System.Text;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;

namespace HPD.Agent.ToolHarness.Coding.AgentTasks;

/// <summary>One agent at one task, in a fresh copy of its project.</summary>
internal sealed class CodingRun : TaskOracleEvaluator
{
    public const string Metric = "Task";
    private static readonly string Source = Path.Combine(AppContext.BaseDirectory, "tasks");

    // What the checks of the agent's work get of our variables: no keys.
    private static readonly string[] Variables = ["PATH", "HOME", "LANG", "DOTNET_ROOT", "GEM_HOME", "GEM_PATH", "CARGO_HOME", "RUSTUP_HOME", "HTTPS_PROXY", "NODE_EXTRA_CA_CERTS"];

    private CodingRun(CodingTask task, string folder) => (Task, Folder) = (task, folder);

    public CodingTask Task { get; }
    public string Folder { get; }
    /// <summary>What the tools were called with and answered, for the transcript.</summary>
    public StringBuilder Calls { get; } = new();
    public TurnEvaluationContext? Turn { get; private set; }
    public string Changes { get; private set; } = "";

    protected override string OracleMetricName => Metric;
    protected override bool JudgesClaim => true;

    public static async Task<CodingRun> OpenAsync(CodingTask task, string folder, CancellationToken ct)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Copy(Path.Combine(Source, task.Name, "project"), folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "node_modules/\ndist/\nbin/\nobj/\ntarget/\n__pycache__/\n", ct);
        var run = new CodingRun(task, folder);
        await run.NeedsAsync("git init -q && git add -A && git -c user.name=task -c user.email=task@localhost commit -q -m Start", ct);
        if (task.Prepare is { } prepare) await run.NeedsAsync(prepare, ct);
        return run;
    }

    /// <summary>Lays the hidden tests over the project and runs them.</summary>
    public async Task<(bool Right, string Output)> CheckAsync(CancellationToken ct)
    {
        Changes = (await RunAsync("git add -A && git diff --cached $(git rev-list --max-parents=0 HEAD)", ct)).Output;
        Copy(Path.Combine(Source, Task.Name, "check"), Folder);
        return await RunAsync(Task.Check, ct);
    }

    protected override async Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct)
    {
        Turn = ctx;
        var (right, output) = await CheckAsync(ct);
        return right ? OracleResult.Pass() : OracleResult.Fail(output.Length > 4000 ? output[^4000..] : output);
    }

    private async Task NeedsAsync(string line, CancellationToken ct)
    {
        if (await RunAsync(line, ct) is (false, var output)) throw new InvalidOperationException($"{line}\n{output}");
    }

    private async Task<(bool Succeeded, string Output)> RunAsync(string line, CancellationToken ct)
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

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
