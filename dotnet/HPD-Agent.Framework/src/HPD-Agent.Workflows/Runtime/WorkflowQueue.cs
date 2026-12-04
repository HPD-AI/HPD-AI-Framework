using System.Security.Cryptography;
using System.Text;

namespace HPD.Agent.Workflows;

/// <summary>When and how to run a queued workflow.</summary>
public sealed record WorkflowQueueOptions
{
    /// <summary>The session to run in; without one a session is created when the run is queued.</summary>
    public string? SessionId { get; init; }

    /// <summary>The earliest time to run; without one, as soon as possible.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>
    /// Queuing the same request with the same key again returns the first run; a different request with it is refused.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Run configs for all nodes or for single nodes. They are saved with the run, so nothing in them may exist only
    /// in code.
    /// </summary>
    public IReadOnlyList<WorkflowRunConfig>? RunConfigs { get; init; }
}

/// <summary>What identifies a queued run, known before it runs.</summary>
public sealed record WorkflowTicket(string RunId, string SessionId, string RootThreadId);

/// <summary>A run waiting in a queue.</summary>
public sealed record QueuedWorkflowRun
{
    public required string RunId { get; init; }

    public required string WorkflowId { get; init; }

    public required string SessionId { get; init; }

    public required string RootThreadId { get; init; }

    public DateTimeOffset? DueAt { get; init; }

    public string? IdempotencyKey { get; init; }

    /// <summary>Tells whether two requests with one idempotency key ask for the same thing.</summary>
    public string RequestHash { get; init; } = string.Empty;

    public WorkflowTicket Ticket => new(RunId, SessionId, RootThreadId);

    internal static string Hash(
        string workflowId,
        string input,
        string? sessionId,
        DateTimeOffset? dueAt,
        string? runConfigs) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            '\0', workflowId, input, sessionId, dueAt?.ToUniversalTime().ToString("O"), runConfigs))));
}

/// <summary>An idempotency key was used for a different request.</summary>
public sealed class WorkflowIdempotencyConflictException(string key)
    : InvalidOperationException($"The idempotency key '{key}' was used for a different request.")
{
    public string IdempotencyKey { get; } = key;
}

/// <summary>Runs a job a queue claimed. The runtime supplies it.</summary>
public interface IWorkflowJobRunner
{
    /// <summary>
    /// Runs the job. Returning means the job is done, however the workflow ended. Throwing means it has to be tried
    /// again later.
    /// </summary>
    /// <param name="cancellationToken">Cancelled when the job itself is cancelled.</param>
    Task RunAsync(QueuedWorkflowRun run, CancellationToken cancellationToken);
}

/// <summary>
/// Holds runs until they are due and gives each to one worker. A queue several processes share lets only one of them
/// claim a job, and gives the job of a process that died to another.
/// </summary>
public interface IWorkflowQueue
{
    /// <summary>Whether queued jobs survive a process restart.</summary>
    StorePersistenceCapability PersistenceCapability => StorePersistenceCapability.Ephemeral;

    /// <summary>The ticket already given for a key, or null when the key is new.</summary>
    /// <exception cref="WorkflowIdempotencyConflictException">The key was used for a different request.</exception>
    Task<WorkflowTicket?> FindAsync(string idempotencyKey, string requestHash, CancellationToken cancellationToken = default);

    /// <summary>Adds a job. When its key already has one, returns that job's ticket and adds nothing.</summary>
    Task<WorkflowTicket> EnqueueAsync(QueuedWorkflowRun run, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a job, waiting or running; a running one has its token cancelled. False when the queue has no such job.
    /// </summary>
    Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>Starts giving due jobs to <paramref name="runner"/>. Disposing stops taking jobs.</summary>
    Task<IAsyncDisposable> StartAsync(IWorkflowJobRunner runner, CancellationToken cancellationToken = default);
}

/// <summary>A queue in memory. Its jobs are lost when the process stops.</summary>
public sealed class InMemoryWorkflowQueue(TimeProvider? time = null) : IWorkflowQueue
{
    private sealed class Job(QueuedWorkflowRun run, DateTimeOffset due)
    {
        public QueuedWorkflowRun Run { get; } = run;
        public DateTimeOffset Due { get; set; } = due;
        public CancellationTokenSource? Running { get; set; }
        public bool Cancelled { get; set; }
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Hash, WorkflowTicket Ticket)> _keys = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0);
    private readonly object _gate = new();

    /// <summary>How long a job that could not run waits before it is tried again.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    public Task<WorkflowTicket?> FindAsync(
        string idempotencyKey,
        string requestHash,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(Existing(idempotencyKey, requestHash));
    }

    public Task<WorkflowTicket> EnqueueAsync(QueuedWorkflowRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
        {
            if (run.IdempotencyKey is { } key)
            {
                if (Existing(key, run.RequestHash) is { } existing)
                    return Task.FromResult(existing);
                _keys[key] = (run.RequestHash, run.Ticket);
            }

            _jobs.Add(run.RunId, new Job(run, run.DueAt ?? _time.GetUtcNow()));
        }

        _changed.Release();
        return Task.FromResult(run.Ticket);
    }

    public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? running;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(runId, out var job))
                return Task.FromResult(false);
            job.Cancelled = true;
            running = job.Running;
            if (running is null)
                _jobs.Remove(runId);
        }

        running?.Cancel();
        return Task.FromResult(true);
    }

    public Task<IAsyncDisposable> StartAsync(
        IWorkflowJobRunner runner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        return Task.FromResult<IAsyncDisposable>(new Worker(this, runner));
    }

    private WorkflowTicket? Existing(string key, string hash) =>
        !_keys.TryGetValue(key, out var used)
            ? null
            : used.Hash == hash ? used.Ticket : throw new WorkflowIdempotencyConflictException(key);

    private sealed class Worker : IAsyncDisposable
    {
        private readonly InMemoryWorkflowQueue _queue;
        private readonly IWorkflowJobRunner _runner;
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _loop;

        public Worker(InMemoryWorkflowQueue queue, IWorkflowJobRunner runner)
        {
            (_queue, _runner) = (queue, runner);
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_stopping.IsCancellationRequested)
            {
                var due = new List<(Job Job, CancellationTokenSource Cancel)>();
                TimeSpan? wait = null;
                lock (_queue._gate)
                {
                    var now = _queue._time.GetUtcNow();
                    foreach (var job in _queue._jobs.Values.Where(job => job.Running is null))
                    {
                        if (job.Due <= now)
                        {
                            job.Running = new CancellationTokenSource();
                            due.Add((job, job.Running));
                        }
                        else if (wait is null || job.Due - now < wait)
                        {
                            wait = job.Due - now;
                        }
                    }
                }

                foreach (var (job, cancel) in due)
                    _ = Task.Run(() => RunAsync(job, cancel));

                // A timer cannot wait for more than about 49 days; waking early only looks again.
                var longest = TimeSpan.FromHours(1);
                try
                {
                    await _queue._changed.WaitAsync(
                            wait is { } next && next < longest ? next : longest, _stopping.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        private async Task RunAsync(Job job, CancellationTokenSource cancel)
        {
            var done = false;
            try
            {
                await _runner.RunAsync(job.Run, cancel.Token).ConfigureAwait(false);
                done = true;
            }
            catch (Exception)
            {
                // The runner reports why; the job stays unless it was cancelled.
            }

            lock (_queue._gate)
            {
                job.Running = null;
                if (done || job.Cancelled)
                    _queue._jobs.Remove(job.Run.RunId);
                else
                    job.Due = _queue._time.GetUtcNow() + _queue.RetryDelay;
            }

            cancel.Dispose();
            _queue._changed.Release();
        }

        // Stops taking jobs. Running ones end with the runtime that runs them.
        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
        }
    }
}
