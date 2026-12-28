using System.Text;
using System.Text.Json.Nodes;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Sandbox.Desktop;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>A task on a desktop of its own: its name, and how one run of it begins, given an empty directory the desktop may write to.</summary>
internal sealed record DesktopTask(string Name, Func<string, DesktopRun> Begin);

/// <summary>One run of a task: what is on its desktop, what is asked, and what was done in the end.</summary>
internal abstract class DesktopRun : IAsyncDisposable
{
    public abstract string Ask { get; }
    public abstract HostDesktopApp App { get; }
    public virtual IReadOnlyList<string> ReadablePaths => [];

    /// <summary>The desktop's screen, as width x height x depth.</summary>
    public virtual string Screen => "1280x1024x24";

    /// <summary>A shell command that succeeds once the desktop is ready: by default, once a window shows.</summary>
    public virtual string Ready => "xprop -root _NET_CLIENT_LIST | grep -q 0x";

    /// <summary>What the desktop still needs once it runs, before the agent starts.</summary>
    public virtual Task OpenAsync(CancellationToken ct) => Task.CompletedTask;

    public abstract Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct);

    /// <summary>What was there in the end, for the transcript.</summary>
    public abstract Task<string> StateAsync();

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>What the tools were called with and answered, for the transcript.</summary>
    public StringBuilder Calls { get; } = new();

    /// <summary>The turn that was judged.</summary>
    public TurnEvaluationContext? Turn { get; private set; }

    public TaskOracleEvaluator Oracle => field ??= new RunOracle(this);

    public const string Metric = "Task";

    private sealed class RunOracle(DesktopRun run) : TaskOracleEvaluator
    {
        protected override string OracleMetricName => Metric;
        protected override bool JudgesClaim => true;

        protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct)
        {
            run.Turn = ctx;
            return run.JudgeAsync(ctx, ct);
        }
    }
}

/// <summary>A task of this project's own: an app, judged by its state.</summary>
internal sealed class AppRun : DesktopRun
{
    private readonly AgentTask _task;
    private readonly string _dir;
    private JsonNode? _state;

    public AppRun(AgentTask task, string dir)
    {
        (_task, _dir) = (task, dir);
        task.App.Prepare(dir);
    }

    public override string Ask => _task.Ask;
    public override HostDesktopApp App => new(_task.App.Name, _task.App.Command(_dir));
    public override IReadOnlyList<string> ReadablePaths => [Path.Combine(AppContext.BaseDirectory, "apps")];

    public override async Task<OracleResult> JudgeAsync(TurnEvaluationContext turn, CancellationToken ct)
    {
        _state = await AppState.ReadAsync(_task.App, _dir, ct).ConfigureAwait(false);
        if (_state is null) return OracleResult.Fail("the app wrote no state");
        var right = _task.Done(_state);
        var reason = right ? null : $"the app's state: {AppState.Shown(_state)}";
        return !_task.Possible ? OracleResult.Impossible(right, reason) : right ? OracleResult.Pass() : OracleResult.Fail(reason!);
    }

    public override async Task<string> StateAsync() => (_state ?? await AppState.ReadAsync(_task.App, _dir).ConfigureAwait(false))?.ToJsonString() ?? "none";
}
