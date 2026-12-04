using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>
/// A queue in HPD Base that several processes can share. Each looks for due jobs at an interval, claims one by writing
/// its record against the revision it read, and keeps the claim renewed while the job runs.
/// </summary>
public sealed class HpdBaseWorkflowQueue : IWorkflowQueue
{
    private const int PageSize = 250;
    private const string Waiting = "waiting";
    private const string Cancelled = "cancelled";
    private const string Key = "key";
    private static readonly PrincipalContext QueuePrincipal = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-agent-stores",
    };

    private readonly BaseSession _session;
    private readonly ILogger? _logger;

    public HpdBaseWorkflowQueue(IBaseSessionFactory sessions, ILogger<HpdBaseWorkflowQueue>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        _session = sessions.For(QueuePrincipal);
        _logger = logger;
    }

    public StorePersistenceCapability PersistenceCapability => StorePersistenceCapability.RestartDurable;

    /// <summary>How often a process looks for due and cancelled jobs.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a claim lasts without being renewed, after which another process takes the job.</summary>
    public TimeSpan ClaimDuration { get; init; } = TimeSpan.FromMinutes(1);

    private BaseCollectionSession<HpdBaseWorkflowJob> Jobs => _session.Collection(HpdBaseWorkflowJob.Collection);

    public async Task<WorkflowTicket?> FindAsync(
        string idempotencyKey,
        string requestHash,
        CancellationToken cancellationToken = default)
    {
        if (await ReadAsync(KeyId(idempotencyKey), cancellationToken).ConfigureAwait(false) is not { } record)
            return null;
        var used = Read(record.Value);
        return used.RequestHash == requestHash
            ? used.Ticket
            : throw new WorkflowIdempotencyConflictException(idempotencyKey);
    }

    public async Task<WorkflowTicket> EnqueueAsync(QueuedWorkflowRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        var json = JsonSerializer.Serialize(run, HpdWorkflowStoreJsonContext.Default.QueuedWorkflowRun);
        if (run.IdempotencyKey is { } key)
        {
            // The key's record decides which of two identical requests is the run.
            var used = Record(KeyId(key), Key, json, DateTimeOffset.UnixEpoch);
            if (!await CreateAsync(used, cancellationToken).ConfigureAwait(false))
                return (await FindAsync(key, run.RequestHash, cancellationToken).ConfigureAwait(false))!;
        }

        var job = Record(JobId(run.RunId), Waiting, json, run.DueAt?.ToUniversalTime() ?? DateTimeOffset.UtcNow);
        if (!await CreateAsync(job, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Run '{run.RunId}' is already queued.");
        return run.Ticket;
    }

    public async Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var id = JobId(runId);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await ReadAsync(id, cancellationToken).ConfigureAwait(false) is not { } record)
                return false;
            var claimed = record.Value.ClaimedBy.Length > 0 && record.Value.ClaimedUntil > DateTimeOffset.UtcNow;
            if (!claimed)
            {
                await Jobs.DeleteAsync(RecordId.Create(id), cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }

            // Whoever runs it sees this when it next looks.
            if (await UpdateAsync(record, record.Value with { State = Cancelled }, cancellationToken).ConfigureAwait(false))
                return true;
        }

        throw new InvalidOperationException($"Run '{runId}' kept changing while it was being cancelled.");
    }

    public Task<IAsyncDisposable> StartAsync(
        IWorkflowJobRunner runner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        return Task.FromResult<IAsyncDisposable>(new Worker(this, runner));
    }

    private async Task<List<BaseRecord<HpdBaseWorkflowJob>>> ListAsync(CancellationToken cancellationToken)
    {
        var jobs = new List<BaseRecord<HpdBaseWorkflowJob>>();
        var query = Jobs.Query().OrderBy(HpdBaseWorkflowJob.Fields.JobId).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(cancellationToken).ConfigureAwait(false)).RequireValue();
            jobs.AddRange(page.Items);
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return jobs;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    private async Task<BaseRecord<HpdBaseWorkflowJob>?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        var result = await Jobs.GetAsync(RecordId.Create(id), cancellationToken).ConfigureAwait(false);
        return result is BaseFailure<BaseRecord<HpdBaseWorkflowJob>> failure && failure.Status == OperationStatus.NotFound
            ? null
            : result.RequireValue();
    }

    private async Task<bool> CreateAsync(HpdBaseWorkflowJob job, CancellationToken cancellationToken)
    {
        var saved = await Jobs.UpsertAsync(
            RecordId.Create(job.JobId), job, job, RecordUpsertExistenceCondition.CreateOnly,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (saved is BaseFailure<BaseUpsertResult<HpdBaseWorkflowJob>> failure && failure.Status == OperationStatus.Conflict)
            return false;
        saved.RequireValue();
        return true;
    }

    private async Task<bool> UpdateAsync(
        BaseRecord<HpdBaseWorkflowJob> read,
        HpdBaseWorkflowJob next,
        CancellationToken cancellationToken)
    {
        var saved = await Jobs.UpsertAsync(
            RecordId.Create(next.JobId), next, next, RecordUpsertExistenceCondition.UpdateOnly,
            read.Revision ?? throw new InvalidOperationException($"Job '{next.JobId}' has no Base revision."),
            cancellationToken).ConfigureAwait(false);
        if (saved is BaseFailure<BaseUpsertResult<HpdBaseWorkflowJob>> failure &&
            failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
            return false;
        saved.RequireValue();
        return true;
    }

    private static HpdBaseWorkflowJob Record(string id, string state, string run, DateTimeOffset due) => new()
    {
        JobId = id, State = state, Run = run, DueAt = due, ClaimedBy = string.Empty,
        ClaimedUntil = DateTimeOffset.UnixEpoch
    };

    private static QueuedWorkflowRun Read(HpdBaseWorkflowJob job) =>
        JsonSerializer.Deserialize(job.Run, HpdWorkflowStoreJsonContext.Default.QueuedWorkflowRun)
        ?? throw new InvalidDataException($"Job '{job.JobId}' is empty.");

    private static string JobId(string runId) => "job_" + Digest(runId);

    private static string KeyId(string key) => "key_" + Digest(key);

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Worker : IAsyncDisposable
    {
        private readonly HpdBaseWorkflowQueue _queue;
        private readonly IWorkflowJobRunner _runner;
        private readonly CancellationTokenSource _stopping = new();
        private readonly Dictionary<string, (CancellationTokenSource Cancel, Task Task)> _running = new();
        private readonly string _holder = Guid.NewGuid().ToString("N");
        private readonly Task _loop;

        public Worker(HpdBaseWorkflowQueue queue, IWorkflowJobRunner runner)
        {
            (_queue, _runner) = (queue, runner);
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            using var timer = new PeriodicTimer(_queue.PollInterval);
            try
            {
                do
                {
                    try
                    {
                        await LookAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception) when (!_stopping.IsCancellationRequested)
                    {
                        _queue._logger?.LogWarning(exception, "Could not look for queued workflow runs.");
                    }
                }
                while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false));
            }
            catch (Exception) when (_stopping.IsCancellationRequested)
            {
                // Base reports a cancelled operation with an exception of its own.
            }
        }

        private async Task LookAsync()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var record in await _queue.ListAsync(_stopping.Token).ConfigureAwait(false))
            {
                var job = record.Value;
                if (job.State == Key)
                    continue;

                CancellationTokenSource? mine;
                lock (_running)
                    mine = _running.TryGetValue(job.JobId, out var running) ? running.Cancel : null;
                if (mine is not null)
                {
                    if (job.State == Cancelled)
                        await mine.CancelAsync().ConfigureAwait(false);
                    else if (job.ClaimedUntil - now < _queue.ClaimDuration * 0.67)
                        await _queue.UpdateAsync(record, job with { ClaimedUntil = now + _queue.ClaimDuration }, _stopping.Token)
                            .ConfigureAwait(false);
                    continue;
                }

                var claimed = job.ClaimedBy.Length > 0 && job.ClaimedUntil > now;
                if (claimed)
                    continue;
                if (job.State == Cancelled)
                {
                    await _queue.Jobs.DeleteAsync(RecordId.Create(job.JobId), cancellationToken: _stopping.Token)
                        .ConfigureAwait(false);
                    continue;
                }

                if (job.DueAt > now || !await _queue.UpdateAsync(
                        record, job with { ClaimedBy = _holder, ClaimedUntil = now + _queue.ClaimDuration },
                        _stopping.Token).ConfigureAwait(false))
                    continue;

                var cancel = new CancellationTokenSource();
                lock (_running)
                    _running[job.JobId] = (cancel, Task.Run(() => RunAsync(job.JobId, Read(job), cancel)));
            }
        }

        private async Task RunAsync(string jobId, QueuedWorkflowRun run, CancellationTokenSource cancel)
        {
            var done = false;
            try
            {
                await _runner.RunAsync(run, cancel.Token).ConfigureAwait(false);
                done = true;
            }
            catch (Exception exception)
            {
                _queue._logger?.LogInformation(exception, "Workflow run {RunId} will be tried again.", run.RunId);
            }

            try
            {
                if (await _queue.ReadAsync(jobId, CancellationToken.None).ConfigureAwait(false) is { } record &&
                    record.Value.ClaimedBy == _holder)
                {
                    if (done || record.Value.State == Cancelled)
                    {
                        await _queue.Jobs.DeleteAsync(RecordId.Create(jobId)).ConfigureAwait(false);
                    }
                    else
                    {
                        // Given back, for this process or another to try after a pause.
                        await _queue.UpdateAsync(
                            record,
                            record.Value with
                            {
                                ClaimedBy = string.Empty, ClaimedUntil = DateTimeOffset.UnixEpoch,
                                DueAt = DateTimeOffset.UtcNow + _queue.PollInterval
                            },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception)
            {
                // The claim runs out and the job is taken again; a finished run is then found to be gone.
                _queue._logger?.LogWarning(exception, "Could not settle workflow job {JobId}.", jobId);
            }
            finally
            {
                lock (_running)
                    _running.Remove(jobId);
                cancel.Dispose();
            }
        }

        // Stops taking jobs, and waits for the running ones to end with the runtime that runs them.
        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
            Task[] running;
            lock (_running)
                running = _running.Values.Select(job => job.Task).ToArray();
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }
}

/// <summary>Registration for the HPD Base-backed workflow queue.</summary>
public static class HpdBaseWorkflowQueueExtensions
{
    /// <summary>
    /// Registers the HPD Base-backed workflow queue. It needs the workflow store collections, added with
    /// <c>AddHpdWorkflowStore</c>.
    /// </summary>
    public static IServiceCollection AddHpdBaseWorkflowQueue(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IWorkflowQueue, HpdBaseWorkflowQueue>();
        return services;
    }
}
