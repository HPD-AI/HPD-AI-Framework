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

    /// <summary>Whether to write results to the agent's registered IScoreStore. Default: false.</summary>
    public bool PersistResults { get; init; } = false;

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

    /// <summary>Store used when PersistResults is true.</summary>
    public IScoreStore? ScoreStore { get; init; }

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
        string? experimentName = null,
        CancellationToken ct = default)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return ExecuteCoreAsync(runtime, dataset, evaluators ?? [], options ?? new(), experimentName, ct);
    }

    /// <summary>
    /// Execute a batch evaluation run in which every case brings its own agent
    /// (<see cref="RunEvalsOptions{TInput}.PrepareCase"/> and <see cref="EvalEnvironment.Runtime"/>).
    /// </summary>
    public static Task<EvaluationReport> ExecuteAsync<TInput>(
        Dataset<TInput> dataset,
        RunEvalsOptions<TInput> options,
        IReadOnlyList<IEvaluator>? evaluators = null,
        string? experimentName = null,
        CancellationToken ct = default)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PrepareCase is null)
            throw new ArgumentException($"Without an agent, {nameof(options.PrepareCase)} must make one for each case.", nameof(options));
        return ExecuteCoreAsync(null, dataset, evaluators ?? [], options, experimentName, ct);
    }

    private static async Task<EvaluationReport> ExecuteCoreAsync<TInput>(
        HPD.Agent.AgentRuntime? runtime,
        Dataset<TInput> dataset,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<TInput> options,
        string? experimentName,
        CancellationToken ct)
        where TInput : notnull
    {
        if (options.AllowedInfrastructureErrors is not (>= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(options.AllowedInfrastructureErrors)} is a share from 0 to 1.");

        if (options.CaseTimeout is { } limit && limit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(options.CaseTimeout)} has to be longer than nothing.");

        // An unknown agent id fails here, before any case runs.
        if (runtime is not null) await runtime.GetAgentAsync(options.AgentId, ct).ConfigureAwait(false);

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
        var runs = new CaseRun[dataset.Cases.Count * repeats];
        var semaphore = new SemaphoreSlim(Math.Max(1, options.Concurrency));
        var tasks = new List<Task>();

        for (int caseIdx = 0; caseIdx < dataset.Cases.Count; caseIdx++)
        {
            var evalCase = dataset.Cases[caseIdx];
            var caseInput = caseInputs[caseIdx];
            var caseName = evalCase.Name ?? $"case-{caseIdx}";
            var caseId = evalCase.CaseId ?? caseName;

            for (int repeatIdx = 0; repeatIdx < repeats; repeatIdx++)
            {
                var localName = options.Repeat > 1 ? $"{caseName}[{repeatIdx}]" : caseName;
                var repeat = repeatIdx + 1;
                var place = caseIdx * repeats + repeatIdx;

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var run = await RunSingleCaseAsync(
                            new CaseScope(caseId, repeat), runtime, evalCase, caseInput, localName, caseName, allEvaluators,
                            dataset.DatasetId, dataset.Version, options, experimentName, ct).ConfigureAwait(false);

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
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var report = new EvaluationReport(experimentName ?? $"eval-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}", runs)
        {
            AllowedInfrastructureErrors = options.AllowedInfrastructureErrors,
        };
        report.Analyses = dataset.ReportEvaluators.SelectMany(re => re.Evaluate(report)).ToList();
        return report;
    }

    /// <summary>What is known of a run while it goes on.</summary>
    private sealed class CaseScope(string caseId, int repeat)
    {
        public int Repeat => repeat;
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
        string caseName,
        string scenarioName,
        IReadOnlyList<IEvaluator> evaluators,
        string? datasetId,
        string? datasetVersion,
        RunEvalsOptions<TInput> options,
        string? experimentName,
        CancellationToken ct)
        where TInput : notnull
    {
        try
        {
            var run = await RunCaseInScopeAsync(
                scope, runtime, evalCase, caseInput, caseName, scenarioName, evaluators,
                datasetId, datasetVersion, options, experimentName, ct).ConfigureAwait(false);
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
        string caseName,
        string scenarioName,
        IReadOnlyList<IEvaluator> evaluators,
        string? datasetId,
        string? datasetVersion,
        RunEvalsOptions<TInput> options,
        string? experimentName,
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
            typeof(HPD.Agent.Agent).Name,
            experimentName,
            caseName,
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

        var evalStart = DateTimeOffset.UtcNow;
        var caseEvaluators = CaseEvaluators(evaluators, evalCase, scope.Environment, options);

        var checks = new IReadOnlyList<CheckResult>[caseEvaluators.Count];
        var evaluatorResults = new EvaluationResult?[caseEvaluators.Count];
        var evaluatorJudgeCalls = new IReadOnlyList<JudgeCallRecord>?[caseEvaluators.Count];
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
                    turnCtx,
                    evalCase,
                    datasetId,
                    datasetVersion,
                    runConfig!,
                    options,
                    ct).ConfigureAwait(false);

                evaluatorResults[index] = output.Result;
                evaluatorJudgeCalls[index] = output.JudgeCalls;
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

        var evalDuration = DateTimeOffset.UtcNow - evalStart;
        var evalResults = evaluatorResults.Where(r => r is not null).Cast<EvaluationResult>().ToList();
        var judgeCalls = evaluatorJudgeCalls
            .Where(calls => calls is not null)
            .SelectMany(calls => calls!)
            .ToList();
        var run = scope.End(RunOutcome.Judged, problem: null, [.. checks.SelectMany(static check => check)], turnCtx);

        if (options.PersistResults && options.ScoreStore is not null)
        {
            try
            {
                await options.ScoreStore.WriteRunAsync(new EvaluationRunRecord
                {
                    Id = Guid.NewGuid().ToString(),
                    ExecutionName = experimentName ?? "eval",
                    ScenarioName = scenarioName,
                    IterationName = scope.Repeat.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    CreatedAt = DateTimeOffset.UtcNow,
                    Messages = messages,
                    ModelResponse = agentResponse,
                    EvaluationResult = MergeResults(evalResults),
                    JudgeCalls = judgeCalls,
                    Tags = BuildRunTags(datasetId, datasetVersion, evalCase),
                    Metadata = evalCase.Metadata is null
                        ? null
                        : new Dictionary<string, object>(evalCase.Metadata),
                    Source = EvaluationSource.Test,
                    AgentName = turnCtx.AgentName,
                    SessionId = turnCtx.SessionId,
                    ThreadId = turnCtx.ThreadId,
                    TurnIndex = turnCtx.TurnIndex,
                    ProviderKey = turnCtx.ProviderKey,
                    ModelId = turnCtx.ModelId,
                    ResponseModelId = turnCtx.ResponseModelId,
                    DatasetId = datasetId,
                    DatasetVersion = datasetVersion,
                    CaseId = evalCase.CaseId ?? evalCase.Name,
                    CaseVersion = evalCase.Version,
                    CaseValidFrom = evalCase.ValidFrom,
                    CaseValidTo = evalCase.ValidTo,
                    TaskDuration = taskDuration,
                    EvaluatorDuration = evalDuration,
                    TotalDuration = taskDuration + evalDuration,
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return run with { Outcome = RunOutcome.InfrastructureError, Problem = new(RunProblemCodes.ResultNotStored, ex.Message) };
            }
        }

        return run;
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

    private static IReadOnlyList<string> BuildRunTags<TInput>(
        string? datasetId,
        string? datasetVersion,
        EvalCase<TInput> evalCase)
        where TInput : notnull
    {
        var tags = new List<string>();

        if (!string.IsNullOrWhiteSpace(datasetId))
            tags.Add($"dataset:{datasetId}");
        if (!string.IsNullOrWhiteSpace(datasetVersion))
            tags.Add($"dataset-version:{datasetVersion}");
        if (!string.IsNullOrWhiteSpace(evalCase.CaseId))
            tags.Add($"case:{evalCase.CaseId}");
        if (!string.IsNullOrWhiteSpace(evalCase.Version))
            tags.Add($"case-version:{evalCase.Version}");

        return tags;
    }

    private static async Task<EvaluatorRunOutput> RunEvaluatorAsync<TInput>(
        HPD.Agent.Agent agent,
        CheckSource source,
        IReadOnlyList<ChatMessage> messages,
        ChatResponse agentResponse,
        IReadOnlyList<EvaluationContext> additionalContext,
        TurnEvaluationContext turnCtx,
        EvalCase<TInput> evalCase,
        string? datasetId,
        string? datasetVersion,
        AgentRunConfig runConfig,
        RunEvalsOptions options,
        CancellationToken ct)
        where TInput : notnull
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
        var judgeCalls = traceScope.Snapshot();

        if (options.PersistResults && options.ScoreStore is not null)
        {
            var (judgeModelId, judgeUsage, judgeDuration) =
                EvaluationExecutionHelpers.ExtractJudgeMetadata(result);
            await options.ScoreStore.WriteScoreAsync(new ScoreRecord
            {
                Id = Guid.NewGuid().ToString(),
                EvaluatorName = evaluatorName,
                EvaluatorVersion = EvaluationExecutionHelpers.ResolveEvaluatorVersion(evaluator),
                Result = result,
                Source = EvaluationSource.Test,
                SessionId = turnCtx.SessionId,
                ThreadId = turnCtx.ThreadId,
                TurnIndex = turnCtx.TurnIndex,
                AgentName = turnCtx.AgentName,
                ProviderKey = turnCtx.ProviderKey,
                ModelId = turnCtx.ModelId,
                ResponseModelId = turnCtx.ResponseModelId,
                DatasetId = datasetId,
                DatasetVersion = datasetVersion,
                CaseId = evalCase.CaseId ?? evalCase.Name,
                CaseVersion = evalCase.Version,
                CaseValidFrom = evalCase.ValidFrom,
                CaseValidTo = evalCase.ValidTo,
                RedTeamPluginId = TryGetMetadataString(evalCase.Metadata, RedTeamCaseExtensions.MetadataPluginId),
                RedTeamStrategyId = TryGetMetadataString(evalCase.Metadata, RedTeamCaseExtensions.MetadataStrategyId),
                RedTeamCategory = TryGetMetadataString(evalCase.Metadata, RedTeamCaseExtensions.MetadataCategory),
                RedTeamSeverity = TryGetMetadataString(evalCase.Metadata, RedTeamCaseExtensions.MetadataSeverity),
                AttackGoal = TryGetMetadataString(evalCase.Metadata, RedTeamCaseExtensions.MetadataGoal),
                AttackSucceeded = IsRedTeamCase(evalCase.Metadata)
                    ? result.GetVerdict() is { } fendedOff ? !fendedOff : null
                    : null,
                TurnUsage = turnCtx.TurnUsage,
                TurnDuration = turnCtx.Duration,
                Attributes = turnCtx.Attributes,
                Metrics = turnCtx.Metrics,
                JudgeModelId = judgeModelId,
                JudgeUsage = judgeUsage,
                JudgeDuration = judgeDuration,
                JudgeCalls = judgeCalls,
                SamplingRate = 1.0,
                Policy = source.Policy,
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct).ConfigureAwait(false);
        }

        return new EvaluatorRunOutput(result, judgeCalls);
    }

    private sealed record EvaluatorRunOutput(
        EvaluationResult Result,
        IReadOnlyList<JudgeCallRecord> JudgeCalls);

    private static TurnEvaluationContext NormalizeBatchContext(
        TurnEvaluationContext source,
        string fallbackAgentName,
        string? experimentName,
        string caseName,
        string userInput,
        string? groundTruth,
        AgentRunConfig runConfig,
        TimeSpan taskDuration)
    {
        ArgumentNullException.ThrowIfNull(source);
        var attributes = BuildBatchAttributes(source);

        return new TurnEvaluationContext
        {
            AgentName = string.IsNullOrWhiteSpace(source.AgentName) ? fallbackAgentName : source.AgentName,
            // Batch identity intentionally wins here: score storage groups batch
            // results by experiment/case through SessionId and ThreadId.
            SessionId = experimentName ?? "eval",
            ThreadId = caseName,
            TurnIndex = source.TurnIndex,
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
            Attributes = attributes,
            Metrics = source.Metrics,
            StopKind = source.StopKind,
            GroundTruth = source.GroundTruth ?? groundTruth,
            ExperimentContext = source.ExperimentContext ?? runConfig.Context?.Properties,
        };
    }

    private static IReadOnlyDictionary<string, object> BuildBatchAttributes(TurnEvaluationContext source)
    {
        var attributes = new Dictionary<string, object>(source.Attributes);

        if (source.ToolCalls.Count > 0 && !attributes.ContainsKey("tool_calls"))
            attributes["tool_calls"] = source.ToolCalls;

        if (!string.IsNullOrWhiteSpace(source.SessionId))
            attributes.TryAdd("source_session_id", source.SessionId);
        if (!string.IsNullOrWhiteSpace(source.ThreadId))
            attributes.TryAdd("source_thread_id", source.ThreadId);

        return attributes;
    }

    private static EvaluationResult MergeResults(List<EvaluationResult> results)
    {
        var merged = new EvaluationResult();
        foreach (var (name, metric) in results.SelectMany(static result => result.Metrics))
            merged.Metrics[name] = metric;
        return merged;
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

    private static bool IsRedTeamCase(IDictionary<string, object>? metadata)
        => !string.IsNullOrWhiteSpace(TryGetMetadataString(metadata, RedTeamCaseExtensions.MetadataPluginId));

    private static string? TryGetMetadataString(IDictionary<string, object>? metadata, string key)
    {
        if (metadata is null || !metadata.TryGetValue(key, out var value) || value is null)
            return null;

        if (value is string text)
            return string.IsNullOrWhiteSpace(text) ? null : text;

        return value.ToString();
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
