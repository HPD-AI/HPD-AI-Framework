using System.Text.Json;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Permissions;

/// <summary>The framework-owned gate for every governed function invocation.</summary>
public sealed class PermissionMiddleware : IAgentMiddleware
{
    internal const string DefaultPolicyId = "hpd.permission.default.v1";
    private readonly IPermissionDescriptorCatalog _catalog;
    private readonly string _source;
    private readonly string? _stableAgentId;
    private readonly string _agentId;
    private readonly AuthorizationMode _mode;

    internal PermissionMiddleware(string? agentId = null, string? agentName = null, string? middlewareName = null,
        IPermissionDescriptorCatalog? descriptorCatalog = null,
        AuthorizationMode authorizationMode = AuthorizationMode.Enforce)
    {
        if (!Enum.IsDefined(authorizationMode)) throw new ArgumentOutOfRangeException(nameof(authorizationMode));
        _stableAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId;
        _agentId = _stableAgentId ?? agentName ?? "Agent";
        _source = middlewareName ?? "PermissionMiddleware";
        PermissionValidation.Text(_source, 256, "PermissionRequestInvalid", required: true);
        _catalog = descriptorCatalog ?? PermissionDescriptorComposition.CreateCatalog();
        _mode = authorizationMode;
    }

    internal AuthorizationMode Mode => _mode;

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
        PermissionValidation.Text(binding.Authority, 512, "PermissionBindingConflict", required: true);
        PermissionValidation.Text(binding.PolicyDescriptorId, 512, "PermissionPolicyMissing", required: true);
        var permissionId = Guid.NewGuid().ToString("N");
        PermissionValidation.Text(permissionId, 128, "PermissionRequestInvalid", required: true);
        PermissionValidation.Text(callId, 256, "PermissionRequestInvalid", required: true);
        var policyVersion = binding.PolicyDescriptorId == DefaultPolicyId
            ? "1"
            : _catalog.TryGet(binding.PolicyDescriptorId!, out var registeredDescriptor)
                ? registeredDescriptor.SemanticVersion : null;
        var contractFingerprint = function.ContractDescriptor?.CanonicalSchemaFingerprint;
        var sourceIdentity = function.AdditionalProperties.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey, out var capability) &&
            capability is HPDCapabilityMetadata capabilityMetadata && !string.IsNullOrWhiteSpace(capabilityMetadata.Id.Value)
                ? capabilityMetadata.Id.Value : "function";
        if (function.HPDOptions.PermissionSourceRevision is { Length: > 0 } revision)
            sourceIdentity = PermissionRecordIdentity.SourceIdentity(sourceIdentity, revision);
        var functionIdentity = function.Name;
        var preparedInvocation = invocation ?? new ResolvedFunctionInvocation
        {
            Mode = AgentInvocationMode.Synchronous, Policy = AgentInvocationModePolicy.SynchronousOnly,
            Handling = AgentInvocationModeHandling.Runtime,
            InputContractKind = function.HPDOptions.InputContractKind,
            IngressProvenance = FunctionArgumentIngressProvenance.Canonicalized
        };
        var scope = !string.IsNullOrWhiteSpace(policyVersion) && !string.IsNullOrWhiteSpace(contractFingerprint)
            ? new PermissionDecisionScope(sourceIdentity, functionIdentity, contractFingerprint, policyVersion,
                preparedInvocation.Mode, preparedInvocation.InputContractKind,
                preparedInvocation.InputValidation, preparedInvocation.IngressProvenance)
            : null;
        var key = new PermissionDecisionKey(agentId, binding.Authority, invocation?.Action, binding.PolicyDescriptorId!)
        { Scope = scope };
        var canonical = Canonicalize(arguments);
        var source = PermissionGrantSource.PolicyDecision;
        PermissionPolicyResult evaluation;
        IPermissionPolicy? policy = null;
        PermissionEvaluationContext? evaluationContext = null;
        var input = new PreparedPermissionInput(canonical, preparedInvocation);
        if (_mode == AuthorizationMode.Bypass)
        {
            evaluation = new() { Outcome = new PermissionAllow() };
            source = PermissionGrantSource.HostBypass;
        }
        else
        {
            if (binding.PolicyDescriptorId == DefaultPolicyId)
                evaluation = DefaultResult();
            else
            {
                if (!_catalog.TryGet(binding.PolicyDescriptorId!, out var descriptor))
                    throw new InvalidOperationException($"PermissionPolicyMissing: {binding.PolicyDescriptorId}");
                var services = context.Services ?? throw new InvalidOperationException("Permission policy requires invocation services.");
                policy = descriptor.PolicyFactory(services);
                evaluationContext = new()
                {
                    FunctionName = function.Name, Action = invocation?.Action, CallId = callId,
                    Authority = binding.Authority, Input = input, RunConfig = runConfig, Services = services,
                    RuntimeCapabilities = context.RuntimeCapabilities,
                    ComponentConfig = runConfig.HarnessConfiguration?.ForOwner(
                        function.AdditionalProperties?.TryGetValue(HPDCapabilityMetadata.AdditionalPropertiesKey, out var metadata) == true &&
                        metadata is HPDCapabilityMetadata { OwnerHarnessIdentity: { Length: > 0 } owner } ? owner : null)
                };
                evaluation = await policy.EvaluateAsync(input, evaluationContext, cancellationToken).ConfigureAwait(false);
            }
            PermissionValidation.Validate(evaluation, policy);
            await context.PublishAsync(new PermissionEvaluatedEvent(permissionId, callId, agentId,
                PermissionDomains.ToolExecution, key.Authority, key.Action, key.PolicyDescriptorId,
                evaluation.Outcome switch { PermissionAllow => "Allow", PermissionDeny => "Deny", _ => "Ask" }), cancellationToken).ConfigureAwait(false);
        }
        if (evaluation.Outcome is PermissionDeny deny)
            return await Resolve(PermissionDecisionKind.Deny, null, PermissionGrantSource.PolicyDecision,
                deny.Reason, deny.DeniedBehavior).ConfigureAwait(false);
        if (evaluation.Outcome is PermissionAllow)
            return await Resolve(PermissionDecisionKind.Allow, null, source).ConfigureAwait(false);
        var ask = (PermissionAsk)evaluation.Outcome;
        if (stableAgentId is not null && scope is not null)
        {
            var available = ReadState(context);
            foreach (var record in available.Decisions.Where(record => record.Key == key))
            {
                var matches = record.Persistence == PermissionPersistenceKind.Session;
                if (!matches && policy is IValidatedPermissionRulePolicy rules && evaluationContext is not null)
                {
                    try { matches = rules.MatchesStoredDecision(input, evaluationContext, record); }
                    catch (Exception) { matches = false; }
                }
                if (matches) return await Resolve(PermissionDecisionKind.Allow, null, PermissionGrantSource.StoredDecision).ConfigureAwait(false);
            }
        }
        var choices = ask.Choices.ToList();
        PersistenceUnavailableReason? unavailable = stableAgentId is null ? PersistenceUnavailableReason.NoStableAgentId
            : context.Session?.Store is null ? PersistenceUnavailableReason.NoSessionStore
            : string.IsNullOrWhiteSpace(policyVersion) ? PersistenceUnavailableReason.NoPolicyVersion
            : scope is null ? PersistenceUnavailableReason.NoContractIdentity : null;
        var candidates = new Dictionary<string, PermissionDecisionRecord>(StringComparer.Ordinal);
        foreach (var choice in ask.Choices)
        {
            if (evaluation.PersistenceByChoice is null ||
                !evaluation.PersistenceByChoice.TryGetValue(choice.Id, out var persistence)) continue;
            if (unavailable is not null)
            { choices.Remove(choice); continue; }
            var candidate = new PermissionDecisionRecord
            {
                RecordId = PermissionRecordIdentity.Create(key, persistence.Kind, persistence.RuleTypeId, persistence.CanonicalRule),
                RequestId = permissionId, Key = key, Persistence = persistence.Kind,
                RuleTypeId = persistence.RuleTypeId, CanonicalRule = persistence.CanonicalRule?.Clone(), CreatedAt = DateTimeOffset.UtcNow
            };
            _ = PermissionDecisionIndex.Apply(ReadState(context), candidate);
            candidates.Add(choice.Id, candidate);
        }
        if (!choices.Any(choice => choice.Kind == PermissionDecisionKind.Allow))
        {
            return await Resolve(PermissionDecisionKind.Deny, null, PermissionGrantSource.FrameworkDecision,
                "PermissionPersistenceUnavailable: reusable approval is unavailable.",
                PermissionDeniedBehavior.ReturnToModel).ConfigureAwait(false);
        }
        if (RunSections.Security.Resolve(context.AgentConfig?.Security, runConfig).Approval == AgentApprovalPolicy.AutoApprove)
            return await Resolve(PermissionDecisionKind.Allow, null, PermissionGrantSource.HostAutoApprove).ConfigureAwait(false);
        PermissionChoice selected;
        PermissionDeniedBehavior? deniedBehaviorOverride = null;
        string? feedback = null;
        var resolutionSource = PermissionGrantSource.UserDecision;
        // A call of a plan tells the plan it is waiting (the plan's deadline does not run during an approval wait), and that it is not.
        var wait = await context.Base.ApprovalWaits.EnterAsync((context as BeforeFunctionContext)?.Group.Current.Identity.Plan?.PlanId, callId).ConfigureAwait(false);
        try
        {
            var response = await context.Base.RequestAsync<PermissionRequestEvent, PermissionResponseEvent>(new(
                permissionId, callId, _source, PermissionDomains.ToolExecution, key.Authority, key.Action,
                ask.Resource, ask.Reason, ask.Risk, choices, evaluation.Evidence, unavailable,
                function.Name, canonical.Clone())
            {
                Invocation = new PermissionInvocationFacts(preparedInvocation.Mode,
                    preparedInvocation.InputContractKind, preparedInvocation.InputValidation,
                    preparedInvocation.IngressProvenance)
            }, null, wait?.Token ?? CancellationToken.None).ConfigureAwait(false);
            if (response.RequestId != permissionId || response.SourceName != _source)
                throw new InvalidOperationException("PermissionResponseUnbound: response does not own this request.");
            selected = choices.SingleOrDefault(choice => choice.Id == response.ChoiceId)
                ?? throw new InvalidOperationException("PermissionResponseUnbound: unknown choice.");
            PermissionValidation.Text(response.Feedback, 8192, "PermissionResponseUnbound");
            feedback = response.Feedback;
        }
        catch (TimeoutException)
        { selected = choices.First(choice => choice.Kind == PermissionDecisionKind.Deny); resolutionSource = PermissionGrantSource.TimedOut; feedback = "Permission request timed out."; }
        catch (OperationCanceledException)
        {
            // The plan this call belongs to ended while the request was pending: only the call is refused (the turn goes on).
            var planEnded = wait is not null && wait.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            selected = choices.First(choice => choice.Kind == PermissionDecisionKind.Deny); resolutionSource = PermissionGrantSource.Cancelled;
            feedback = planEnded ? "Permission request was cancelled: the plan ended." : "Permission request was cancelled.";
            if (planEnded) deniedBehaviorOverride = PermissionDeniedBehavior.ReturnToModel;
        }
        finally
        {
            if (wait is not null)
                await wait.DisposeAsync().ConfigureAwait(false);
        }
        PermissionDecisionRecord? candidateRecord = null;
        if (selected.Kind == PermissionDecisionKind.Allow && candidates.TryGetValue(selected.Id, out var candidateValue))
            candidateRecord = candidateValue;
        return await Resolve(selected.Kind, selected.Id, resolutionSource, feedback,
            deniedBehaviorOverride ?? selected.DeniedBehavior ?? PermissionDeniedBehavior.InterruptTurn, candidateRecord).ConfigureAwait(false);

        async ValueTask<CallDisposition> Resolve(PermissionDecisionKind decision, string? choiceId,
            PermissionGrantSource decisionSource, string? reason = null,
            PermissionDeniedBehavior deniedBehavior = PermissionDeniedBehavior.InterruptTurn,
            PermissionDecisionRecord? record = null)
        {
            var token = decisionSource is PermissionGrantSource.Cancelled or PermissionGrantSource.TimedOut
                ? CancellationToken.None : cancellationToken;
            await context.PublishAsync(new PermissionResolvedEvent(permissionId, callId, agentId,
                PermissionDomains.ToolExecution, key.Authority, key.Action, key.PolicyDescriptorId,
                (evaluation.Outcome as PermissionAsk)?.Resource, decision, choiceId, decisionSource,
                decision == PermissionDecisionKind.Allow ? null : reason ?? "Permission denied."), token).ConfigureAwait(false);
            if (record is not null)
            {
                context.UpdateState(state => state with
                {
                    MiddlewareState = state.MiddlewareState.SetState(PermissionDecisionIndex.StateKey,
                        PermissionDecisionIndex.Apply(state.MiddlewareState.GetState<PermissionDecisionStateData>(PermissionDecisionIndex.StateKey), record))
                });
                PermissionStateCheckpoint.MarkPending(context.Base);
            }
            if (decision == PermissionDecisionKind.Allow)
                return new Invoke(new FunctionPermissionGrant
                {
                    RequestId = permissionId, CallId = callId, FunctionName = function.Name,
                    Action = key.Action, Key = key, ChoiceId = choiceId, Source = decisionSource, GrantedAt = DateTimeOffset.UtcNow,
                    Authority = new()
                    {
                        CanonicalArguments = canonical, Declaration = originalDeclaration,
                        PolicyDescriptorId = key.PolicyDescriptorId,
                        Mode = input.Invocation.Mode, InvocationPolicy = input.Invocation.Policy,
                        InvocationHandling = input.Invocation.Handling,
                        ContractFingerprint = function.ContractDescriptor?.CanonicalSchemaFingerprint
                    }
                });
            var result = reason ?? "Permission denied by user.";
            var reasonCode = decisionSource == PermissionGrantSource.FrameworkDecision
                ? "PermissionPersistenceUnavailable" : "permission_denied";
            return deniedBehavior == PermissionDeniedBehavior.ReturnToModel
                ? new ContinueAfterFeedback(result, reasonCode) : new Reject(result, reasonCode);
        }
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

    private static PermissionDecisionStateData ReadState(HookContext context) => context.Analyze(state =>
        PermissionDecisionIndex.Available(state.MiddlewareState.GetState<PermissionDecisionStateData>(PermissionDecisionIndex.StateKey)));
    private static JsonElement Canonicalize(IReadOnlyDictionary<string, object?> arguments) => JsonSerializer.SerializeToElement(
        arguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal), HPDJsonContext.Default.DictionaryStringObject);
    private static PermissionPolicyResult DefaultResult() => new()
    {
        Outcome = new PermissionAsk(null, PermissionRisk.Medium, null,
        [new("allow_once", "Allow once", PermissionDecisionKind.Allow),
         new("allow_session", "Allow for this session", PermissionDecisionKind.Allow),
         new("deny_once", "Deny", PermissionDecisionKind.Deny),
         new("feedback", "Provide feedback", PermissionDecisionKind.Feedback, PermissionDeniedBehavior.ReturnToModel)]),
        PersistenceByChoice = new Dictionary<string, PermissionPersistenceProposal>
        { ["allow_session"] = new() { Kind = PermissionPersistenceKind.Session } }
    };
}
