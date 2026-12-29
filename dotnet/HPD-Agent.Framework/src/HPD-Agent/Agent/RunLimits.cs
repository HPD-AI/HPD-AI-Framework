using System.Collections.Immutable;
using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>
/// What one run was limited to, its security and environment settings, and where it works. Work the run causes keeps them: a run one of its functions starts, and
/// the turn that reports its background work. Only what takes something away is passed on: a run that approves everything by itself does not make
/// the runs it causes do so.
/// </summary>
internal sealed record RunLimits(AgentSecuritySettings? Security, EnvironmentSettings? Environment, RunPlace? Place = null)
{
    private static readonly AsyncLocal<Scope?> s_scope = new();

    /// <summary>The limits of the run whose function or background work is executing here, or null.</summary>
    internal static RunLimits? Current => s_scope.Value?.Limits;

    internal static RunLimits? Of(AgentRunConfig? run) =>
        run is { Security: null, Environment: null, Place: null } or null ? null : new RunLimits(run.Security, run.Environment, run.Place);

    /// <summary>What the run of execution <paramref name="threadExecutionId"/> was limited to, by the events of its thread, or null.</summary>
    internal static RunLimits? Of(IEnumerable<AgentEvent> events, string? threadExecutionId) =>
        threadExecutionId is not null &&
        events.OfType<MessageTurnStartedEvent>().LastOrDefault(turn => turn.ThreadExecutionId == threadExecutionId) is { } started
            ? Of(started) : null;

    private static RunLimits? Of(MessageTurnStartedEvent started) =>
        started is { Security: null, Environment: null, Place: null } ? null : new RunLimits(started.Security, started.Environment,
            started.Place is { } place
                ? new RunPlace(place.Environment ?? HPD.Environment.Contracts.EnvironmentPartNames.Default, place.Sandbox, started.SessionId, Follows: false)
                : null);

    /// <summary>
    /// Makes the limits of <paramref name="run"/> current until the result is disposed. After that they are gone also for whatever still runs
    /// from there: a loop that a function happened to start for the whole application must not keep the limits of that one run.
    /// </summary>
    internal static IDisposable Enter(AgentRunConfig? run) => new Scope(Of(run));

    /// <summary>
    /// Takes away from <paramref name="run"/> what these limits do not allow. What the run says itself still holds where it is stricter, and
    /// nothing here gives an agent more than <paramref name="definition"/> does.
    /// </summary>
    internal void ApplyTo(AgentRunConfig run, AgentSecuritySettings? definition)
    {
        RunSections.Compose(run, new AgentRunConfig { Security = SecurityOver(run, definition), Environment = Environment });
        run.Place = Place ?? run.Place;
    }

    private AgentSecuritySettings? SecurityOver(AgentRunConfig run, AgentSecuritySettings? definition)
    {
        if (Security is not { } limits)
            return null;
        var own = RunSections.Security.Resolve(definition, run);
        var result = new AgentSecuritySettings();
        if (Settings.IsSet(limits, "approval") && limits.Approval == AgentApprovalPolicy.ReviewProtectedActions && own.Approval != limits.Approval)
            result = result with { Approval = limits.Approval };
        if (limits.Sandbox.Escape > own.Sandbox.Escape)
            result = result with { Sandbox = result.Sandbox with { Escape = limits.Sandbox.Escape } };
        // Every decision of the agent's own stays, as a run may drop none. A later decision wins over an earlier one for the same selector.
        if (Settings.IsSet(limits, "permissionOverrides") && Missing(own.PermissionOverrides, limits.PermissionOverrides) is { Length: > 0 } missing)
            result = result with { PermissionOverrides = [.. own.PermissionOverrides, .. missing] };
        return result;
    }

    // The checks the agent's own decisions do not require yet.
    private static ImmutableArray<PermissionOverride> Missing(ImmutableArray<PermissionOverride> own, ImmutableArray<PermissionOverride> limits) =>
    [
        .. limits.Where(decision => decision.RequiresPermission && PermissionOverrideRegistry.Resolve(own, decision.Selector) is not true),
        // A waiver for one action is more specific than a check on its whole function, and would win over it.
        .. own
            .Where(decision => !decision.RequiresPermission && PermissionOverrideRegistry.Resolve(limits, decision.Selector) is true &&
                PermissionOverrideRegistry.Resolve(own, decision.Selector) is not true)
            .Select(decision => decision with { RequiresPermission = true }),
    ];

    private sealed class Scope : IDisposable
    {
        private readonly Scope? _outer;
        private volatile RunLimits? _limits;

        internal Scope(RunLimits? limits)
        {
            _limits = limits;
            _outer = s_scope.Value;
            s_scope.Value = this;
        }

        internal RunLimits? Limits => _limits;

        public void Dispose()
        {
            _limits = null;
            if (ReferenceEquals(s_scope.Value, this))
                s_scope.Value = _outer;
        }
    }
}
