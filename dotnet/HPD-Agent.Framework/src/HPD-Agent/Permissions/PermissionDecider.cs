using System.Text.Json;
using HPD.Agent.Middleware;

namespace HPD.Agent.Permissions;

/// <summary>What a permission decision is about: a call before it runs, or something a running call is about to do.</summary>
internal sealed record PermissionMatter
{
    public required string CallId { get; init; }
    public required string AgentId { get; init; }
    /// <summary>The agent's lasting identity. Without one nothing is remembered.</summary>
    public required string? StableAgentId { get; init; }
    public required string Source { get; init; }
    public required string Domain { get; init; }
    public required HPDAIFunctionFactory.HPDAIFunction Function { get; init; }
    public required AIFunctionPermissionBinding Binding { get; init; }
    public required ResolvedFunctionInvocation Invocation { get; init; }
    public required string? Action { get; init; }
    public required JsonElement Arguments { get; init; }
    public required AgentRunConfig RunConfig { get; init; }
    public required AgentApprovalPolicy Approval { get; init; }
}

/// <summary>Where a decision is taken: how it is asked, told and remembered there.</summary>
internal interface IPermissionScene
{
    IServiceProvider? Services { get; }
    IRuntimeCapabilityRegistry? RuntimeCapabilities { get; }
    /// <summary>Whether what is allowed for good can be kept.</summary>
    bool CanRemember { get; }
    PermissionDecisionStateData Remembered { get; }
    void Remember(PermissionDecisionRecord record);
    ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken);
    Task<PermissionResponseEvent> RequestAsync(PermissionRequestEvent request, CancellationToken cancellationToken);
    /// <summary>Tells the plan of the call that it waits for a person.</summary>
    ValueTask<ApprovalWaitSignal.Wait?> WaitAsync();
}

/// <summary>What was decided, and by whom.</summary>
internal sealed record PermissionVerdict(string RequestId, PermissionDecisionKey Key, PermissionDecisionKind Kind, string? ChoiceId, PermissionGrantSource Source,
    string? Reason, PermissionDeniedBehavior DeniedBehavior)
{
    public bool Allowed => Kind == PermissionDecisionKind.Allow;
}

/// <summary>
/// Decides by policy, by what was allowed before, by the host's approval setting, and by asking a person, in this order. The one path of every permission:
/// <see cref="PermissionMiddleware"/> takes it before a call, and <see cref="FunctionExecutionContext.AskPermissionAsync"/> during one.
/// </summary>
internal sealed class PermissionDecider(IPermissionDescriptorCatalog catalog, AuthorizationMode mode)
{
    internal async ValueTask<PermissionVerdict> DecideAsync(PermissionMatter matter, IPermissionScene scene, CancellationToken cancellationToken)
    {
        var (function, binding, callId) = (matter.Function, matter.Binding, matter.CallId);
        PermissionValidation.Text(binding.Authority, 512, "PermissionBindingConflict", required: true);
        PermissionValidation.Text(binding.PolicyDescriptorId, 512, "PermissionPolicyMissing", required: true);
        var permissionId = Guid.NewGuid().ToString("N");
        PermissionValidation.Text(permissionId, 128, "PermissionRequestInvalid", required: true);
        PermissionValidation.Text(callId, 256, "PermissionRequestInvalid", required: true);
        var policyVersion = binding.PolicyDescriptorId == PermissionMiddleware.DefaultPolicyId
            ? "1"
            : catalog.TryGet(binding.PolicyDescriptorId!, out var registeredDescriptor)
                ? registeredDescriptor.SemanticVersion : null;
        var contractFingerprint = function.ContractDescriptor?.CanonicalSchemaFingerprint;
        var sourceIdentity = function.AdditionalProperties.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey, out var capability) &&
            capability is HPDCapabilityMetadata capabilityMetadata && !string.IsNullOrWhiteSpace(capabilityMetadata.Id.Value)
                ? capabilityMetadata.Id.Value : "function";
        if (function.HPDOptions.PermissionSourceRevision is { Length: > 0 } revision)
            sourceIdentity = PermissionRecordIdentity.SourceIdentity(sourceIdentity, revision);
        var functionIdentity = function.Name;
        var preparedInvocation = matter.Invocation;
        var scope = !string.IsNullOrWhiteSpace(policyVersion) && !string.IsNullOrWhiteSpace(contractFingerprint)
            ? new PermissionDecisionScope(sourceIdentity, functionIdentity, contractFingerprint, policyVersion,
                preparedInvocation.Mode, preparedInvocation.InputContractKind,
                preparedInvocation.InputValidation, preparedInvocation.IngressProvenance)
            : null;
        var key = new PermissionDecisionKey(matter.AgentId, binding.Authority, matter.Action, binding.PolicyDescriptorId!)
        { Scope = scope };
        var canonical = matter.Arguments;
        var source = PermissionGrantSource.PolicyDecision;
        PermissionPolicyResult evaluation;
        IPermissionPolicy? policy = null;
        PermissionEvaluationContext? evaluationContext = null;
        var input = new PreparedPermissionInput(canonical, preparedInvocation);
        if (mode == AuthorizationMode.Bypass)
        {
            evaluation = new() { Outcome = new PermissionAllow() };
            source = PermissionGrantSource.HostBypass;
        }
        else
        {
            if (binding.PolicyDescriptorId == PermissionMiddleware.DefaultPolicyId)
                evaluation = DefaultResult();
            else
            {
                if (!catalog.TryGet(binding.PolicyDescriptorId!, out var descriptor))
                    throw new InvalidOperationException($"PermissionPolicyMissing: {binding.PolicyDescriptorId}");
                var services = scene.Services ?? throw new InvalidOperationException("Permission policy requires invocation services.");
                policy = descriptor.PolicyFactory(services);
                evaluationContext = new()
                {
                    FunctionName = function.Name, Action = matter.Action, CallId = callId,
                    Authority = binding.Authority, Input = input, RunConfig = matter.RunConfig, Services = services,
                    RuntimeCapabilities = scene.RuntimeCapabilities,
                    ComponentConfig = matter.RunConfig.HarnessConfiguration?.ForOwner(
                        function.AdditionalProperties?.TryGetValue(HPDCapabilityMetadata.AdditionalPropertiesKey, out var metadata) == true &&
                        metadata is HPDCapabilityMetadata { OwnerHarnessIdentity: { Length: > 0 } owner } ? owner : null)
                };
                evaluation = await policy.EvaluateAsync(input, evaluationContext, cancellationToken).ConfigureAwait(false);
            }
            PermissionValidation.Validate(evaluation, policy);
            await scene.PublishAsync(new PermissionEvaluatedEvent(permissionId, callId, matter.AgentId,
                matter.Domain, key.Authority, key.Action, key.PolicyDescriptorId,
                evaluation.Outcome switch { PermissionAllow => "Allow", PermissionDeny => "Deny", _ => "Ask" }), cancellationToken).ConfigureAwait(false);
        }
        if (evaluation.Outcome is PermissionDeny deny)
            return await Resolve(PermissionDecisionKind.Deny, null, PermissionGrantSource.PolicyDecision,
                deny.Reason, deny.DeniedBehavior).ConfigureAwait(false);
        if (evaluation.Outcome is PermissionAllow)
            return await Resolve(PermissionDecisionKind.Allow, null, source).ConfigureAwait(false);
        var ask = (PermissionAsk)evaluation.Outcome;
        if (matter.StableAgentId is not null && scope is not null)
        {
            var available = scene.Remembered;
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
        PersistenceUnavailableReason? unavailable = matter.StableAgentId is null ? PersistenceUnavailableReason.NoStableAgentId
            : !scene.CanRemember ? PersistenceUnavailableReason.NoSessionStore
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
            _ = PermissionDecisionIndex.Apply(scene.Remembered, candidate);
            candidates.Add(choice.Id, candidate);
        }
        if (!choices.Any(choice => choice.Kind == PermissionDecisionKind.Allow))
        {
            return await Resolve(PermissionDecisionKind.Deny, null, PermissionGrantSource.FrameworkDecision,
                "PermissionPersistenceUnavailable: reusable approval is unavailable.",
                PermissionDeniedBehavior.ReturnToModel).ConfigureAwait(false);
        }
        if (matter.Approval == AgentApprovalPolicy.AutoApprove)
            return await Resolve(PermissionDecisionKind.Allow, null, PermissionGrantSource.HostAutoApprove).ConfigureAwait(false);
        PermissionDeniedBehavior? deniedBehaviorOverride = null;
        // A call of a plan tells the plan it is waiting (the plan's deadline does not run during an approval wait), and that it is not.
        var wait = await scene.WaitAsync().ConfigureAwait(false);
        PermissionChoice selected;
        PermissionGrantSource resolutionSource;
        string? feedback;
        try
        {
            var request = new PermissionRequestEvent(
                permissionId, callId, matter.Source, matter.Domain, key.Authority, key.Action,
                ask.Resource, ask.Reason, ask.Risk, choices, evaluation.Evidence, unavailable,
                function.Name, canonical.Clone())
            {
                Invocation = new PermissionInvocationFacts(preparedInvocation.Mode,
                    preparedInvocation.InputContractKind, preparedInvocation.InputValidation,
                    preparedInvocation.IngressProvenance)
            };
            (selected, resolutionSource, feedback) = await AskAsync(request, () => scene.RequestAsync(request, wait?.Token ?? CancellationToken.None)).ConfigureAwait(false);
            // The plan this call belongs to ended while the request was pending: only the call is refused (the turn goes on).
            if (resolutionSource == PermissionGrantSource.Cancelled && wait is not null && wait.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                (feedback, deniedBehaviorOverride) = ("Permission request was cancelled: the plan ended.", PermissionDeniedBehavior.ReturnToModel);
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

        async ValueTask<PermissionVerdict> Resolve(PermissionDecisionKind decision, string? choiceId,
            PermissionGrantSource decisionSource, string? reason = null,
            PermissionDeniedBehavior deniedBehavior = PermissionDeniedBehavior.InterruptTurn,
            PermissionDecisionRecord? record = null)
        {
            var token = decisionSource is PermissionGrantSource.Cancelled or PermissionGrantSource.TimedOut
                ? CancellationToken.None : cancellationToken;
            await scene.PublishAsync(new PermissionResolvedEvent(permissionId, callId, matter.AgentId,
                matter.Domain, key.Authority, key.Action, key.PolicyDescriptorId,
                (evaluation.Outcome as PermissionAsk)?.Resource, decision, choiceId, decisionSource,
                decision == PermissionDecisionKind.Allow ? null : reason ?? "Permission denied."), token).ConfigureAwait(false);
            if (record is not null) scene.Remember(record);
            return new(permissionId, key, decision, choiceId, decisionSource, decision == PermissionDecisionKind.Allow ? null : reason, deniedBehavior);
        }
    }

    /// <summary>Puts one question to whoever the host has. That nobody answered in time, or that there is nothing left to answer, is a no.</summary>
    internal static async ValueTask<(PermissionChoice Choice, PermissionGrantSource Source, string? Feedback)> AskAsync(PermissionRequestEvent request, Func<Task<PermissionResponseEvent>> ask)
    {
        try
        {
            var response = await ask().ConfigureAwait(false);
            PermissionValidation.ValidateResponse(request, response);
            return (request.Choices.Single(choice => choice.Id == response.ChoiceId), PermissionGrantSource.UserDecision, response.Feedback);
        }
        catch (TimeoutException) { return (No(), PermissionGrantSource.TimedOut, "Permission request timed out."); }
        catch (OperationCanceledException) { return (No(), PermissionGrantSource.Cancelled, "Permission request was cancelled."); }

        PermissionChoice No() => request.Choices.First(static choice => choice.Kind == PermissionDecisionKind.Deny);
    }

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
