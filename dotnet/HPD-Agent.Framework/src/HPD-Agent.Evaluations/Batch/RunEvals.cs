// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.Middleware;
using HPD.Agent.Evaluations.Contexts;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.RedTeam;
using HPD.Agent.Evaluations.Storage;

namespace HPD.Agent.Evaluations.Batch;

/// <summary>
/// Options for RunEvals batch evaluation runs.
/// </summary>
public class RunEvalsOptions
{
    /// <summary>
    /// Optional base run config copied for each case/repeat. The copy is always
    /// forced to DisableEvaluators = true so live evaluators do not double-fire.
    /// </summary>
    public AgentRunConfig? BaseRunConfig { get; init; }

    /// <summary>The agent the evaluation runs; null runs the runtime's default agent.</summary>
    public string? AgentId { get; init; }

    /// <summary>Number of cases to run concurrently. Default: 1 (sequential).</summary>
    public int Concurrency { get; init; } = 1;

    /// <summary>
    /// Number of evaluators to run concurrently within each case. Default: 1 preserves
    /// deterministic sequential behavior; set higher to fan out independent judges.
    /// </summary>
    public int EvaluatorConcurrency { get; init; } = 1;

    /// <summary>Number of times to repeat each case. Default: 1.</summary>
    public int Repeat { get; init; } = 1;

    /// <summary>Judge LLM configuration for evaluator calls.</summary>
    public EvaluationJudgeRunConfig? JudgeConfig { get; init; }

    /// <summary>
    /// How often a run is tried again after an <see cref="RunOutcome.InfrastructureError"/>, such as a sandbox that did not start or a provider
    /// that is overloaded. Null: once.
    /// </summary>
    public ModelRetryConfig? TaskRetryPolicy { get; init; }

    /// <summary>
    /// The share of runs, from 0 to 1, that may end as <see cref="RunOutcome.InfrastructureError"/> before the gate fails
    /// (<see cref="EvaluationReport.ThrowIfFailed"/>). Default: 0, so a run that was not tested is never passed over.
    /// </summary>
    public double AllowedInfrastructureErrors { get; init; }

    /// <summary>
    /// How long the agent may work on a run, from when <see cref="RunEvalsOptions{TInput}.PrepareCase"/> is done. Null, the default: as long as
    /// it takes. A run that is not done by then is <see cref="RunOutcome.AgentFailed"/> once the model was called, and an
    /// <see cref="RunOutcome.InfrastructureError"/> before. The evaluators are not part of it: judges have a timeout of their own.
    /// </summary>
    public TimeSpan? CaseTimeout { get; init; }

    /// <summary>Keeps the runs and what the checks said of them. Each run is stored when it is done.</summary>
    public IEvaluationStore? Store { get; init; }

    /// <summary>
    /// The name of the batch. In a store there is one batch of a name: a new one takes the place of the last. Null: a new name.
    /// </summary>
    public string? Experiment { get; init; }

    /// <summary>
    /// Goes on with the batch of the same <see cref="Experiment"/> in the <see cref="Store"/>. Only runs are done that are not there, were not
    /// tested, or whose case has another version, input or checks now; the others are in the report as they were. Raise
    /// <see cref="EvalCase{TInput}.Version"/> when anything else of a case changes, such as its ground truth.
    /// </summary>
    public bool Continue { get; init; }

    /// <summary>Optional dataset registry used to register immutable dataset versions before execution.</summary>
    public IDatasetStore? DatasetStore { get; init; }

    /// <summary>
    /// When true and DatasetStore is set, RunEvals registers the dataset version before
    /// running cases. Existing identical versions are accepted; conflicting versions fail early.
    /// </summary>
    public bool RegisterDatasetVersion { get; init; } = true;

    /// <summary>
    /// Optional per-evaluator policy override for MustAlwaysPass / TrackTrend enforcement.
    /// If an evaluator is not present in this dictionary, the default applies:
    /// MustAlwaysPass for HpdDeterministicEvaluatorBase and TaskOracleEvaluator subclasses, except the ones that only
    /// measure (latency, autonomy); TrackTrend for all others. It covers the evaluators of cases and of their
    /// environments too.
    /// </summary>
    public IDictionary<IEvaluator, EvalPolicy>? EvaluatorPolicies { get; init; }
}

/// <summary>Typed options for RunEvals.</summary>
public sealed class RunEvalsOptions<TInput> : RunEvalsOptions
    where TInput : notnull
{
    /// <summary>
    /// Converts a structured dataset input into the user message sent to the agent.
    /// Required when <typeparamref name="TInput"/> is not <see cref="string"/>.
    /// </summary>
    public Func<TInput, string>? InputFormatter { get; init; }

    /// <summary>
    /// Makes the environment a run of a case happens in, before the agent starts: each repeat and each retry gets a fresh
    /// one, so runs side by side never share state. What it throws is an <see cref="EvalEnvironmentException"/>, not the
    /// agent's failure. The environment is cleaned up after the evaluators ran.
    /// </summary>
    public Func<EvalCase<TInput>, CancellationToken, Task<EvalEnvironment>>? PrepareCase { get; init; }

    /// <summary>
    /// Called after each run, also one that was not tested, with its case and what became of it. What it throws is the run's
    /// <see cref="CaseRun.CallbackProblem"/> and ends nothing.
    /// </summary>
    public Action<EvalCase<TInput>, CaseRun>? OnCaseComplete { get; init; }

    /// <summary>Options used when auto-registering the dataset version.</summary>
    public DatasetRegistrationOptions<TInput>? DatasetRegistrationOptions { get; init; }
}

/// <summary>
/// Batch evaluation runner: runs an agent against a dataset of test cases,
/// applying evaluators to each response and aggregating results into an EvaluationReport.
///
/// DisableEvaluators is automatically set on internal AgentRunConfigs to prevent
/// live evaluation middleware from double-firing during batch runs.
/// </summary>
public static class RunEvals
{
    /// <summary>
    /// Execute a batch evaluation run.
    /// </summary>
    public static Task<EvaluationReport> ExecuteAsync<TInput>(
        HPD.Agent.AgentRuntime runtime,
        Dataset<TInput> dataset,
        IReadOnlyList<IEvaluator>? evaluators = null,
        RunEvalsOptions<TInput>? options = null,
        CancellationToken ct = default)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return ExecuteCoreAsync(runtime, dataset, evaluators ?? [], options ?? new(), "eval", ct);
    }

    /// <summary>
    /// Execute a batch evaluation run in which every case brings its own agent
    /// (<see cref="RunEvalsOptions{TInput}.PrepareCase"/> and <see cref="EvalEnvironment.Runtime"/>).
    /// </summary>
    public static Task<EvaluationReport> ExecuteAsync<TInput>(
        Dataset<TInput> dataset,
        RunEvalsOptions<TInput> options,
        IReadOnlyList<IEvaluator>? evaluators = null,
        CancellationToken ct = default)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PrepareCase is null)
            throw new ArgumentException($"Without an agent, {nameof(options.PrepareCase)} must make one for each case.", nameof(options));
        return ExecuteCoreAsync(null, dataset, evaluators ?? [], options, "eval", ct);
    }

    /// <param name="namePrefix">What the name begins with when the options have none.</param>
    internal static Task<EvaluationReport> ExecuteAsync<TInput>(
        HPD.Agent.AgentRuntime runtime, Dataset<TInput> dataset, RunEvalsOptions<TInput> options, string namePrefix, CancellationToken ct)
        where TInput : notnull => ExecuteCoreAsync(runtime, dataset, [], options, namePrefix, ct);

    private static async Task<EvaluationReport> ExecuteCoreAsync<TInput>(
        HPD.Agent.AgentRuntime? runtime,
        Dataset<TInput> dataset,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<TInput> options,
        string namePrefix,
        CancellationToken ct)
        where TInput : notnull
    {
        if (options.AllowedInfrastructureErrors is not (>= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(options.AllowedInfrastructureErrors)} is a share from 0 to 1.");

        if (options.CaseTimeout is { } limit && limit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(options.CaseTimeout)} has to be longer than nothing.");

        if (options.Continue && (options.Store is null || string.IsNullOrWhiteSpace(options.Experiment)))
            throw new ArgumentException($"{nameof(options.Continue)} needs the {nameof(options.Store)} and the {nameof(options.Experiment)} of the batch to go on with.", nameof(options));

        // An unknown agent id fails here, before any case runs.
        var agentId = runtime is null ? null : (await runtime.GetAgentAsync(options.AgentId, ct).ConfigureAwait(false)).AgentId;

        if (options.RegisterDatasetVersion &&
            options.DatasetStore is not null &&
            !string.IsNullOrWhiteSpace(dataset.DatasetId) &&
            !string.IsNullOrWhiteSpace(dataset.Version))
        {
            await options.DatasetStore.RegisterDatasetVersionAsync(
                dataset,
                options.DatasetRegistrationOptions,
                ct).ConfigureAwait(false);
        }

        var allEvaluators = dataset.Evaluators.Concat(evaluators).ToList();
        var caseInputs = dataset.Cases
            .Select(evalCase => FormatInput(evalCase.Input, options.InputFormatter))
            .ToArray();
        foreach (var evalCase in dataset.Cases)
            if (TwiceNamed(CaseEvaluators(allEvaluators, evalCase, environment: null, options)) is { } twice)
                throw new ArgumentException($"Case '{evalCase.Name ?? evalCase.CaseId}' has two checks named '{twice}'. Tell them apart with As.", nameof(evaluators));

        var repeats = Math.Max(1, options.Repeat);
        var ids = dataset.Cases.Select(static (evalCase, index) => evalCase.CaseId ?? evalCase.Name ?? $"case-{index}").ToArray();
        if (options.Store is not null && ids.GroupBy(static id => id, StringComparer.Ordinal).FirstOrDefault(static id => id.Count() > 1) is { } twiceStored)
            throw new ArgumentException($"Two cases are '{twiceStored.Key}', and a store keeps one run of a case. Give each a {nameof(EvalCase<TInput>.CaseId)} of its own.", nameof(dataset));

        // Two batches can start in one second.
        var experiment = string.IsNullOrWhiteSpace(options.Experiment)
            ? $"{namePrefix}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}" : options.Experiment;
        var before = await ReadBeforeAsync(options, experiment, ct).ConfigureAwait(false);

        var runs = new CaseRun[dataset.Cases.Count * repeats];
        var semaphore = new SemaphoreSlim(Math.Max(1, options.Concurrency));
        var tasks = new List<Task>();

        for (int caseIdx = 0; caseIdx < dataset.Cases.Count; caseIdx++)
        {
            var evalCase = dataset.Cases[caseIdx];
            var caseInput = caseInputs[caseIdx];
            var caseId = ids[caseIdx];
            var planned = CaseEvaluators(allEvaluators, evalCase, environment: null, options);
            string[] plannedChecks = [.. planned.SelectMany(static source => source.Names).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

            for (int repeatIdx = 0; repeatIdx < repeats; repeatIdx++)
            {
                var repeat = repeatIdx + 1;
                var place = caseIdx * repeats + repeatIdx;
                if (before.GetValueOrDefault((caseId, repeat)) is { } kept && IsStillGood(kept))
                {
                    runs[place] = kept.Run with { Checks = [.. kept.Run.Checks.Select(check => FromNow(check, planned))] };
                    continue;
                }

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var run = await RunSingleCaseAsync(
                            new CaseScope(experiment, caseId, repeat), runtime, evalCase, caseInput, allEvaluators, options, ct).ConfigureAwait(false);
                        if (options.Store is { } store)
                            run = await StoreAsync(store, new EvaluationRunRecord
                            {
                                Experiment = experiment,
                                Run = run,
                                Input = caseInput,
                                DatasetId = dataset.DatasetId,
                                DatasetVersion = dataset.Version,
                                CaseVersion = evalCase.Version,
                                PlannedChecks = plannedChecks,
                                RedTeam = RedTeamAttack.Of(evalCase.Metadata),
                                CreatedAt = DateTimeOffset.UtcNow,
                            }, ct).ConfigureAwait(false);

                        // The run is over and was paid for: what the application does with it cannot take it back.
                        try { options.OnCaseComplete?.Invoke(evalCase, run); }
                        catch (Exception ex) when (!ct.IsCancellationRequested) { run = run with { CallbackProblem = ex.Message }; }
                        runs[place] = run;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, ct));
            }

            bool IsStillGood(EvaluationRunRecord run) =>
                run.Run.Counts && run.CaseVersion == evalCase.Version && run.Input == caseInput && run.PlannedChecks.SequenceEqual(plannedChecks) &&
                // A case that is prepared can have an agent of its own.
                (options.PrepareCase is not null || run.Run.AgentId is null || run.Run.AgentId == agentId);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var report = new EvaluationReport(experiment, runs)
        {
            AllowedInfrastructureErrors = options.AllowedInfrastructureErrors,
        };
        report.Analyses = dataset.ReportEvaluators.SelectMany(re => re.Evaluate(report)).ToList();
        return report;
    }

    /// <summary>The runs to go on from. A batch that does not go on takes the place of the last one of its name, which must not be mixed with it.</summary>
    private static async Task<Dictionary<(string CaseId, int Repeat), EvaluationRunRecord>> ReadBeforeAsync(RunEvalsOptions options, string experiment, CancellationToken ct)
    {
        var before = new Dictionary<(string, int), EvaluationRunRecord>();
        if (options.Store is not { } store)
            return before;
        if (options.Continue)
        {
            await foreach (var run in store.GetRunsAsync(new() { Experiment = experiment }, ct).ConfigureAwait(false))
                before[(run.Run.CaseId, run.Run.Repeat)] = run;
        }
        else if (!string.IsNullOrWhiteSpace(options.Experiment))
        {
            await store.DeleteRunsAsync(new() { Experiment = experiment }, ct).ConfigureAwait(false);
            await store.DeleteChecksAsync(new() { Experiment = experiment }, ct).ConfigureAwait(false);
        }

        return before;
    }

    /// <summary>A stored check, as the evaluator and the policy it has now would say it.</summary>
    private static CheckResult FromNow(CheckResult check, IReadOnlyList<CheckSource> planned) =>
        planned.FirstOrDefault(source => source.Names.Contains(check.CheckId, StringComparer.Ordinal)) is { } source
            ? check with { From = source, Policy = source.Policy } : check;

    /// <summary>Stores a run and its checks. The run is last, as it says that they are all there.</summary>
    private static async Task<CaseRun> StoreAsync(IEvaluationStore store, EvaluationRunRecord record, CancellationToken ct)
    {
        try
        {
            await store.DeleteChecksAsync(new() { Experiment = record.Experiment, CaseId = record.Run.CaseId, Repeat = record.Run.Repeat }, ct).ConfigureAwait(false);
            // A run that was not tested says nothing of the checks it was to have.
            if (record.Run.Counts)
                await store.WriteChecksAsync(EvaluationCheckRecord.Of(record), ct).ConfigureAwait(false);
            await store.WriteRunAsync(record, ct).ConfigureAwait(false);
            return record.Run;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && record.Run.Outcome == RunOutcome.Judged)
        {
            return record.Run with { Outcome = RunOutcome.InfrastructureError, Problem = new(RunProblemCodes.ResultNotStored, ex.Message) };
        }
        // It failed already, and why it did matters more.
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return record.Run;
        }
    }

    /// <summary>What is known of a run while it goes on.</summary>
    private sealed class CaseScope(string experiment, string caseId, int repeat)
    {
        public string Experiment => experiment;
        public string CaseId => caseId;
        public int Repeat => repeat;
        public string? AgentName { get; set; }
        public int Attempts { get; set; }
        public string? AgentId { get; set; }

        /// <summary>The environment the current attempt runs in.</summary>
        public EvalEnvironment? Environment { get; set; }

        /// <summary>The first thing that went wrong with a cleanup, which never replaces the run's own outcome.</summary>
        public string? CleanupProblem { get; private set; }

        public async Task CloseAsync()
        {
            var environment = Environment;
            Environment = null;
            if (environment is null) return;
            try { await environment.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { CleanupProblem ??= ex.Message; }
        }

        public CaseRun End(RunOutcome outcome, RunProblem? problem, IReadOnlyList<CheckResult> checks, TurnEvaluationContext? turn = null) => new()
        {
            CaseId = caseId,
            Repeat = repeat,
            Attempts = Attempts,
            AgentId = AgentId,
            AgentName = AgentName,
            Outcome = outcome,
            Problem = problem,
            Checks = checks,
            Turn = turn,
        };
    }

    private static async Task<CaseRun> RunSingleCaseAsync<TInput>(
        CaseScope scope,
        HPD.Agent.AgentRuntime? runtime,
        EvalCase<TInput> evalCase,
        string caseInput,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<TInput> options,
        CancellationToken ct)
        where TInput : notnull
    {
        try
        {
            var run = await RunCaseInScopeAsync(
                scope, runtime, evalCase, caseInput, evaluators, options, ct).ConfigureAwait(false);
            await scope.CloseAsync().ConfigureAwait(false);
            return run with { CleanupProblem = scope.CleanupProblem };
        }
        // Whatever else goes wrong ends this run and not the batch.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return scope.End(RunOutcome.InfrastructureError, new(RunProblemCodes.ResultNotStored, ex.Message), []);
        }
        finally
        {
            await scope.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<EvalEnvironment> PrepareAsync<TInput>(
        Func<EvalCase<TInput>, CancellationToken, Task<EvalEnvironment>> prepare,
        EvalCase<TInput> evalCase,
        CancellationToken ct)
        where TInput : notnull
    {
        try
        {
            return await prepare(evalCase, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not EvalEnvironmentException && !ct.IsCancellationRequested)
        {
            throw new EvalEnvironmentException($"The case's environment could not be made ready: {ex.Message}", ex);
        }
    }

    private static async Task<CaseRun> RunCaseInScopeAsync<TInput>(
        CaseScope scope,
        HPD.Agent.AgentRuntime? runtime,
        EvalCase<TInput> evalCase,
        string caseInput,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<TInput> options,
        CancellationToken ct)
        where TInput : notnull
    {
        var taskStart = DateTimeOffset.UtcNow;

        TurnEvaluationContext turnCtx;
        HPD.Agent.Agent evaluated = null!;
        AgentRunConfig? runConfig = null;
        try
        {
            turnCtx = await ExecuteWithRetryAsync(
                async () =>
                {
                    scope.Attempts++;
                    // A retry starts from a fresh environment: the attempt before may have changed the last one.
                    await scope.CloseAsync().ConfigureAwait(false);
                    if (options.PrepareCase is not null)
                    {
                        scope.Environment = await PrepareAsync(options.PrepareCase, evalCase, ct).ConfigureAwait(false);
                        if (TwiceNamed(CaseEvaluators(evaluators, evalCase, scope.Environment, options)) is { } twice)
                            throw new AgentRunConfigurationException("check_named_twice", "evaluators", $"There are two checks named '{twice}'. Tell them apart with As.");
                        taskStart = DateTimeOffset.UtcNow;
                    }

                    var capture = new BatchEvalCaptureMiddleware();
                    return await WithinAsync(options.CaseTimeout, () => capture.ModelWasCalled, async inTime =>
                    {
                        var own = scope.Environment?.Runtime ?? runtime
                            ?? throw new AgentRunConfigurationException("agent_missing", "agent", "The case's environment has no agent, and the batch was started without one.");
                        // A wrong id is the mistake of who set the case up. An agent that runs can throw the same exception.
                        try { evaluated = await own.GetAgentAsync(scope.Environment?.AgentId ?? options.AgentId, inTime).ConfigureAwait(false); }
                        catch (KeyNotFoundException ex) { throw new AgentRunConfigurationException("agent_unknown", "agentId", ex.Message); }
                        scope.AgentId = evaluated.AgentId;
                        scope.AgentName = evaluated.Config?.Name ?? evaluated.AgentId;

                        // DisableEvaluators prevents live double-firing.
                        runConfig = CloneRunConfig(evaluated, options.BaseRunConfig);
                        runConfig.SuppressEvaluation(EvaluationSuppressionReason.BatchExecution);
                        if (evalCase.GroundTruth is not null)
                            runConfig.Ensure().ExecutionState.GroundTruth = evalCase.GroundTruth;
                        return await RunAgentAndCaptureAsync(own, evaluated.AgentId, scope.Environment?.Input ?? caseInput, runConfig, capture, inTime).ConfigureAwait(false);
                    }, ct).ConfigureAwait(false);
                },
                options.TaskRetryPolicy ?? new ModelRetryConfig { MaxRetries = 1 },
                // Another agent's environment would show the folders as the run before left them.
                hasOwnAgent: () => scope.Environment?.Runtime is not null,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Nothing judged it, so its checks passed nothing.
            var (outcome, problem) = RunProblem.From(ex);
            return scope.End(outcome, problem,
                [.. CaseEvaluators(evaluators, evalCase, scope.Environment, options).SelectMany(CheckResult.NotRun).DistinctBy(static check => check.CheckId)]);
        }

        var taskDuration = DateTimeOffset.UtcNow - taskStart;
        turnCtx = NormalizeBatchContext(
            turnCtx,
            scope,
            caseInput,
            evalCase.GroundTruth,
            runConfig!,
            taskDuration);
        var agentResponse = turnCtx.FinalResponse;

        // Build messages for evaluators from the actual evaluated turn.
        var messages = turnCtx.ConversationHistory
            .Concat([new ChatMessage(ChatRole.User, turnCtx.UserInput)])
            .ToList();

        // Build additional context
        var additionalContext = EvaluationExecutionHelpers.ContextOf(turnCtx, turnCtx.ConversationHistory);
        var groundTruth = turnCtx.GroundTruth ?? evalCase.GroundTruth;
        if (groundTruth is not null)
            additionalContext.Add(new GroundTruthContext(groundTruth));

        var caseEvaluators = CaseEvaluators(evaluators, evalCase, scope.Environment, options);

        var checks = new IReadOnlyList<CheckResult>[caseEvaluators.Count];
        var evaluatorConcurrency = Math.Max(1, options.EvaluatorConcurrency);
        using var evaluatorSemaphore = new SemaphoreSlim(evaluatorConcurrency);

        var evaluatorTasks = caseEvaluators.Select((source, index) => Task.Run(async () =>
        {
            await evaluatorSemaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var output = await RunEvaluatorAsync(
                    evaluated,
                    source,
                    messages,
                    agentResponse,
                    additionalContext,
                    runConfig!,
                    options,
                    ct).ConfigureAwait(false);

                checks[index] = CheckResult.Of(source, output.Result, output.JudgeCalls);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                checks[index] = CheckResult.Of(source, ex);
            }
            finally
            {
                evaluatorSemaphore.Release();
            }
        }, ct)).ToList();

        await Task.WhenAll(evaluatorTasks).ConfigureAwait(false);

        return scope.End(RunOutcome.Judged, problem: null, [.. checks.SelectMany(static check => check)], turnCtx);
    }

    /// <summary>Gives up on <paramref name="work"/> after <paramref name="limit"/>, also when it does not stop on being told to.</summary>
    private static async Task<T> WithinAsync<T>(TimeSpan? limit, Func<bool> modelWasCalled, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (limit is not { } longest)
            return await work(ct).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(longest);
        patience.CancelAfter(longest + TimeSpan.FromSeconds(5));
        try
        {
            var done = await Task.Run(() => work(timeout.Token), ct).WaitAsync(patience.Token).ConfigureAwait(false);
            // An agent that was told to stop can end its turn without an error, and what it has then is no answer.
            timeout.Token.ThrowIfCancellationRequested();
            return done;
        }
        catch (Exception) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new CaseTimeoutException(longest, modelWasCalled());
        }
    }

    private static async Task<TurnEvaluationContext> RunAgentAndCaptureAsync(
        HPD.Agent.AgentRuntime agent,
        string agentId,
        string input,
        AgentRunConfig runConfig,
        BatchEvalCaptureMiddleware capture,
        CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString();

        runConfig.Ensure().ExecutionState.CaptureRequestId = requestId;
        runConfig.RuntimeMiddleware = PrependRuntimeMiddleware(runConfig.RuntimeMiddleware, capture);

        using var subscription = agent.Subscribe<HPD.Agent.AgentEvent>(capture.HandleAsync);

        await agent.RunAsync(new HPD.Agent.UserMessagesInputEvent
        {
            Messages = [
                new ChatMessage(ChatRole.User, input)
            ],
            AgentId = agentId,
            RunConfig = runConfig,
        }, ct).ConfigureAwait(false);

        return await capture.Captured.WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
    }

    private static IReadOnlyList<IAgentMiddleware> PrependRuntimeMiddleware(
        IReadOnlyList<IAgentMiddleware>? existing,
        IAgentMiddleware middleware)
    {
        if (existing is not { Count: > 0 })
            return [middleware];

        var merged = new List<IAgentMiddleware>(existing.Count + 1);
        merged.Add(middleware);
        merged.AddRange(existing);
        return merged;
    }

    private static async Task<EvaluatorRunOutput> RunEvaluatorAsync(
        HPD.Agent.Agent agent,
        CheckSource source,
        IReadOnlyList<ChatMessage> messages,
        ChatResponse agentResponse,
        IReadOnlyList<EvaluationContext> additionalContext,
        AgentRunConfig runConfig,
        RunEvalsOptions options,
        CancellationToken ct)
    {
        var evaluator = source.Evaluator;
        var evaluatorName = EvaluationExecutionHelpers.NameOf(evaluator);
        using var traceScope = EvalTraceContext.Activate(evaluatorName);

        var effectiveJudge = options.JudgeConfig ?? new EvaluationJudgeRunConfig();
        var chatConfig = EvaluationExecutionHelpers.NeedsJudge(evaluator)
            ? EvaluationExecutionHelpers.BuildChatConfiguration(
                effectiveJudge,
                agent.CreateSpecializedChatClient(
                    runConfig,
                    effectiveJudge.Chat,
                    effectiveJudge.Inheritance))
            : null;

        var result = await evaluator.EvaluateAsync(
            messages, agentResponse, chatConfig, additionalContext, ct)
            .ConfigureAwait(false);
        return new EvaluatorRunOutput(result, traceScope.Snapshot());
    }

    private sealed record EvaluatorRunOutput(
        EvaluationResult Result,
        IReadOnlyList<JudgeCallRecord> JudgeCalls);

    private static TurnEvaluationContext NormalizeBatchContext(
        TurnEvaluationContext source,
        CaseScope scope,
        string userInput,
        string? groundTruth,
        AgentRunConfig runConfig,
        TimeSpan taskDuration)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new TurnEvaluationContext
        {
            AgentId = string.IsNullOrEmpty(source.AgentId) ? scope.AgentId ?? string.Empty : source.AgentId,
            AgentName = string.IsNullOrWhiteSpace(source.AgentName) ? scope.AgentName ?? string.Empty : source.AgentName,
            SessionId = source.SessionId,
            ThreadId = source.ThreadId,
            MessageTurnId = source.MessageTurnId,
            Experiment = scope.Experiment,
            CaseId = scope.CaseId,
            Repeat = scope.Repeat,
            UserInput = string.IsNullOrEmpty(source.UserInput) ? userInput : source.UserInput,
            UserInputMessages = source.UserInputMessages,
            RuntimeContextMessages = source.RuntimeContextMessages,
            TriggerSource = source.TriggerSource,
            ConversationHistory = source.ConversationHistory,
            EvaluationMessages = source.EvaluationMessages,
            OutputText = source.OutputText,
            FinalResponse = source.FinalResponse,
            ReasoningText = source.ReasoningText,
            ToolCalls = source.ToolCalls,
            Trace = source.Trace,
            TurnUsage = source.TurnUsage,
            IterationUsage = source.IterationUsage,
            IterationCount = source.IterationCount,
            Duration = source.Duration == TimeSpan.Zero ? taskDuration : source.Duration,
            ModelId = source.ModelId ?? runConfig.Clients.Chat?.ModelName ?? source.FinalResponse?.ModelId,
            ResponseModelId = source.ResponseModelId ?? source.FinalResponse?.ModelId,
            ProviderKey = source.ProviderKey ?? runConfig.Clients.Chat?.Provider?.Key,
            Attributes = source.Attributes,
            Metrics = source.Metrics,
            StopKind = source.StopKind,
            GroundTruth = source.GroundTruth ?? groundTruth,
            ExperimentContext = source.ExperimentContext ?? runConfig.Context?.Properties,
        };
    }

    /// <summary>A name that two checks of one run have, so that one would write over the other; null when there is none.</summary>
    private static string? TwiceNamed(IEnumerable<CheckSource> evaluators) => evaluators
        .SelectMany(static check => check.Evaluator.EvaluationMetricNames).GroupBy(static name => name, StringComparer.Ordinal)
        .FirstOrDefault(static name => name.Count() > 1)?.Key;

    private static List<CheckSource> CaseEvaluators<TInput>(
        IReadOnlyList<IEvaluator> batchEvaluators, EvalCase<TInput> evalCase, EvalEnvironment? environment, RunEvalsOptions options)
        where TInput : notnull
    {
        return
        [
            .. batchEvaluators.Select(evaluator => From(evaluator, evaluator)),
            .. (evalCase.Evaluators ?? []).Select(evaluator => From(evaluator, evaluator)),
            .. (environment?.Evaluators ?? []).Select(evaluator => From(evaluator, evalCase)),
        ];

        CheckSource From(IEvaluator evaluator, object origin) => new(evaluator, origin, ResolvePolicy(evaluator, options));
    }

    private static EvalPolicy ResolvePolicy(IEvaluator evaluator, RunEvalsOptions options)
    {
        if (options.EvaluatorPolicies is not null &&
            options.EvaluatorPolicies.TryGetValue(evaluator, out var explicitPolicy))
            return explicitPolicy;

        return EvaluatorCatalog.GetDefaultPolicy(evaluator);
    }

    private static string FormatInput<TInput>(
        TInput input,
        Func<TInput, string>? formatter)
        where TInput : notnull
    {
        if (input is string text)
            return text;

        if (formatter is not null)
        {
            var formatted = formatter(input);
            if (formatted is not null)
                return formatted;
        }

        throw new InvalidOperationException(
            $"Dataset input type '{typeof(TInput).FullName}' cannot be sent as a user message. " +
            $"Set {nameof(RunEvalsOptions<TInput>)}.{nameof(RunEvalsOptions<TInput>.InputFormatter)} " +
            "to convert structured inputs to text.");
    }

    private static async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> action,
        ModelRetryConfig retryPolicy,
        Func<bool> hasOwnAgent,
        CancellationToken ct)
    {
        var losses = 0;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < retryPolicy.MaxRetries && RunProblem.From(ex).Outcome switch
            {
                RunOutcome.InfrastructureError => true,
                RunOutcome.EnvironmentLost => losses++ == 0 && hasOwnAgent(),
                _ => false,
            })
            {
                var delay = GetRetryDelay(retryPolicy, attempt + 1);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan GetRetryDelay(ModelRetryConfig policy, int attempt)
    {
        var delayMs = policy.RetryDelay.TotalMilliseconds *
                      Math.Pow(policy.BackoffMultiplier, Math.Max(0, attempt - 1));
        var capped = Math.Min(delayMs, policy.MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(capped);
    }

    private static AgentRunConfig CloneRunConfig(HPD.Agent.Agent agent, AgentRunConfig? source) =>
        agent.CaptureRunConfig(source);
}
