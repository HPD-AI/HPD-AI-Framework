// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent;
using HPD.Agent.Evaluations.Annotation;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Storage;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Integration;

/// <summary>
/// Registers evaluators, score stores, and judge configs on a runtime: evaluation observes every agent's runs and scores into one store.
/// All evaluators added to the same builder share one LiveEvaluationMiddleware instance.
/// </summary>
public static class AgentRuntimeBuilderEvalExtensions
{
    /// <summary>
    /// Registers an evaluator for every agent of the runtime. LiveEvaluationMiddleware fires after each
    /// completed message turn, running all registered evaluators as fire-and-forget tasks.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="evaluator">The evaluator to register.</param>
    /// <param name="samplingRate">
    /// Fraction of turns to evaluate (0.0–1.0). Default 1.0 = every turn.
    /// </param>
    /// <param name="policy">
    /// Optional policy override. When omitted, deterministic evaluators and task oracles use
    /// <see cref="EvalPolicy.MustAlwaysPass"/> and model-judged or custom evaluators
    /// use <see cref="EvalPolicy.TrackTrend"/>. MustAlwaysPass failures emit
    /// <see cref="EvalPolicyViolationEvent"/>.
    /// </param>
    /// <param name="judgeConfig">Per-evaluator judge override.</param>
    public static AgentRuntimeBuilder AddEvaluator(
        this AgentRuntimeBuilder builder,
        IEvaluator evaluator,
        double samplingRate = 1.0,
        EvalPolicy? policy = null,
        EvaluationJudgeRunConfig? judgeConfig = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(evaluator);
        if (samplingRate is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(samplingRate), samplingRate, "Sampling rate must be between zero and one.");

        var middleware = GetOrCreateMiddleware(builder);
        middleware.AddEvaluator(
            evaluator,
            samplingRate,
            policy ?? EvaluatorCatalog.GetDefaultPolicy(evaluator),
            judgeConfig);
        return builder;
    }

    /// <summary>
    /// Sets the IScoreStore that LiveEvaluationMiddleware writes results to after each turn.
    /// If not called, scores are emitted as EvalScoreEvents but not persisted.
    /// </summary>
    public static AgentRuntimeBuilder UseScoreStore(this AgentRuntimeBuilder builder, IScoreStore store)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(store);
        var middleware = GetOrCreateMiddleware(builder);
        middleware.ScoreStore = store;
        return builder;
    }

    /// <summary>
    /// Sets the fallback judge configuration for evaluators added to this builder.
    /// A per-evaluator judge configuration takes precedence.
    /// </summary>
    public static AgentRuntimeBuilder UseEvaluationJudgeConfig(
        this AgentRuntimeBuilder builder,
        EvaluationJudgeRunConfig config)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);
        var middleware = GetOrCreateMiddleware(builder);
        middleware.GlobalJudgeConfig = config;
        return builder;
    }

    /// <summary>
    /// Registers the middleware that captures the post-middleware judge model
    /// request for evaluation trace storage. Register it after privacy/prompt
    /// middleware so the captured prompt is the sanitized prompt.
    /// </summary>
    public static AgentRuntimeBuilder WithEvalJudgeTraceCapture(this AgentRuntimeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!builder.Middlewares.OfType<EvalJudgeTraceCaptureMiddleware>().Any())
            builder.WithMiddleware(new EvalJudgeTraceCaptureMiddleware());

        return builder;
    }

    /// <summary>
    /// Attaches an <see cref="AnnotationQueue"/> to the evaluation pipeline.
    /// With <see cref="AnnotationQueueOptions.QueueFailed"/> a turn that an evaluator
    /// says did not pass is enqueued for human review, and an
    /// <see cref="EvalEvents.AnnotationRequestedEvent"/> is emitted. What passes is the
    /// evaluator's to say, or that of <c>AtLeast</c> and <c>AtMost</c>.
    ///
    /// The caller retains a reference to <paramref name="queue"/> for claiming
    /// and completing annotations via <see cref="AnnotationQueue.ClaimNext"/>.
    /// </summary>
    public static AgentRuntimeBuilder AddAnnotationQueue(
        this AgentRuntimeBuilder builder,
        AnnotationQueue queue)
    {
        var middleware = GetOrCreateMiddleware(builder);
        middleware.AnnotationQueue = queue;
        return builder;
    }

    /// <summary>
    /// Creates and attaches a new <see cref="AnnotationQueue"/> with the given options.
    /// Returns the created queue so the caller can use it for claiming/completing annotations.
    /// </summary>
    public static AgentRuntimeBuilder AddAnnotationQueue(
        this AgentRuntimeBuilder builder,
        AnnotationQueueOptions options,
        out AnnotationQueue queue)
    {
        queue = new AnnotationQueue(options);
        return builder.AddAnnotationQueue(queue);
    }

    // ── Private ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Finds the shared LiveEvaluationMiddleware on this builder, creating and registering
    /// it (as middleware and event subscription) if it doesn't exist yet.
    /// </summary>
    private static LiveEvaluationMiddleware GetOrCreateMiddleware(AgentRuntimeBuilder builder)
    {
        var middleware = builder.Middlewares
            .OfType<LiveEvaluationMiddleware>()
            .FirstOrDefault();

        if (middleware is null)
        {
            middleware = new LiveEvaluationMiddleware();
            builder
                .WithMiddleware(middleware)
                .MoveMiddlewareToStart<LiveEvaluationMiddleware>();
            builder.WithEventSubscription(coordinator =>
                coordinator.Subscribe<AgentEvent>(middleware.HandleAsync));
        }
        else
        {
            PinLiveEvaluationMiddlewareOutermost(builder, middleware);
        }

        return middleware;
    }

    private static void PinLiveEvaluationMiddlewareOutermost(
        AgentRuntimeBuilder builder,
        LiveEvaluationMiddleware middleware)
    {
        builder.MoveMiddlewareToStart<LiveEvaluationMiddleware>();
    }

}
