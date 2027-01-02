using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Abstractions.Journal;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Workflows;

// Queued runs: a queued run is an unfinished run with a job in the queue, and running the job resumes it.
internal sealed partial class WorkflowFeature : IWorkflowJobRunner
{
    private IWorkflowQueue? _queue;
    private IAsyncDisposable? _worker;

    public void UseQueue(IWorkflowQueue queue)
    {
        if (_queue is not null)
            throw new InvalidOperationException("The runtime already has a workflow queue.");
        _queue = queue;
    }

    private void ChooseQueue(AgentRuntimeFeatureContext context)
    {
        _queue ??= context.Services.GetService(typeof(IWorkflowQueue)) as IWorkflowQueue ?? new InMemoryWorkflowQueue();
        var sessions = context.SessionStore.PersistenceCapability == StorePersistenceCapability.RestartDurable;
        var workflows = _store!.PersistenceCapability == GraphStorePersistenceCapability.RestartDurable &&
                        Journal.PersistenceCapability == HPD.Graph.Abstractions.Journal.GraphJournalPersistence.Durable;
        if (_queue.PersistenceCapability == StorePersistenceCapability.RestartDurable)
        {
            if (!sessions || !workflows)
            {
                throw new InvalidOperationException(
                    "A durable workflow queue needs a durable session store and a durable workflow store, " +
                    "or the jobs it keeps could not run after a restart.");
            }
        }
        else if (sessions || workflows)
        {
            context.LoggerFactory?.CreateLogger<WorkflowFeature>().LogWarning(
                "Queued and scheduled workflow runs are kept in memory and will not survive a restart.");
        }
    }

    public async ValueTask OnStartedAsync(CancellationToken cancellationToken) =>
        _worker = await _queue!.StartAsync(this, cancellationToken).ConfigureAwait(false);

    public async Task<WorkflowTicket> EnqueueAsync(
        string workflowId,
        string input,
        WorkflowQueueOptions options,
        CancellationToken cancellationToken)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        ObjectDisposedException.ThrowIf(_disposed, context.Runtime);
        var queue = _queue!;
        var entries = options.RunConfigs ?? [];
        var data = entries.Count == 0
            ? null
            : RunConfigData.TryWrite(entries, context.Providers) ?? throw new ArgumentException(
                "A queued run's configs are saved with it, so nothing in them may exist only in code.");
        var hash = QueuedWorkflowRun.Hash(workflowId, input, options.SessionId, options.DueAt, data);
        if (options.IdempotencyKey is { } key &&
            await queue.FindAsync(key, hash, cancellationToken).ConfigureAwait(false) is { } existing)
            return existing;

        // The revision is the one current now, whatever is current when the job runs.
        await using var lease = await AcquireAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (options.SessionId is { } given &&
            await context.SessionStore.LoadSessionAsync(given, cancellationToken).ConfigureAwait(false) is null)
            throw new KeyNotFoundException($"Session '{given}' not found.");

        // A config that names no node of the workflow is refused now, not when the job runs.
        var known = await KnownIdsAsync(workflowId, entries, cancellationToken).ConfigureAwait(false);
        WorkflowRunSettings.Capture(
            lease.Workflow, entries, [WorkflowSelector.Registered(workflowId)], known, direct: true);

        var runId = Guid.NewGuid().ToString("N");
        var sessionId = options.SessionId ??
            (await context.Runtime.CreateSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).SessionId;
        var queued = false;
        try
        {
            var rootId = (await context.Runtime.CreateThreadAsync(
                    sessionId, $"wfrun.{workflowId}.{runId}", $"{workflowId} run", cancellationToken: cancellationToken)
                .ConfigureAwait(false)).ThreadId;
            await CreateRunAsync(
                lease.Workflow,
                runId,
                sessionId,
                new SavedRun(rootId, input, lease.Workflow.Stored?.Revision, lease.Workflow.Stored?.Config)
                {
                    WorkflowId = workflowId,
                    RunConfigs = data,
                    EvaluationOff = RunLimits.Current?.EvaluationOff == true
                },
                cancellationToken).ConfigureAwait(false);
            var ticket = await queue.EnqueueAsync(
                new QueuedWorkflowRun
                {
                    RunId = runId,
                    WorkflowId = workflowId,
                    SessionId = sessionId,
                    RootThreadId = rootId,
                    DueAt = options.DueAt,
                    IdempotencyKey = options.IdempotencyKey,
                    RequestHash = hash
                },
                cancellationToken).ConfigureAwait(false);
            queued = ticket.RunId == runId;
            return ticket;
        }
        finally
        {
            // Nothing is left behind when the job was not added, such as when the same request got there first.
            if (!queued)
            {
                await Journal.DeleteAsync(runId, CancellationToken.None).ConfigureAwait(false);
                if (options.SessionId is null)
                    await context.SessionStore.DeleteSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> CancelRunAsync(string runId, CancellationToken cancellationToken)
    {
        var queued = await _queue!.CancelAsync(runId, cancellationToken).ConfigureAwait(false);
        if (CancelHere(runId))
            return true;
        if (await LoadRunAsync(runId, cancellationToken).ConfigureAwait(false) is null)
            return queued;
        // A run that is running ends by its job's token; one that is waiting is removed here.
        var options = new GraphJournalOptions();
        var claim = await Journal.ClaimAsync(runId, options.Owner, options.Lease, cancellationToken)
            .ConfigureAwait(false);
        if (claim is null)
            return queued ? true : throw new WorkflowRunClaimedException(runId);
        try
        {
            await Journal.DeleteAsync(runId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await Journal.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    async Task IWorkflowJobRunner.RunAsync(QueuedWorkflowRun job, CancellationToken cancellationToken)
    {
        try
        {
            await Resume(job.RunId, runConfigs: null, cancellationToken).Completion.ConfigureAwait(false);
        }
        catch (WorkflowRunNotFoundException)
        {
            // Already finished, abandoned, or its session is gone.
        }
        catch (Exception exception) when (exception is WorkflowNotFoundException or WorkflowInvalidException)
        {
            // Trying again would fail the same way. The run stays listed as unfinished.
            _context!.LoggerFactory?.CreateLogger<WorkflowFeature>().LogError(
                exception, "Queued workflow run {RunId} of '{WorkflowId}' cannot run.", job.RunId, job.WorkflowId);
        }
    }
}
