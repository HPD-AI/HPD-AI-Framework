using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The calls that became ready together: a model batch, a group a function body submits, or a single call
/// (a group of one).
/// </summary>
internal sealed record InvocationGroup
{
    public InvocationGroup(
        string groupId,
        InvocationGroupKind kind,
        IReadOnlyList<FunctionCallContent> calls,
        string executionId,
        InvocationIdentity? parentInvocation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (kind == InvocationGroupKind.Single && calls.Count != 1)
            throw new ArgumentException("A single-call group holds exactly one call.", nameof(calls));
        GroupId = groupId;
        Kind = kind;
        Calls = calls;
        ExecutionId = executionId;
        ParentInvocation = parentInvocation;
    }

    /// <summary>Stable id of this group.</summary>
    public string GroupId { get; }
    public InvocationGroupKind Kind { get; }
    /// <summary>Calls in group order.</summary>
    public IReadOnlyList<FunctionCallContent> Calls { get; }
    public string ExecutionId { get; }
    /// <summary>Invocation that released the group (a body that submitted it through the scope), when there is one.</summary>
    public InvocationIdentity? ParentInvocation { get; }
    /// <summary>The plan link stamped on each call's identity, in group order, or null when none carries one.</summary>
    public IReadOnlyList<PlanLink?>? PlanLinks { get; init; }

    /// <summary>Creates a group for calls that became ready together from one model response or runtime caller.</summary>
    public static InvocationGroup ForModelCalls(
        IReadOnlyList<FunctionCallContent> calls,
        string executionId,
        InvocationIdentity? parentInvocation = null) =>
        new(Guid.NewGuid().ToString("N"),
            calls.Count == 1 ? InvocationGroupKind.Single : InvocationGroupKind.ModelBatch,
            calls,
            executionId,
            parentInvocation);
}

/// <summary>
/// Owns the lifecycle of an invocation group. A single call is a group of one. Phases:
/// 1 prepare and freeze input in group order; 2 immediate typed outcomes; 3 serial BeforeFunction admission in
/// group order, every admission finishing before any body starts; 4 an admission that ends the execution starts
/// no body and records the rest as typed not-run outcomes; 5 the permission-state checkpoint; 6 bodies and
/// WrapFunctionCall under the invocation scope's body budget; 7 serial completion and AfterFunction in group order.
/// Phases 1-5 and phase 7 run through the serialized lane of the context's <see cref="InvocationScope"/>, shared
/// across groups, outer calls and sibling plans; the lane is never held while a body runs.
/// Returns exactly one typed outcome per submitted call, in group order.
/// </summary>
internal sealed class InvocationCoordinator
{
    internal const string AdmissionInterruptedReason = "admission_interrupted_turn";

    private readonly FunctionExecutionCore _core;
    private readonly IReadOnlyDictionary<string, MiddlewareStateFactory> _stateFactories;
    private readonly AgenticLoopConfig? _agenticLoopConfig;

    public InvocationCoordinator(
        FunctionExecutionCore core,
        IReadOnlyDictionary<string, MiddlewareStateFactory>? stateFactories = null,
        AgenticLoopConfig? agenticLoopConfig = null)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _stateFactories = stateFactories
            ?? System.Collections.Immutable.ImmutableDictionary<string, MiddlewareStateFactory>.Empty;
        _agenticLoopConfig = agenticLoopConfig;
    }

    /// <summary>Execution id used when the context names none: the current message turn.</summary>
    internal static string ExecutionIdOf(AgentContext agentContext) =>
        agentContext.ThreadExecutionId ?? agentContext.State.MessageTurnId;

    public async Task<IReadOnlyList<FunctionExecutionOutcome>> ExecuteGroupAsync(
        InvocationGroup group,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        var calls = group.Calls;
        if (calls.Count == 0)
            return Array.Empty<FunctionExecutionOutcome>();

        var scope = agentContext.GetInvocationScope(_agenticLoopConfig?.MaxParallelFunctions);

        // A body that submits nested work gives its budget permit back for the whole submission, so the
        // orchestrator never holds a permit its children need.
        await using var permitLoan = await scope.LendBodyPermitAsync().ConfigureAwait(false);

        var identities = new InvocationIdentity[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            identities[i] = new InvocationIdentity(
                Guid.NewGuid().ToString("N"),
                group.ExecutionId,
                group.ParentInvocation?.InvocationId,
                calls[i].CallId,
                group.GroupId,
                i,
                group.PlanLinks?[i]);
        }

        // Phases 1-5 run in the scope's serialized lane, shared with every other group on this context.
        var admission = await scope.RunInLaneAsync(
            () => AdmitGroupAsync(group, identities, options, runConfig, agentContext, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var preparations = admission.Preparations;
        var bodiesToRun = admission.BodiesToRun;

        // Phase 6: bodies and WrapFunctionCall run under the scope's body budget, outside the lane. They receive
        // only FunctionRequest and the narrow FunctionExecutionContext, never a live mutable hook context.
        var bodyResults = new FunctionBodyExecutionResult?[preparations.Length];
        if (bodiesToRun)
        {
            var bodyTasks = new List<Task>(preparations.Length);
            for (var index = 0; index < preparations.Length; index++)
            {
                if (preparations[index].ImmediateOutcome is not null) continue;
                bodyTasks.Add(RunBodyAsync(index));
            }
            await Task.WhenAll(bodyTasks).ConfigureAwait(false);

            async Task RunBodyAsync(int index)
            {
                var preparation = preparations[index];
                // The body-facing handle lets the body submit nested groups under this call; it dies with the call.
                var bodyScope = new BodyInvocationScope(this, options, agentContext, runConfig, identities[index]);
                try
                {
                    // The permit is taken only now: nothing waiting for the lane holds one.
                    bodyResults[index] = await scope.RunBodyAsync(
                        () => _core.ExecuteFunctionBodyAsync(preparation, agentContext, cancellationToken, bodyScope),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // ExecuteFunctionBodyAsync settles its own failures, so this is a failure to start the body
                    // (for example cancellation while waiting for a concurrency slot).
                    var (failureOutcome, _) = FunctionExecutionCore.ClassifyBodyException(ex, cancellationToken);
                    bodyResults[index] = new FunctionBodyExecutionResult(
                        preparation,
                        $"Error executing tool: {ex.Message}",
                        new ToolResultMetadata(),
                        ex,
                        failureOutcome,
                        FunctionBodySettlement.NotStarted);
                }
                finally
                {
                    bodyScope.Close();
                }
            }
        }

        // Phase 7: completion and AfterFunction run serially in group order, in the lane. This is the state commit phase.
        return await scope.RunInLaneAsync(async () =>
        {
            var outcomes = new FunctionExecutionOutcome[preparations.Length];
            for (var index = 0; index < preparations.Length; index++)
            {
                var outcome = preparations[index].ImmediateOutcome
                    ?? await _core.CompleteFunctionAsync(
                        bodyResults[index]!, identities[index], admission.View.WithPosition(index),
                        runConfig, agentContext, cancellationToken).ConfigureAwait(false);
                outcomes[index] = outcome with { Identity = identities[index] };
            }

            return (IReadOnlyList<FunctionExecutionOutcome>)outcomes;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Phases 1-5 result: the prepared calls, whether any body runs, and the published group view.</summary>
    private sealed record AdmissionResult(
        FunctionExecutionPreparation[] Preparations,
        bool BodiesToRun,
        InvocationGroupView View);

    /// <summary>The merged tool map (server and request tools) a call resolves its target against.</summary>
    internal Dictionary<string, AIFunction>? BuildToolMap(ChatOptions? options) =>
        _core.BuildMergedMap(options?.Tools);

    /// <summary>
    /// Activates, for a body, the capabilities that the given names are hidden behind or name directly, through the
    /// ordinary activation lifecycle. Names are deduplicated; only exact names of a registered collapsed capability or
    /// of a tool hidden behind one that the outer call's tool list does not show can expand anything, so unknown,
    /// ambiguous and merely qualified-looking names do nothing. The state change runs in the invocation lane,
    /// serialized with every admission and completion phase; the calling body does not hold the lane, so this never
    /// re-enters it. Returns one outcome per capability, in ordinal order.
    /// </summary>
    internal async Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(
        IReadOnlyCollection<string> names,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        var container = _core.FindMiddleware<ContainerMiddleware>();
        var distinct = names.Where(static name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (container is null || !container.IsEnabled || distinct.Length == 0)
            return [];

        var visible = BuildToolMap(options);
        var scope = new ContainerGroupScope(name => visible?.ContainsKey(name) == true);
        var calls = distinct.Select((name, index) =>
            new FunctionCallContent($"activation-{index}", name, new Dictionary<string, object?>())).ToList();

        return await agentContext.GetInvocationScope(_agenticLoopConfig?.MaxParallelFunctions).RunInLaneAsync(async () =>
        {
            var context = agentContext.AsBeforeToolExecution(new ChatMessage(ChatRole.Assistant, []), calls, runConfig);
            var state = context.GetMiddlewareState<ContainerMiddlewareState>() ?? new ContainerMiddlewareState();
            var plan = container.PlanExpansion(calls, state, runConfig, scope);

            var outcomes = new Dictionary<string, ActivationOutcome>(StringComparer.Ordinal);
            foreach (var capability in container.FindAlreadyActive(distinct, state, scope)
                         .Concat(plan.ContainersToExpand.Where(state.ExpandedContainers.Contains)))
                outcomes[capability] = new ActivationOutcome(capability, ActivationStatus.AlreadyActive);
            foreach (var capability in plan.ContainersToExpand.Where(name => !state.ExpandedContainers.Contains(name))
                         .Order(StringComparer.Ordinal))
            {
                var failure = await container.ActivateContainerAsync(context, plan, capability, cancellationToken)
                    .ConfigureAwait(false);
                outcomes[capability] = failure is null
                    ? new ActivationOutcome(capability, ActivationStatus.Activated)
                    : new ActivationOutcome(capability, ActivationStatus.Failed, failure);
            }

            return (IReadOnlyList<ActivationOutcome>)outcomes.Values.OrderBy(o => o.Capability, StringComparer.Ordinal).ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Converts a typed outcome to the public per-call result.</summary>
    internal static ToolInvocationResult ToPublicResult(FunctionExecutionOutcome outcome) =>
        new()
        {
            CallId = outcome.CallId,
            Identity = outcome.Identity,
            FunctionName = outcome.FunctionName,
            Result = outcome.Result,
            Payload = outcome.ResultPayload,
            Exception = outcome.Exception,
            Outcome = outcome.Outcome,
            Settlement = outcome.Settlement,
            ResultMetadata = outcome.ResultMetadata
        };

    /// <summary>Phases 1-5: prepare, immediate outcomes, serial admission, interruption and the permission checkpoint.</summary>
    private async Task<AdmissionResult> AdmitGroupAsync(
        InvocationGroup group,
        InvocationIdentity[] identities,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        var calls = group.Calls;
        var nested = group.ParentInvocation is not null;

        // Phases 1-2: authority preparation completes in group order before any admission.
        var preparations = new FunctionExecutionPreparation[calls.Count];
        FunctionExecutionOutcome? preparationInterruption = null;
        for (var i = 0; i < calls.Count; i++)
        {
            var invocation = new ToolInvocationInfo(calls[i].CallId, calls[i].Name, i);
            if (preparationInterruption is not null)
            {
                preparations[i] = NotRunPreparation(
                    calls[i], invocation, preparationInterruption, "preparation_interrupted_turn",
                    "Execution skipped because preparation interrupted the turn.");
                continue;
            }

            preparations[i] = _core.PrepareFunction(
                calls[i],
                options,
                runConfig,
                agentContext,
                invocation,
                derivedPlanInput: nested,
                planStep: identities[i].Plan is not null,
                cancellationToken);
            if (preparations[i].ImmediateOutcome is { ShouldTerminate: true } terminated)
                preparationInterruption = terminated;
        }

        var view = PublishGroupView(group, identities, preparations);

        // Phases 3-4: serial admission in group order. An admission that ends the execution starts no body.
        for (var index = 0; index < preparations.Length; index++)
        {
            preparations[index] = await _core.AdmitPreparedFunctionAsync(
                preparations[index], cancellationToken).ConfigureAwait(false);
            if (preparations[index].ImmediateOutcome is { ShouldTerminate: true } interruption)
            {
                for (var skipped = 0; skipped < preparations.Length; skipped++)
                {
                    if (preparations[skipped].ImmediateOutcome is not null) continue;
                    preparations[skipped] = NotRunPreparation(
                        preparations[skipped], interruption, AdmissionInterruptedReason,
                        "Execution skipped because permission admission interrupted the turn.");
                }
                break;
            }
        }

        // Phase 5: the permission-state checkpoint is awaited before any body starts.
        var bodiesToRun = false;
        foreach (var preparation in preparations)
            bodiesToRun |= preparation.ImmediateOutcome is null;
        if (bodiesToRun)
            await PermissionStateCheckpoint.SaveAsync(agentContext, _stateFactories, cancellationToken)
                .ConfigureAwait(false);

        return new AdmissionResult(preparations, bodiesToRun, view);
    }

    /// <summary>Builds the read-only group view once every call has been prepared and hands it to each admission context.</summary>
    private static InvocationGroupView PublishGroupView(
        InvocationGroup group,
        InvocationIdentity[] identities,
        FunctionExecutionPreparation[] preparations)
    {
        var groupCalls = new InvocationGroupCall[preparations.Length];
        for (var i = 0; i < preparations.Length; i++)
        {
            var preparation = preparations[i];
            groupCalls[i] = new InvocationGroupCall(
                identities[i],
                preparation.FunctionCall.CallId,
                preparation.FunctionCall.Name,
                preparation.Function,
                preparation.Arguments,
                preparation.ResolvedInvocation);
        }

        var view = new InvocationGroupView(
            group.GroupId, group.Kind, Array.AsReadOnly(groupCalls), 0, group.ParentInvocation);
        for (var i = 0; i < preparations.Length; i++)
            preparations[i].BeforeFunctionContext?.SetGroup(view.WithPosition(i));
        return view;
    }

    private static FunctionExecutionPreparation NotRunPreparation(
        FunctionExecutionPreparation pending,
        FunctionExecutionOutcome interruption,
        string reasonCode,
        string reason) =>
        pending with
        {
            ImmediateOutcome = interruption with
            {
                CallId = pending.FunctionCall.CallId,
                FunctionName = pending.FunctionCall.Name,
                Function = pending.Function,
                Invocation = pending.Invocation,
                Result = reason,
                ResultPayload = ToolResultPayload.FromResult(reason),
                Exception = null,
                Outcome = FunctionInvocationOutcome.Interrupted(reasonCode),
                Settlement = FunctionBodySettlement.NotStarted,
                ToolHarnessName = pending.ToolHarnessName,
                CallType = pending.CallType
            }
        };

    private static FunctionExecutionPreparation NotRunPreparation(
        FunctionCallContent call,
        ToolInvocationInfo invocation,
        FunctionExecutionOutcome interruption,
        string reasonCode,
        string reason) =>
        NotRunPreparation(
            new FunctionExecutionPreparation(
                call,
                invocation,
                Function: null,
                Arguments: (call.Arguments as IReadOnlyDictionary<string, object?>)
                    ?? new Dictionary<string, object?>(),
                ResolvedInvocation: null,
                AuthorityStamp: null,
                BeforeFunctionContext: null,
                ImmediateOutcome: null,
                ToolHarnessName: null,
                CallType: null),
            interruption,
            reasonCode,
            reason);
}
