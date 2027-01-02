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
    /// (<see cref="EvaluationReport.ThrowIfPolicyViolations"/>). Default: 0, so a run that was not tested is never passed over.
    /// </summary>
    public double AllowedInfrastructureErrors { get; init; }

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
    /// Called after each case completes with the original typed EvalCase.
    /// Provides access to input, ground truth, metadata, and version provenance.
    /// </summary>
    public Action<EvalCase<TInput>, EvaluationReport>? OnCaseComplete { get; init; }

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
        HPD.Agent.AgentRuntime agent,
        Dataset<TInput> dataset,
        IReadOnlyList<IEvaluator>? evaluators = null,
        RunEvalsOptions<TInput>? options = null,
        string? experimentName = null,
        CancellationToken ct = default)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(agent);
        return ExecuteCoreAsync(agent, dataset, evaluators ?? [], options ?? new(), experimentName, ct);
    }

    /// <summary>
    /// Execute a batch evaluation run in which every case brings its own agent
    /// (<see cref="RunEvalsOptions{TInput}.PrepareCase"/> and <see cref="EvalEnvironment.Agent"/>).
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
        HPD.Agent.AgentRuntime? agent,
        Dataset<TInput> dataset,
        IReadOnlyList<IEvaluator> evaluators,
        RunEvalsOptions<TInput> options,
        string? experimentName,
        CancellationToken ct)
        where TInput : notnull
    {
        if (options.AllowedInfrastructureErrors is not (>= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(options.AllowedInfrastructureErrors)} is a share from 0 to 1.");

        // An unknown agent id fails here, before any case runs.
        if (agent is not null) await agent.GetAgentAsync(options.AgentId, ct).ConfigureAwait(false);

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
        var cases = new ConcurrentBag<ReportCase>();
        var failures = new ConcurrentBag<ReportCaseFailure>();
        foreach (var evalCase in dataset.Cases)
            if (TwiceNamed(CaseEvaluators(allEvaluators, evalCase, environment: null)) is { } twice)
                throw new ArgumentException($"Case '{evalCase.Name ?? evalCase.CaseId}' has two checks named '{twice}'. Tell them apart with As.", nameof(evaluators));

        var gate = new PolicyGate(options);
        foreach (var needed in dataset.Cases.SelectMany(evalCase => CaseEvaluators(allEvaluators, evalCase, environment: null)))
            gate.Need(needed);
        if (dataset.Cases.Count == 0)
            foreach (var needed in allEvaluators.Select(static evaluator => new CaseEvaluator(evaluator, evaluator)))
                gate.Need(needed);

        var judgeConfig = options.JudgeConfig;

        var semaphore = new SemaphoreSlim(Math.Max(1, options.Concurrency));
        var tasks = new List<Task>();

        for (int caseIdx = 0; caseIdx < dataset.Cases.Count; caseIdx++)
        {
            var evalCase = dataset.Cases[caseIdx];
            var caseInput = caseInputs[caseIdx];
            var caseName = evalCase.Name ?? $"case-{caseIdx}";

            for (int repeatIdx = 0; repeatIdx < Math.Max(1, options.Repeat); repeatIdx++)
            {
                var localCase = evalCase;
                var localName = options.Repeat > 1 ? $"{caseName}[{repeatIdx}]" : caseName;
                var localRepeat = repeatIdx;

                tasks.Add(Task.Run(async () =>
                {
                    await semaphore.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var reportCase = await RunSingleCaseAsync(
                            agent, localCase, caseInput, localName, caseName, (localRepeat + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), allEvaluators,
                            dataset.DatasetId, dataset.Version,
                            judgeConfig, options, experimentName, gate, ct).ConfigureAwait(false);

                        // The run is over and was paid for: what the application does with it cannot take it back.
                        try { options.OnCaseComplete?.Invoke(localCase, new EvaluationReport(localName, [reportCase])); }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            reportCase = reportCase with
                            {
                                EvaluatorFailures = [.. reportCase.EvaluatorFailures, new EvaluatorFailure(nameof(options.OnCaseComplete), ex.Message)],
                            };
                        }

                        cases.Add(reportCase);
                    }
                    catch (RunNotTestedException ex)
                    {
                        failures.Add(new ReportCaseFailure(localName, ex.Outcome, ex.Problem));
                    }
                    // Nobody asked to stop, so a timeout somewhere ends this run and not the batch.
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        failures.Add(new ReportCaseFailure(localName, RunOutcome.InfrastructureError, new(RunProblemCodes.ResultNotStored, ex.Message)));
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, ct));
            }
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var allCases = cases.ToList();
        var report = new EvaluationReport(
            experimentName ?? $"eval-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}",
            allCases,
            failures.ToList());

        // Run report-level evaluators
        report.Analyses = dataset.ReportEvaluators.SelectMany(re => re.Evaluate(report)).ToList();

        gate.AddViolations(report);

        return report;
    }

    /// <summary>A run that ended before the agent could be tested.</summary>
    private sealed class RunNotTestedException(RunOutcome outcome, RunProblem problem, Exception inner) : Exception(problem.Message, inner)
    {
        internal RunOutcome Outcome => outcome;
        internal RunProblem Problem => problem;
    }

    /// <summary>The environment a case's current attempt runs in.</summary>
    private sealed class CaseScope
    {
        public EvalEnvironment? Environment { get; set; }

        /// <summary>Cleans up; the error text when that failed, which never replaces the case's own outcome.</summary>
        public async Task<string?> CloseAsync()
        {
            var environment = Environment;
            Environment = null;
            if (environment is null) return null;
            try
            {
                await environment.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    private static async Task<ReportCase> RunSingleCaseAsync<TInput>(
        HPD.Agent.AgentRuntime? agent,
        EvalCase<TInput> evalCase,
        string caseInput,
        string caseName,
        string scenarioName,
        string iterationName,
        IReadOnlyList<IEvaluator> evaluators,
        string? datasetId,
        string? datasetVersion,
        EvaluationJudgeRunConfig? judgeConfig,
        RunEvalsOptions<TInput> options,
        string? experimentName,
        PolicyGate gate,
        CancellationToken ct)
        where TInput : notnull
    {
        var scope = new CaseScope();
        ReportCase reportCase;
        try
        {
            reportCase = await RunCaseInScopeAsync(
                scope, agent, evalCase, caseInput, caseName, scenarioName, iterationName, evaluators,
                datasetId, datasetVersion, judgeConfig, options, experimentName, gate, ct).ConfigureAwait(false);
        }
        catch
        {
            await scope.CloseAsync().ConfigureAwait(false);
            throw;
        }

        return await scope.CloseAsync().ConfigureAwait(false) is { } problem
            ? reportCase with { EvaluatorFailures = [.. reportCase.EvaluatorFailures, new EvaluatorFailure("Cleanup", problem)] }
            : reportCase;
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

    private static async Task<ReportCase> RunCaseInScopeAsync<TInput>(
        CaseScope scope,
        HPD.Agent.AgentRuntime? agent,
        EvalCase<TInput> evalCase,
        string caseInput,
        string caseName,
        string scenarioName,
        string iterationName,
        IReadOnlyList<IEvaluator> evaluators,
        string? datasetId,
        string? datasetVersion,
        EvaluationJudgeRunConfig? judgeConfig,
        RunEvalsOptions<TInput> options,
        string? experimentName,
        PolicyGate gate,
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
                    // A retry starts from a fresh environment: the attempt before may have changed the last one.
                    await scope.CloseAsync().ConfigureAwait(false);
                    if (options.PrepareCase is not null)
                    {
                        scope.Environment = await PrepareAsync(options.PrepareCase, evalCase, ct).ConfigureAwait(false);
                        if (TwiceNamed(CaseEvaluators(evaluators, evalCase, scope.Environment)) is { } twice)
                            throw new AgentRunConfigurationException("check_named_twice", "evaluators", $"There are two checks named '{twice}'. Tell them apart with As.");
                        foreach (var evaluator in scope.Environment.Evaluators)
                            gate.Need(new CaseEvaluator(evaluator, evalCase));
                        taskStart = DateTimeOffset.UtcNow;
                    }

                    var runtime = scope.Environment?.Agent ?? agent
                        ?? throw new AgentRunConfigurationException("agent_missing", "agent", "The case's environment has no agent, and the batch was started without one.");
                    // A wrong id is the mistake of who set the case up. An agent that runs can throw the same exception.
                    try { evaluated = await runtime.GetAgentAsync(scope.Environment?.AgentId ?? options.AgentId, ct).ConfigureAwait(false); }
                    catch (KeyNotFoundException ex) { throw new AgentRunConfigurationException("agent_unknown", "agentId", ex.Message); }

                    // DisableEvaluators prevents live double-firing.
                    runConfig = CloneRunConfig(evaluated, options.BaseRunConfig);
                    runConfig.SuppressEvaluation(EvaluationSuppressionReason.BatchExecution);
                    if (evalCase.GroundTruth is not null)
                        runConfig.Ensure().ExecutionState.GroundTruth = evalCase.GroundTruth;
                    return await RunAgentAndCaptureAsync(runtime, evaluated.AgentId, scope.Environment?.Input ?? caseInput, runConfig, ct).ConfigureAwait(false);
                },
                options.TaskRetryPolicy ?? new ModelRetryConfig { MaxRetries = 1 },
                // Another agent's environment would show the folders as the run before left them.
                hasOwnAgent: () => scope.Environment?.Agent is not null,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var (outcome, problem) = RunProblem.From(ex);
            if (outcome is RunOutcome.ConfigurationError or RunOutcome.InfrastructureError)
                throw new RunNotTestedException(outcome, problem, ex);
            // Nothing judged it, so it passed nothing.
            var unjudged = CaseEvaluators(evaluators, evalCase, scope.Environment);
            foreach (var evaluator in unjudged)
                gate.Record(evaluator, result: null, ex.Message);
            return new ReportCase(
                caseName,
                runConfig?.Clients.Chat?.Provider?.Key,
                runConfig?.Clients.Chat?.ModelName,
                null,
                new EvaluationResult(),
                [],
                DateTimeOffset.UtcNow - taskStart,
                TimeSpan.Zero,
                DateTimeOffset.UtcNow - taskStart)
            {
                Outcome = outcome,
                Problem = problem,
                UnjudgedMetrics = unjudged.SelectMany(unrun => unrun.Evaluator.EvaluationMetricNames).ToHashSet(StringComparer.Ordinal),
            };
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
        var caseEvaluators = CaseEvaluators(evaluators, evalCase, scope.Environment);

        var evaluatorResults = new EvaluationResult?[caseEvaluators.Count];
        var evaluatorJudgeCalls = new IReadOnlyList<JudgeCallRecord>?[caseEvaluators.Count];
        var evaluatorFailures = new EvaluatorFailure?[caseEvaluators.Count];
        var evaluatorConcurrency = Math.Max(1, options.EvaluatorConcurrency);
        using var evaluatorSemaphore = new SemaphoreSlim(evaluatorConcurrency);

        var evaluatorTasks = caseEvaluators.Select(static check => check.Evaluator).Select((evaluator, index) => Task.Run(async () =>
        {
            await evaluatorSemaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var output = await RunEvaluatorAsync(
                    evaluated,
                    evaluator,
                    messages,
                    agentResponse,
                    additionalContext,
                    turnCtx,
                    evalCase,
                    datasetId,
                    datasetVersion,
                    runConfig!,
                    judgeConfig,
                    options,
                    ct).ConfigureAwait(false);

                evaluatorResults[index] = output.Result;
                evaluatorJudgeCalls[index] = output.JudgeCalls;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                evaluatorFailures[index] = new EvaluatorFailure(EvaluationExecutionHelpers.NameOf(evaluator), ex.Message);
            }
            finally
            {
                evaluatorSemaphore.Release();
            }
        }, ct)).ToList();

        await Task.WhenAll(evaluatorTasks).ConfigureAwait(false);

        for (var index = 0; index < caseEvaluators.Count; index++)
            gate.Record(caseEvaluators[index], evaluatorResults[index], evaluatorFailures[index]?.ErrorMessage);

        var evalDuration = DateTimeOffset.UtcNow - evalStart;
        var evalResults = evaluatorResults.Where(r => r is not null).Cast<EvaluationResult>().ToList();
        var judgeCalls = evaluatorJudgeCalls
            .Where(calls => calls is not null)
            .SelectMany(calls => calls!)
            .ToList();
        var evalFailures = evaluatorFailures.Where(f => f is not null).Cast<EvaluatorFailure>().ToList();
        var mergedResult = MergeResults(evalResults);

        if (options.PersistResults && options.ScoreStore is not null)
        {
            await options.ScoreStore.WriteRunAsync(new EvaluationRunRecord
            {
                Id = Guid.NewGuid().ToString(),
                ExecutionName = experimentName ?? "eval",
                ScenarioName = scenarioName,
                IterationName = iterationName,
                CreatedAt = DateTimeOffset.UtcNow,
                Messages = messages,
                ModelResponse = agentResponse,
                EvaluationResult = mergedResult,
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

        return new ReportCase(
            caseName,
            turnCtx.ProviderKey,
            turnCtx.ModelId,
            turnCtx.ResponseModelId,
            mergedResult,
            evalFailures,
            taskDuration,
            evalDuration,
            taskDuration + evalDuration);
    }

    private static async Task<TurnEvaluationContext> RunAgentAndCaptureAsync(
        HPD.Agent.AgentRuntime agent,
        string agentId,
        string input,
        AgentRunConfig runConfig,
        CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString();
        var capture = new BatchEvalCaptureMiddleware();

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
        IEvaluator evaluator,
        IReadOnlyList<ChatMessage> messages,
        ChatResponse agentResponse,
        IReadOnlyList<EvaluationContext> additionalContext,
        TurnEvaluationContext turnCtx,
        EvalCase<TInput> evalCase,
        string? datasetId,
        string? datasetVersion,
        AgentRunConfig runConfig,
        EvaluationJudgeRunConfig? judgeConfig,
        RunEvalsOptions options,
        CancellationToken ct)
        where TInput : notnull
    {
        var evaluatorName = EvaluationExecutionHelpers.NameOf(evaluator);
        using var traceScope = EvalTraceContext.Activate(evaluatorName);

        var effectiveJudge = judgeConfig ?? new EvaluationJudgeRunConfig();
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
                Policy = ResolvePolicy(evaluator, options),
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
    private static string? TwiceNamed(IEnumerable<CaseEvaluator> evaluators) => evaluators
        .SelectMany(static check => check.Evaluator.EvaluationMetricNames).GroupBy(static name => name, StringComparer.Ordinal)
        .FirstOrDefault(static name => name.Count() > 1)?.Key;

    /// <summary>What the gate knows of a batch: what has to judge it, and what that found.</summary>
    private sealed class PolicyGate(RunEvalsOptions options)
    {
        private sealed record Judgement(string Check, object Source, bool Passed, string? Reason);

        private readonly ConcurrentQueue<(string Check, object Source)> _needed = new();
        private readonly ConcurrentQueue<Judgement> _judgements = new();
        private readonly ConcurrentQueue<(string Check, object Source)> _heard = new();

        /// <summary>Says that the evaluator has to judge something, whether or not a run gets that far.</summary>
        internal void Need(CaseEvaluator needed)
        {
            if (Metric(needed.Evaluator) is { } metric) _needed.Enqueue((metric, needed.Source));
        }

        /// <summary>Keeps what the evaluator found. One that gave no result did not pass.</summary>
        internal void Record(CaseEvaluator from, EvaluationResult? result, string? error)
        {
            if (Metric(from.Evaluator) is not { } first)
                return;

            if (result is null || !result.Metrics.ContainsKey(first))
                Keep(first, passed: false, error);
            // Any of its metrics is an answer, whichever comes first.
            if (result is null || result.Metrics.Values.Any(static metric => metric.GetStatus() != CheckStatus.NotApplicable))
                _heard.Enqueue((first, from.Source));
            if (result is null)
                return;

            // As in live evaluation each metric counts, such as what an oracle says of the agent's claim.
            var violations = result.Violations().ToList();
            string? told = null;
            foreach (var (name, reason) in violations)
            {
                // One that only repeats why another failed says nothing new.
                if (told is null || reason != told)
                    Keep(name, passed: false, reason);
                told ??= reason;
            }

            foreach (var (name, metric) in result.Metrics)
                if (metric.GetStatus() == CheckStatus.Passed)
                    Keep(name, passed: true, null);

            void Keep(string name, bool passed, string? why) => _judgements.Enqueue(new Judgement(name, from.Source, passed, why));
        }

        internal void AddViolations(EvaluationReport report)
        {
            var judged = _heard.GroupBy(static answer => answer.Check)
                .ToDictionary(static check => check.Key, static check => check.Select(static answer => answer.Source).ToHashSet(ReferenceEqualityComparer.Instance));
            foreach (var check in _needed.Where(need => judged.GetValueOrDefault(need.Check)?.Contains(need.Source) != true).Select(static need => need.Check).Distinct())
                report.AddPolicyViolation(check, 0, "it judged no run");

            foreach (var check in _judgements.GroupBy(static judgement => judgement.Check).OrderBy(static check => check.Key, StringComparer.Ordinal))
                if (check.FirstOrDefault(static judgement => !judgement.Passed) is { } failed)
                    report.AddPolicyViolation(check.Key, (double)check.Count(static judgement => judgement.Passed) / check.Count(), failed.Reason);

            var runs = report.Cases.Count + report.Failures.Count;
            var refused = report.Failures.Where(static run => run.Outcome != RunOutcome.InfrastructureError).ToList();
            var unavailable = report.Failures.Where(static run => run.Outcome == RunOutcome.InfrastructureError).ToList();
            if (report.Cases.Count == 0 || (double)unavailable.Count / runs > options.AllowedInfrastructureErrors)
                refused.AddRange(unavailable);
            if (refused.Count > 0)
                report.AddRunViolation($"{refused.Count} of {runs} runs were not tested: {EvaluationReport.Summarize(refused.Select(static run => run.Problem))}");

            var lost = report.Cases.Where(static run => run.Outcome == RunOutcome.EnvironmentLost).ToList();
            if (lost.Count > 0)
                report.AddRunViolation($"{lost.Count} of {runs} runs lost their environment: {EvaluationReport.Summarize(lost.Select(static run => run.Problem!))}");
        }

        private string? Metric(IEvaluator evaluator) =>
            ResolvePolicy(evaluator, options) == EvalPolicy.MustAlwaysPass ? evaluator.EvaluationMetricNames.FirstOrDefault() : null;

    }

    /// <summary>An evaluator of a run of a case, and where it is from.</summary>
    /// <param name="Source">What has to be judged once: the evaluator, or the case for one that is made anew for every run.</param>
    private sealed record CaseEvaluator(IEvaluator Evaluator, object Source);

    private static List<CaseEvaluator> CaseEvaluators<TInput>(
        IReadOnlyList<IEvaluator> batchEvaluators, EvalCase<TInput> evalCase, EvalEnvironment? environment)
        where TInput : notnull =>
        [
            .. batchEvaluators.Select(static evaluator => new CaseEvaluator(evaluator, evaluator)),
            .. (evalCase.Evaluators ?? []).Select(evaluator => new CaseEvaluator(evaluator, evaluator)),
            .. (environment?.Evaluators ?? []).Select(evaluator => new CaseEvaluator(evaluator, evalCase)),
        ];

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
