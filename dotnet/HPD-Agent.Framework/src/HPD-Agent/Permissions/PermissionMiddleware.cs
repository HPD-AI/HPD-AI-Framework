using System.Text.Json;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Permissions;

/// <summary>The framework-owned gate for every governed function invocation.</summary>
public sealed class PermissionMiddleware : IAgentMiddleware
{
    internal const string DefaultPolicyId = "hpd.permission.default.v1";
    private readonly string _source;
    private readonly string? _stableAgentId;
    private readonly string _agentId;

    internal PermissionMiddleware(string? agentId = null, string? agentName = null, string? middlewareName = null,
        IPermissionDescriptorCatalog? descriptorCatalog = null,
        AuthorizationMode authorizationMode = AuthorizationMode.Enforce)
    {
        if (!Enum.IsDefined(authorizationMode)) throw new ArgumentOutOfRangeException(nameof(authorizationMode));
        _stableAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId;
        _agentId = _stableAgentId ?? agentName ?? "Agent";
        _source = middlewareName ?? "PermissionMiddleware";
        PermissionValidation.Text(_source, 256, "PermissionRequestInvalid", required: true);
        Mode = authorizationMode;
        Decider = new(descriptorCatalog ?? PermissionDescriptorComposition.CreateCatalog(), authorizationMode);
    }

    internal AuthorizationMode Mode { get; }

    internal PermissionDecider Decider { get; }

    public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
    {
        if (context.Function is null ||
            PermissionBindingResolver.IsPermissionExemptContainer(context.Function))
        {
            context.PermissionRequired = false;
            return;
        }
        var result = await AuthorizeCallAsync(context, context.ResolvedFunction
            ?? throw new InvalidOperationException("Permission binding was not resolved before admission."), context.CallId,
            context.Arguments, context.InvocationMode, context.RunConfig, cancellationToken).ConfigureAwait(false);
        context.PermissionRequired = result is not Invoke { Grant: null };
        switch (result)
        {
            case Invoke invoke:
                context.PermissionGrant = invoke.Grant;
                break;
            case Reject reject:
                context.Block(FunctionInvocationOutcome.Denied(reject.ReasonCode), reject.Result);
                context.UpdateState(state => state with { IsTerminated = true, TerminationReason = "permission_denied" });
                context.EventFlows?.InterruptFlow(context.CallId);
                await context.PublishAsync(new InterruptionHandledEvent(context.CallId,
                    reject.Result, InterruptionSource.Middleware), cancellationToken).ConfigureAwait(false);
                break;
            case ContinueAfterFeedback feedback:
                // The model gets the denial and the turn continues: the call is denied, the turn is not terminated.
                context.Block(FunctionInvocationOutcome.Denied(feedback.ReasonCode), feedback.Result);
                break;
        }
    }

    internal async ValueTask<CallDisposition> AuthorizeCallAsync(HookContext context, ResolvedFunction resolvedFunction,
        string callId, IReadOnlyDictionary<string, object?> arguments, ResolvedFunctionInvocation? invocation,
        AgentRunConfig runConfig, CancellationToken cancellationToken)
    {
        // One shared instance serves every agent in the runtime: identity comes from the calling agent.
        var stableAgentId = string.IsNullOrWhiteSpace(context.RuntimeOptions?.AgentId) ? _stableAgentId : context.RuntimeOptions!.AgentId;
        var agentId = stableAgentId ?? context.Base.AgentName ?? _agentId;
        var function = resolvedFunction.Function;
        if (resolvedFunction.Permission is not { } binding) return new Invoke(null);
        var originalDeclaration = ResolveDeclaration(function, invocation?.Action);
        if (context.Thread is null || context.Base.ThreadEvents is null)
            throw new InvalidOperationException("PermissionJournalUnavailable: governed calls require a durable thread publisher.");
        var prepared = invocation ?? new ResolvedFunctionInvocation
        {
            Mode = AgentInvocationMode.Synchronous, Policy = AgentInvocationModePolicy.SynchronousOnly,
            Handling = AgentInvocationModeHandling.Runtime,
            InputContractKind = function.HPDOptions.InputContractKind,
            IngressProvenance = FunctionArgumentIngressProvenance.Canonicalized
        };
        var canonical = Canonicalize(arguments);
        var verdict = await Decider.DecideAsync(new()
        {
            CallId = callId, AgentId = agentId, StableAgentId = stableAgentId, Source = _source, Domain = PermissionDomains.ToolExecution,
            Function = function, Binding = binding, Action = invocation?.Action, Arguments = canonical, RunConfig = runConfig,
            Invocation = prepared, Approval = RunSections.Security.Resolve(context.AgentConfig?.Security, runConfig).Approval,
        }, new Scene(context, callId), cancellationToken).ConfigureAwait(false);
        if (verdict.Allowed)
            return new Invoke(new FunctionPermissionGrant
            {
                RequestId = verdict.RequestId, CallId = callId, FunctionName = function.Name,
                Action = verdict.Key.Action, Key = verdict.Key, ChoiceId = verdict.ChoiceId, Source = verdict.Source, GrantedAt = DateTimeOffset.UtcNow,
                Authority = new()
                {
                    CanonicalArguments = canonical, Declaration = originalDeclaration,
                    PolicyDescriptorId = verdict.Key.PolicyDescriptorId,
                    Mode = prepared.Mode, InvocationPolicy = prepared.Policy,
                    InvocationHandling = prepared.Handling,
                    ContractFingerprint = function.ContractDescriptor?.CanonicalSchemaFingerprint
                }
            });
        var result = verdict.Reason ?? "Permission denied by user.";
        var reasonCode = verdict.Source == PermissionGrantSource.FrameworkDecision
            ? "PermissionPersistenceUnavailable" : "permission_denied";
        return verdict.DeniedBehavior == PermissionDeniedBehavior.ReturnToModel
            ? new ContinueAfterFeedback(result, reasonCode) : new Reject(result, reasonCode);
    }

    /// <summary>A call that is not running yet: what is remembered is saved before its body starts.</summary>
    private sealed class Scene(HookContext context, string callId) : IPermissionScene
    {
        public IServiceProvider? Services => context.Services;
        public IRuntimeCapabilityRegistry? RuntimeCapabilities => context.RuntimeCapabilities;
        public bool CanRemember => context.Session?.Store is not null;
        public PermissionDecisionStateData Remembered => PermissionDecisionIndex.ReadFrom(context);
        public void Remember(PermissionDecisionRecord record)
        {
            PermissionDecisionIndex.WriteTo(context, record);
            PermissionStateCheckpoint.MarkPending(context.Base);
        }
        public async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken) => await context.PublishAsync(evt, cancellationToken).ConfigureAwait(false);
        public Task<PermissionResponseEvent> RequestAsync(PermissionRequestEvent request, CancellationToken cancellationToken) =>
            context.Base.RequestAsync<PermissionRequestEvent, PermissionResponseEvent>(request, null, cancellationToken);
        public ValueTask<ApprovalWaitSignal.Wait?> WaitAsync() => context.Base.ApprovalWaits.EnterAsync((context as BeforeFunctionContext)?.Group.Current.Identity.Plan?.PlanId, callId);
    }

    /// <summary>
    /// Resolves the permission binding of one call. One shared instance serves every agent in the runtime, so
    /// the definition overrides come from the calling agent's definition.
    /// </summary>
    internal ResolvedFunction ResolveFunction(
        AIFunction function,
        ResolvedFunctionInvocation? invocation,
        AgentRunConfig config,
        AgentConfig? agentConfig) =>
        PermissionBindingResolver.Resolve(function, invocation, config, agentConfig?.Security);

    private static AIFunctionPermissionDeclaration? ResolveDeclaration(AIFunction function, string? action) =>
        PermissionBindingResolver.ResolveDeclaration(function, action);

    private static JsonElement Canonicalize(IReadOnlyDictionary<string, object?> arguments) => JsonSerializer.SerializeToElement(
        arguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal), HPDJsonContext.Default.DictionaryStringObject);
}
