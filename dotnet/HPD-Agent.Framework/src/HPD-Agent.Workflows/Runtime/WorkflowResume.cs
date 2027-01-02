using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;

namespace HPD.Agent.Workflows;

/// <summary>A run that has not finished: one still running, or one that stopped part way and can be resumed.</summary>
public sealed record WorkflowRunInfo(
    string RunId,
    string WorkflowId,
    string SessionId,
    string RootThreadId,
    DateTimeOffset StartedAt);

/// <summary>Where a run has got to.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowRunState>))]
public enum WorkflowRunState
{
    /// <summary>This runtime is running it.</summary>
    Running,

    /// <summary>
    /// It has not finished and this runtime is not running it: it is queued, it stopped and can be resumed, or another
    /// process is running it.
    /// </summary>
    Unfinished,

    Succeeded,
    Failed,
    Cancelled
}

/// <summary>A run of a session, and how it ended when it has.</summary>
public sealed record WorkflowRunStatus(
    string RunId,
    string WorkflowId,
    string SessionId,
    string RootThreadId,
    WorkflowRunState State)
{
    /// <summary>The answer of a run that succeeded.</summary>
    public string? Output { get; init; }

    public string? Error { get; init; }
}

/// <summary>There is no unfinished run with the id.</summary>
public sealed class WorkflowRunNotFoundException(string runId)
    : KeyNotFoundException($"There is no unfinished workflow run '{runId}'.")
{
    public string RunId { get; } = runId;
}

/// <summary>The run is being run already, here or by another process.</summary>
public sealed class WorkflowRunClaimedException(string runId)
    : InvalidOperationException($"Workflow run '{runId}' is already running.")
{
    public string RunId { get; } = runId;
}

/// <summary>A runtime's workflow runs: list them, read one, resume or cancel it.</summary>
public sealed class WorkflowRuns
{
    private readonly AgentRuntime _runtime;

    internal WorkflowRuns(AgentRuntime runtime) => _runtime = runtime;

    /// <summary>
    /// Lists unfinished runs, oldest first; those of one session when it is given. Runs whose session has been deleted
    /// are removed.
    /// </summary>
    public async Task<IReadOnlyList<WorkflowRunInfo>> ListUnfinishedAsync(
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        var runs = new List<WorkflowRunInfo>();
        foreach (var execution in await feature.Journal.ListUnfinishedAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            // The store may journal executions other than workflow runs.
            if (SavedRun.Read(execution.Started) is not { } state)
                continue;
            if (execution.OwnerKey is null || await _runtime.SessionStore
                    .LoadSessionAsync(execution.OwnerKey, cancellationToken).ConfigureAwait(false) is null)
            {
                await feature.Journal.DeleteAsync(execution.ExecutionId, cancellationToken).ConfigureAwait(false);
                continue;
            }

            runs.Add(new WorkflowRunInfo(
                execution.ExecutionId, state.WorkflowId, execution.OwnerKey, state.RootThreadId, execution.StartedAt));
        }

        return runs.OrderBy(run => run.StartedAt).ToList();
    }

    /// <summary>Lists the runs a session holds, finished or not, with where each has got to.</summary>
    public async Task<IReadOnlyList<WorkflowRunStatus>> ListAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        var runs = new List<WorkflowRunStatus>();
        await foreach (var root in RootsAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            runs.Add(await StatusAsync(feature, sessionId, root.WorkflowId, root.RunId, root.ThreadId, cancellationToken)
                .ConfigureAwait(false));
        }

        return runs;
    }

    /// <summary>Gets one run of a session, or null when the session has none with the id.</summary>
    public async Task<WorkflowRunStatus?> GetAsync(
        string sessionId,
        string runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var root in RootsAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            if (root.RunId == runId)
            {
                return await StatusAsync(feature, sessionId, root.WorkflowId, runId, root.ThreadId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return null;
    }

    // Each run has a root thread in its session, named wfrun.{workflow}.{run}.
    private async IAsyncEnumerable<(string WorkflowId, string RunId, string ThreadId)> RootsAsync(
        string sessionId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await _runtime.SessionStore.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
            yield break;
        await foreach (var thread in _runtime.SessionStore
                           .ListThreadsAsync(sessionId, new ThreadListRequest(), cancellationToken)
                           .ConfigureAwait(false))
        {
            if (thread.Key.ThreadId.Split('.') is ["wfrun", var workflowId, var runId])
                yield return (workflowId, runId, thread.Key.ThreadId);
        }
    }

    // An unfinished run has a record; a finished one is known by the final event on its root thread.
    private async Task<WorkflowRunStatus> StatusAsync(
        WorkflowFeature feature,
        string sessionId,
        string workflowId,
        string runId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var status = new WorkflowRunStatus(runId, workflowId, sessionId, threadId, WorkflowRunState.Cancelled);
        if (feature.IsRunningHere(runId))
            return status with { State = WorkflowRunState.Running };
        if (await feature.LoadRunAsync(runId, cancellationToken).ConfigureAwait(false) is not null)
            return status with { State = WorkflowRunState.Unfinished };

        var thread = new ThreadKey(sessionId, threadId);
        if (await _runtime.SessionStore.GetThreadEventHeadAsync(thread, cancellationToken).ConfigureAwait(false) is null)
            return status;
        WorkflowCompletedEvent? completed = null;
        await foreach (var batch in _runtime.SessionStore
                           .ReadThreadEventsAsync(thread, new ThreadEventReadRequest(default), cancellationToken)
                           .ConfigureAwait(false))
        {
            completed = batch.Events.OfType<WorkflowCompletedEvent>().LastOrDefault() ?? completed;
        }

        return completed is null
            ? status
            : status with
            {
                State = completed.Outcome switch
                {
                    WorkflowOutcome.Succeeded => WorkflowRunState.Succeeded,
                    WorkflowOutcome.Failed => WorkflowRunState.Failed,
                    _ => WorkflowRunState.Cancelled
                },
                Output = completed.Output,
                Error = completed.ErrorMessage
            };
    }

    /// <summary>
    /// Carries on a run that stopped part way, in its session and threads and with the revision it started with, from
    /// its journal. Nodes that had settled are not run again; an approval that was answered is not asked again, and one
    /// that was not is asked again. An agent node that was running when the run stopped settles failed, since its turn
    /// may have had effects; other nodes that were running run again.
    /// </summary>
    /// <param name="runConfigs">Replaces the run configs the run was saved with.</param>
    public WorkflowRun ResumeAsync(
        string runId,
        IReadOnlyList<WorkflowRunConfig>? runConfigs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var feature = FeatureAsync(cancellationToken);
        return feature.IsCompletedSuccessfully
            ? feature.Result.Resume(runId, runConfigs, cancellationToken)
            : WorkflowRun.Deferred(async started =>
            {
                var run = (await feature.ConfigureAwait(false)).Resume(runId, runConfigs, cancellationToken);
                return await run.ForwardAsync(started).ConfigureAwait(false);
            });
    }

    /// <summary>
    /// Cancels a run this runtime is running or has queued, or gives up one that stopped part way, so that it is not
    /// listed or resumed. False when there is nothing to cancel.
    /// </summary>
    /// <exception cref="WorkflowRunClaimedException">Another process is running it.</exception>
    public async Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        return await feature.CancelRunAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    private Task<WorkflowFeature> FeatureAsync(CancellationToken cancellationToken) =>
        _runtime.GetOrAddFeatureAsync(() => new WorkflowFeature(), cancellationToken);
}

/// <summary>What a run's journal keeps about it besides its session, in its start's metadata.</summary>
/// <param name="Revision">The revision of a stored workflow; null for one registered in code.</param>
/// <param name="Config">That revision's graph, so that a resumed run uses it even after the workflow changed.</param>
internal sealed record SavedRun(string RootThreadId, string Input, string? Revision = null, string? Config = null)
{
    private const string Key = "hpd.workflow.run";

    public required string WorkflowId { get; init; }

    /// <summary>The run's entries as data.</summary>
    public string? RunConfigs { get; init; }

    /// <summary>The run had entries that exist only in code, which resuming it needs given again.</summary>
    public bool RunConfigsInCode { get; init; }

    /// <summary>What the run that started or queued this one was limited to, which holds for this one too; null for nothing.</summary>
    public RunLimits? Limits { get; init; }

    /// <summary>The run a journal's start describes; null when the execution is not a workflow run.</summary>
    public static SavedRun? Read(ExecutionStartedEntry started) =>
        started.Metadata?.TryGetValue(Key, out var json) == true
            ? JsonSerializer.Deserialize(json, SavedRunJson.Default.SavedRun)
            : null;

    public IReadOnlyDictionary<string, string> Metadata() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Key] = JsonSerializer.Serialize(this, SavedRunJson.Default.SavedRun)
    };
}

[JsonSerializable(typeof(SavedRun))]
internal sealed partial class SavedRunJson : JsonSerializerContext;

/// <summary>Where a run is journaled so that it can be resumed.</summary>
internal sealed record RunRecord(string RunId, IGraphJournalStore Journal, GraphJournalOptions Options)
{
    /// <summary>Set when the run is being resumed.</summary>
    public (string SessionId, SavedRun Saved)? Resumed { get; init; }
}

internal sealed partial class WorkflowFeature
{
    public WorkflowRun Resume(
        string runId,
        IReadOnlyList<WorkflowRunConfig>? runConfigs,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, _context!.Runtime);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposing.Token);
            var run = WorkflowRun.Deferred(async started =>
            {
                using (linked)
                    return await ResumeAsync(runId, runConfigs, started, linked.Token).ConfigureAwait(false);
            });
            Track(run.Completion);
            return run;
        }
    }

    private async Task<WorkflowRunResult> ResumeAsync(
        string runId,
        IReadOnlyList<WorkflowRunConfig>? runConfigs,
        TaskCompletionSource<WorkflowRunStart> runStart,
        CancellationToken cancellationToken)
    {
        // Looked for before claiming, so that claiming never creates anything for an id that is not a run.
        if (await LoadRunAsync(runId, cancellationToken).ConfigureAwait(false) is null)
            throw new WorkflowRunNotFoundException(runId);
        // Held until the run ends, by an owner of this resume alone; the graph engine claims the run again as that
        // owner and renews it.
        var options = new GraphJournalOptions();
        var claim = await Journal.ClaimAsync(runId, options.Owner, options.Lease, cancellationToken)
            .ConfigureAwait(false) ?? throw new WorkflowRunClaimedException(runId);
        try
        {
            // Read again: whoever held the claim may have finished the run.
            var (started, saved) = await LoadRunAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkflowRunNotFoundException(runId);
            if (started.OwnerKey is not { } sessionId || await _context!.SessionStore
                    .LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
            {
                await Journal.DeleteAsync(runId, cancellationToken).ConfigureAwait(false);
                throw new WorkflowRunNotFoundException(runId);
            }

            // Configs given to a resume are for that resume; the journal keeps those the run started with.
            if (runConfigs is not { Count: > 0 })
            {
                if (saved.RunConfigsInCode)
                {
                    throw new ArgumentException(
                        $"Run '{runId}' was started with run configs that exist only in code. Resume it with them.");
                }

                if (saved.RunConfigs is { } kept)
                    runConfigs = RunConfigData.Read(kept, _context!.Providers);
            }

            var workflowId = saved.WorkflowId;
            await using var lease = saved is { Revision: { } revision, Config: { } json }
                ? await HoldRevisionAsync(workflowId, revision, json, cancellationToken).ConfigureAwait(false)
                : new WorkflowLease(_workflows.TryGetValue(workflowId, out var code)
                    ? code
                    : throw new WorkflowNotFoundException(workflowId));
            var known = await KnownIdsAsync(workflowId, runConfigs, cancellationToken).ConfigureAwait(false);
            // What caused the run is over, and who resumes it can be limited as well.
            using var limits = RunLimits.Enter(saved.Limits?.And(RunLimits.Current) ?? RunLimits.Current);
            return await Start(
                    lease.Workflow, saved.Input, sessionId, runConfigs,
                    [WorkflowSelector.Registered(workflowId)], known, turn: null, caller: null, cancellationToken,
                    new RunRecord(runId, Journal, options) { Resumed = (sessionId, saved) })
                .ForwardAsync(runStart)
                .ConfigureAwait(false);
        }
        finally
        {
            await Journal.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Journals the start of a run without running it, with its session id as owner key and what resuming it needs as
    /// metadata. Running it is resuming it.
    /// </summary>
    public Task CreateRunAsync(
        CompiledWorkflow workflow,
        string runId,
        string sessionId,
        SavedRun saved,
        CancellationToken cancellationToken)
    {
        var services = _context!.Services;
        var graph = new GraphContext(runId, workflow.Graph, services)
        {
            OwnerKey = sessionId,
            ExecutionMetadata = saved.Metadata()
        };
        graph.Channels["input:request"].Set(saved.Input);
        return new GraphOrchestrator<GraphContext>(services, journalStore: Journal)
            .CreateAsync(graph, cancellationToken);
    }

    /// <summary>An unfinished workflow run's start, read from its journal; null when there is none.</summary>
    public async Task<(ExecutionStartedEntry Started, SavedRun Saved)?> LoadRunAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        var entries = await Journal.ReadAsync(runId, 0, cancellationToken).ConfigureAwait(false);
        return entries is [ExecutionStartedEntry started, ..] && entries[^1] is not ExecutionEndedEntry &&
               SavedRun.Read(started) is { } saved
            ? (started, saved)
            : null;
    }

    private async Task<WorkflowLease> HoldRevisionAsync(
        string id,
        string revision,
        string json,
        CancellationToken cancellationToken)
    {
        var config = GraphConfigSerializer.DeserializeConfig(json)
            ?? throw new WorkflowInvalidException(id, ["The saved graph of the run is empty."]);
        await _revising.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var loaded = await LoadAsync(id, revision, config, current: false, cancellationToken).ConfigureAwait(false);
            loaded.Users++;
            return new WorkflowLease(loaded.Workflow, () => ReleaseAsync(id, revision));
        }
        finally
        {
            _revising.Release();
        }
    }
}
