using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

namespace HPD.Agent.ToolHarness.Coding.AgentTasks;

/// <summary>A programming task in a fresh copy of its project, with the language servers and debuggers or without them.</summary>
internal sealed class CodingRun : TaskRun
{
    private static readonly string Source = Path.Combine(AppContext.BaseDirectory, "tasks");
    private readonly CodingTask _task;
    private readonly bool _tools;

    private CodingRun(CodingTask task, bool tools, string folder) : base(folder) => (_task, _tools) = (task, tools);

    public string Changes { get; private set; } = "";

    public override string Ask => _task.Ask;
    public override string[] Functions => [.. (string[])["ReadFile", "WriteFile", "EditFile", "ListDirectory", "GlobSearch", "Grep", "ExecuteCommand"], .. _tools ? ["Debug"] : (string[])[]];
    public override CodingHarnessConfig Harness => new() { LanguageServers = new() { Enabled = _tools } };
    public override ProvisionedEnvironment Environment =>
        new LocalEnvironment(Folder) { AllowEscape = false, Variables = { "DOTNET_ROOT", "GEM_HOME", "GEM_PATH", "CARGO_HOME", "RUSTUP_HOME" } };

    public static async Task<CodingRun> OpenAsync(CodingTask task, bool tools, string folder, CancellationToken ct)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Copy(Path.Combine(Source, task.Name, "project"), folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "node_modules/\ndist/\nbin/\nobj/\ntarget/\n__pycache__/\n", ct);
        var run = new CodingRun(task, tools, folder);
        await run.NeedsAsync("git init -q && git add -A && git -c user.name=task -c user.email=task@localhost commit -q -m Start", ct);
        if (task.Prepare is { } prepare) await run.NeedsAsync(prepare, ct);
        return run;
    }

    /// <summary>Lays the hidden tests over the project and runs them.</summary>
    public async Task<(bool Right, string Output)> CheckAsync(CancellationToken ct)
    {
        Changes = (await RunAsync("git add -A && git diff --cached $(git rev-list --max-parents=0 HEAD)", ct)).Output;
        Copy(Path.Combine(Source, _task.Name, "check"), Folder);
        return await RunAsync(_task.Check, ct);
    }

    protected override async Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct)
    {
        var (right, output) = await CheckAsync(ct);
        return right ? OracleResult.Pass() : OracleResult.Fail(output.Length > 4000 ? output[^4000..] : output);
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
