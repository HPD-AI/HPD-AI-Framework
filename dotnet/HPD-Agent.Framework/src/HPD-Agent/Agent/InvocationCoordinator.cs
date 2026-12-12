using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The calls that became ready together: a model batch, one parallel layer of a plan, the items of an
/// <c>each</c> released together, or a single call (a group of one).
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
    /// <summary>Invocation that released the group (a plan, or a body that submitted it through the scope).</summary>
    public InvocationIdentity? ParentInvocation { get; }

    /// <summary>
    /// The catalog captured for this submission. Unset, the coordinator captures the effective catalog itself; a nested
    /// group submitted from a body carries the catalog captured for the outer call, so every name resolves against it.
    /// </summary>
    public InvocationCatalog? Catalog { get; init; }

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

/// <summary>The typed result of a group: one outcome per call in group order, and the group-level replan decision.</summary>
internal sealed record GroupExecutionResult(
    IReadOnlyList<FunctionExecutionOutcome> Outcomes,
    ReplanRequiredInfo? ReplanRequired);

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
    /// <summary>Reason code of an outcome for a call the plan or nested group may not make.</summary>
    internal const string ExcludedToolCode = "excluded_tool";
    /// <summary>Reason code of the not-run outcome of every call of a group that needs a new plan.</summary>
    internal const string ReplanRequiredCode = ReplanRequiredInfo.ReasonCode;

    /// <summary>
    /// Functions no plan-originated group may call, whatever the host adds: the plan function itself and the
    /// subagent's channel to its parent, which must be called alone and ends the turn.
    /// </summary>
    internal static readonly IReadOnlyList<string> BuiltInGroupExclusions = ["execute_tool_graph", "Parent"];

    private readonly FunctionExecutionCore _core;
    private readonly IReadOnlyDictionary<string, MiddlewareStateFactory> _stateFactories;
    private readonly AgenticLoopConfig? _agenticLoopConfig;
    private readonly HashSet<string> _groupExclusions;

    /// <param name="core">The per-call phases.</param>
    /// <param name="stateFactories">Middleware state factories, for the permission checkpoint.</param>
    /// <param name="agenticLoopConfig">Loop configuration (body budget, unknown-call termination).</param>
    /// <param name="groupExcludedFunctions">
    /// Host-excluded function names, added to <see cref="BuiltInGroupExclusions"/>. A group submitted under a parent
    /// invocation (nested or plan-originated) rejects calls to them with <c>excluded_tool</c>; ordinary model
    /// batches are not affected.
    /// </param>
    public InvocationCoordinator(
        FunctionExecutionCore core,
        IReadOnlyDictionary<string, MiddlewareStateFactory>? stateFactories = null,
        AgenticLoopConfig? agenticLoopConfig = null,
        IEnumerable<string>? groupExcludedFunctions = null)
    {
        _groupExclusions = new HashSet<string>(BuiltInGroupExclusions, StringComparer.Ordinal);
        if (groupExcludedFunctions is not null)
            foreach (var name in groupExcludedFunctions)
                _groupExclusions.Add(name);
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
        CancellationToken cancellationToken) =>
        (await ExecuteGroupWithResultAsync(group, options, runConfig, agentContext, cancellationToken)
            .ConfigureAwait(false)).Outcomes;

    /// <summary>
    /// Runs a group and returns its typed group result: one outcome per call in group order, plus
    /// <see cref="ReplanRequiredInfo"/> when collapsing recovery stopped the whole group.
    /// </summary>
    public async Task<GroupExecutionResult> ExecuteGroupWithResultAsync(
        InvocationGroup group,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(group);
        var calls = group.Calls;
        if (calls.Count == 0)
            return new GroupExecutionResult(Array.Empty<FunctionExecutionOutcome>(), null);

        // The effective catalog is captured once per submission and is the only name-resolution authority.
        var catalog = group.Catalog ?? _core.CaptureCatalog(options);

        var scope = agentContext.GetInvocationScope(_agenticLoopConfig?.MaxParallelFunctions);

        // A body that submits nested work gives its budget permit back for the whole submission, so the
        // orchestrator never holds a permit its children need.
        await using var permitLoan = await scope.LendBodyPermitAsync().ConfigureAwait(false);
        using var catalogTracking = scope.TrackCatalog(catalog);

        var identities = new InvocationIdentity[calls.Count];
        for (var i = 0; i < calls.Count; i++)
        {
            identities[i] = new InvocationIdentity(
                Guid.NewGuid().ToString("N"),
                group.ExecutionId,
                group.ParentInvocation?.InvocationId,
                calls[i].CallId,
                group.GroupId,
                i);
        }

        // Phases 1-5 run in the scope's serialized lane, shared with every other group on this context.
        var admission = await scope.RunInLaneAsync(
            () => AdmitGroupAsync(group, identities, catalog, runConfig, agentContext, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var preparations = admission.Preparations;
        var bodiesToRun = admission.BodiesToRun;

        // Collapsing recovery stopped the group: every call is already a typed not-run outcome and nothing started.
        if (admission.Replan is { } replan)
        {
            var notRun = new FunctionExecutionOutcome[preparations.Length];
            for (var index = 0; index < preparations.Length; index++)
                notRun[index] = preparations[index].ImmediateOutcome! with { Identity = identities[index] };
            return new GroupExecutionResult(notRun, replan);
        }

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
                var bodyScope = new BodyInvocationScope(this, agentContext, runConfig, identities[index], catalog);
                try
                {
                    // The permit is taken only now: nothing waiting for the lane holds one.
                    bodyResults[index] = await scope.RunBodyAsync(
                        () => catalog.IsRevoked(preparation.Function?.Name)
                            ? Task.FromResult(RevokedBodyResult(preparation))
                            : _core.ExecuteFunctionBodyAsync(preparation, agentContext, cancellationToken, bodyScope),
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
            var completed = new List<CompletedInvocation>(preparations.Length);
            var noticeBudget = new GroupNoticeBudget();
            for (var index = 0; index < preparations.Length; index++)
            {
                FunctionExecutionOutcome outcome;
                if (preparations[index].ImmediateOutcome is { } immediate)
                {
                    outcome = immediate;
                }
                else
                {
                    // Earlier calls of the group only: completion is serial in group order.
                    var frame = new InvocationCompletionFrame(
                        identities[index],
                        admission.View!.WithPosition(index),
                        completed.ToArray(),
                        new InvocationNoticeCollector(identities[index], noticeBudget));
                    outcome = await _core.CompleteFunctionAsync(
                        bodyResults[index]!, frame, runConfig, agentContext, cancellationToken).ConfigureAwait(false);
                }
                outcomes[index] = outcome with { Identity = identities[index] };
                completed.Add(new CompletedInvocation(
                    identities[index],
                    outcome.CallId,
                    outcome.FunctionName,
                    outcome.Outcome,
                    outcome.Settlement,
                    outcome.ResultPayload,
                    outcome.Notices ?? []));
            }

            return new GroupExecutionResult(outcomes, null);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Phases 1-5 result: the prepared calls, whether any body runs, and the group-level replan decision.</summary>
    private sealed record AdmissionResult(
        FunctionExecutionPreparation[] Preparations,
        bool BodiesToRun,
        ReplanRequiredInfo? Replan,
        InvocationGroupView? View = null);

    private static FunctionBodyExecutionResult RevokedBodyResult(FunctionExecutionPreparation preparation)
    {
        var message = $"Function '{preparation.FunctionCall.Name}' is no longer available.";
        return new FunctionBodyExecutionResult(
            preparation,
            message,
            new ToolResultMetadata(),
            Exception: null,
            FunctionInvocationOutcome.UnknownTarget(InvocationCatalog.RevokedReasonCode),
            FunctionBodySettlement.NotStarted);
    }

    private static FunctionExecutionPreparation RevokedPreparation(FunctionExecutionPreparation preparation)
    {
        var message = $"Function '{preparation.FunctionCall.Name}' is no longer available.";
        return preparation with
        {
            ImmediateOutcome = new FunctionExecutionOutcome(
                preparation.FunctionCall.CallId,
                preparation.FunctionCall.Name,
                preparation.Function,
                message,
                ToolResultPayload.FromResult(message),
                Exception: null,
                FunctionInvocationOutcome.UnknownTarget(InvocationCatalog.RevokedReasonCode),
                FunctionBodySettlement.NotStarted,
                ShouldTerminate: false,
                preparation.ToolHarnessName,
                preparation.CallType,
                new ToolResultMetadata(),
                preparation.Invocation)
        };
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
            ResultMetadata = outcome.ResultMetadata,
            Notices = outcome.Notices ?? []
        };

    /// <summary>Phases 1-5: prepare, immediate outcomes, serial admission, interruption and the permission checkpoint.</summary>
    private async Task<AdmissionResult> AdmitGroupAsync(
        InvocationGroup group,
        InvocationIdentity[] identities,
        InvocationCatalog catalog,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        var calls = group.Calls;
        var planOriginated = group.ParentInvocation is not null;

        // Collapsing recovery (groups under a parent only): a group that names collapsed capabilities activates them
        // once each and starts nothing. Excluded, unknown and ambiguous names never authorize an activation.
        if (planOriginated &&
            await RecoverCollapsedAsync(group, identities, catalog, runConfig, agentContext, cancellationToken)
                .ConfigureAwait(false) is { } replan)
            return new AdmissionResult(BuildReplanNotRun(group, replan), BodiesToRun: false, replan);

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

            if (planOriginated && !string.IsNullOrEmpty(calls[i].Name) && _groupExclusions.Contains(calls[i].Name))
            {
                preparations[i] = FunctionExecutionCore.CreatePreparationRejection(
                    calls[i], invocation, catalog.Find(calls[i].Name), toolharnessName: null, callType: null,
                    new ValidationError
                    {
                        ErrorCode = ExcludedToolCode,
                        ErrorMessage = $"'{calls[i].Name}' cannot be called from a plan."
                    });
                continue;
            }

            preparations[i] = _core.PrepareFunction(
                calls[i],
                catalog,
                runConfig,
                agentContext,
                invocation,
                derivedPlanInput: planOriginated,
                cancellationToken);
            if (preparations[i].ImmediateOutcome is { ShouldTerminate: true } terminated)
                preparationInterruption = terminated;
        }

        var view = PublishGroupView(group, identities, preparations);

        // Phases 3-4: serial admission in group order. An admission that ends the execution starts no body.
        for (var index = 0; index < preparations.Length; index++)
        {
            // A function that left the catalog after capture is never admitted.
            if (preparations[index].ImmediateOutcome is null && catalog.IsRevoked(preparations[index].Function?.Name))
            {
                preparations[index] = RevokedPreparation(preparations[index]);
                continue;
            }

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

        return new AdmissionResult(preparations, bodiesToRun, Replan: null, view);
    }

    /// <summary>
    /// Decides whether the group names collapsed capabilities and, when it does, performs every needed activation
    /// once (deduplicated across the group, in ordinal order) through the ordinary activation lifecycle.
    /// Returns null when no call needs an activation.
    /// </summary>
    private async Task<ReplanRequiredInfo?> RecoverCollapsedAsync(
        InvocationGroup group,
        InvocationIdentity[] identities,
        InvocationCatalog catalog,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        var container = _core.FindMiddleware<ContainerMiddleware>();
        if (container is null || !container.IsEnabled)
            return null;

        var context = agentContext.AsBeforeToolExecution(
            new ChatMessage(ChatRole.Assistant, []), group.Calls, runConfig);
        var state = context.GetMiddlewareState<ContainerMiddlewareState>() ?? new ContainerMiddlewareState();
        var plan = container.PlanExpansion(
            group.Calls,
            state,
            runConfig,
            new ContainerGroupScope(catalog.Contains, _groupExclusions.Contains));

        // A capability the thread already expanded needs no activation; its calls are ordinary calls.
        var needed = plan.ContainersToExpand
            .Where(name => !state.ExpandedContainers.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (needed.Length == 0)
            return null;

        var activations = new List<ActivationOutcome>(needed.Length);
        foreach (var name in needed)
        {
            var failure = await container.ActivateContainerAsync(context, plan, name, cancellationToken)
                .ConfigureAwait(false);
            activations.Add(failure is null
                ? new ActivationOutcome(name, ActivationStatus.Activated)
                : new ActivationOutcome(name, ActivationStatus.Failed, failure));
        }

        var affected = new List<ReplanAffectedCall>();
        for (var i = 0; i < group.Calls.Count; i++)
        {
            var call = group.Calls[i];
            if (!plan.ActivationCalls.TryGetValue(call.CallId, out var capability) || !needed.Contains(capability))
                continue;
            var hidden = plan.RecoveredCalls.TryGetValue(call.CallId, out var recovery) &&
                         recovery.Type == RecoveryType.HiddenItem;
            affected.Add(new ReplanAffectedCall(
                identities[i], call.CallId, call.Name, capability,
                hidden ? ReplanTargetKind.HiddenTool : ReplanTargetKind.ActivationCapability));
        }

        return new ReplanRequiredInfo { AffectedCalls = affected, Activations = activations };
    }

    /// <summary>Every call of a replan-required group becomes a typed not-run outcome; no call started.</summary>
    private static FunctionExecutionPreparation[] BuildReplanNotRun(InvocationGroup group, ReplanRequiredInfo replan)
    {
        var preparations = new FunctionExecutionPreparation[group.Calls.Count];
        for (var i = 0; i < preparations.Length; i++)
        {
            var call = group.Calls[i];
            var invocation = new ToolInvocationInfo(call.CallId, call.Name, i);
            var affected = replan.AffectedCalls.FirstOrDefault(a => a.CallId == call.CallId);
            string message;
            if (affected is null)
            {
                message = "Not run: replan_required. Other calls of this group need a new plan; send this call again " +
                          "with the new plan.";
            }
            else
            {
                var activation = replan.Activations.First(a => a.Capability == affected.Capability);
                message = activation.Status == ActivationStatus.Activated
                    ? $"Not run: replan_required. '{affected.Capability}' is now activated for '{call.Name}'. " +
                      "Write a new plan using the revealed schema."
                    : $"Not run: replan_required. '{affected.Capability}' could not be activated for '{call.Name}' " +
                      $"({activation.ReasonCode}).";
            }

            preparations[i] = new FunctionExecutionPreparation(
                call,
                invocation,
                Function: null,
                Arguments: new Dictionary<string, object?>(),
                ResolvedInvocation: null,
                AuthorityStamp: null,
                BeforeFunctionContext: null,
                ImmediateOutcome: new FunctionExecutionOutcome(
                    call.CallId,
                    call.Name,
                    Function: null,
                    message,
                    ToolResultPayload.FromResult(message),
                    Exception: null,
                    FunctionInvocationOutcome.ShortCircuited(ReplanRequiredCode),
                    FunctionBodySettlement.NotStarted,
                    ShouldTerminate: false,
                    ToolHarnessName: null,
                    CallType: null,
                    new ToolResultMetadata(),
                    invocation),
                ToolHarnessName: null,
                CallType: null);
        }

        return preparations;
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
