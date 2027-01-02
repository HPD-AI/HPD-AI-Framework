using System.Text.Json;
using HPD.Agent.Permissions;

namespace HPD.Agent.Middleware;

public sealed partial class FunctionExecutionContext
{
    /// <summary>
    /// Asks whether something may be done that only became known while the function runs: what a page is about to send, a file that is about to be replaced. The function declares it with
    /// <see cref="AsksPermissionAttribute"/>, and it is decided as every other permission: by the policy, by what was allowed for good before, by the approval setting, and by a person.
    /// A no does not end the turn: the function says what it did not do.
    /// </summary>
    /// <param name="authority">What is asked for, as the function declares it.</param>
    /// <param name="matter">What is about to be done. The policy reads it, and the person is shown it.</param>
    /// <param name="cancellationToken">There is nothing left to decide. The question is taken back, and the reply is a no.</param>
    /// <exception cref="InvalidOperationException">The function does not declare <paramref name="authority"/>.</exception>
    public async ValueTask<PermissionReply> AskPermissionAsync(string authority, JsonElement matter, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authority);
        var function = _function as HPDAIFunctionFactory.HPDAIFunction
            ?? throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: register a normalized function.");
        if (PermissionBindingResolver.ResolveAsked(function, authority, RunConfig, _parentConfig?.Security) is not { } binding)
            return new(true, PermissionGrantSource.PolicyDecision);
        var decider = _decider ?? throw new InvalidOperationException("PermissionMiddlewareMissing: a call that asks for permission has no framework gate.");
        if (EventCoordinator is null) return new(false, PermissionGrantSource.FrameworkDecision, "There is nobody who could be asked.");
        // The same identity as the middleware takes, so that what was allowed is found again.
        var agent = _admission?.RuntimeOptions?.AgentId is { } lasting && !string.IsNullOrWhiteSpace(lasting) ? lasting : string.IsNullOrWhiteSpace(AgentId) ? null : AgentId;
        var verdict = await decider.DecideAsync(new()
        {
            CallId = CallId, AgentId = agent ?? AgentName, StableAgentId = agent,
            Source = nameof(FunctionExecutionContext), Domain = PermissionDomains.DuringCall, Function = function, Binding = binding, Action = ResolvedAction,
            Arguments = matter.Clone(), RunConfig = RunConfig, Approval = EffectiveSecurity.Approval,
            Invocation = InvocationMode ?? new()
            {
                Mode = AgentInvocationMode.Synchronous, Policy = AgentInvocationModePolicy.SynchronousOnly, Handling = AgentInvocationModeHandling.Runtime,
                InputContractKind = function.HPDOptions.InputContractKind, IngressProvenance = FunctionArgumentIngressProvenance.Canonicalized,
            },
        }, new AskingScene(this, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new(verdict.Allowed, verdict.Source, verdict.Reason);
    }

    /// <summary>A call that runs: what is remembered counts at once, and is saved with the turn. An operation that outlives its call remembers nothing.</summary>
    private sealed class AskingScene(FunctionExecutionContext context, CancellationToken call) : IPermissionScene
    {
        public IServiceProvider? Services => context.Services;
        public IRuntimeCapabilityRegistry? RuntimeCapabilities => context.RuntimeCapabilities;
        public bool CanRemember => context._admission?.Session?.Store is not null;
        public PermissionDecisionStateData Remembered => context._admission is { } admission ? PermissionDecisionIndex.ReadFrom(admission)
            : context.Analyze(static state => PermissionDecisionIndex.Available(state.MiddlewareState.GetState<PermissionDecisionStateData>(PermissionDecisionIndex.StateKey)));
        public void Remember(PermissionDecisionRecord record) => PermissionDecisionIndex.WriteTo(context._admission!, record);
        public async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken) => await context.PublishAsync(evt, cancellationToken).ConfigureAwait(false);
        public async Task<PermissionResponseEvent> RequestAsync(PermissionRequestEvent request, CancellationToken cancellationToken)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(call, cancellationToken);
            return await context.RequestAsync<PermissionRequestEvent, PermissionResponseEvent>(request, either.Token).ConfigureAwait(false);
        }
        public ValueTask<ApprovalWaitSignal.Wait?> WaitAsync() => context._admission?.Base.ApprovalWaits.EnterAsync(context.InvocationIdentity.Plan?.PlanId, context.CallId) ?? default;
    }
}
