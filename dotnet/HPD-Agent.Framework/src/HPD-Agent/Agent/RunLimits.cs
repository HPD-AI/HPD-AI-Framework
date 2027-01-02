using System.Collections.Immutable;
using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>
/// What one run was limited to, its security and environment settings, where it works, and whether it is not evaluated. Work the run causes keeps them: a run one of its functions starts, and
/// the turn that reports its background work. Only what takes something away is passed on: a run that approves everything by itself does not make
/// the runs it causes do so.
/// </summary>
internal sealed record RunLimits(AgentSecuritySettings? Security, EnvironmentSettings? Environment, RunPlace? Place = null, bool Continues = false, bool EvaluationOff = false)
{
    private static readonly AsyncLocal<Scope?> s_scope = new();

    /// <summary>The limits of the run whose function or background work is executing here, or null.</summary>
    internal static RunLimits? Current => s_scope.Value?.Limits;

    internal static RunLimits? Of(AgentRunConfig? run) =>
        run is null ? null : Of(run.Security, run.Environment, run.Place, run.EvaluationOff);

    /// <summary>What the run of execution <paramref name="threadExecutionId"/> was limited to, by the events of its thread, or null.</summary>
    internal static RunLimits? Of(IEnumerable<AgentEvent> events, string? threadExecutionId) =>
        threadExecutionId is not null &&
        events.OfType<MessageTurnStartedEvent>().LastOrDefault(turn => turn.ThreadExecutionId == threadExecutionId) is { } started
            ? Of(started) : null;

    private static RunLimits? Of(MessageTurnStartedEvent started) =>
        Of(started.Security, started.Environment, started.Place, started.EvaluationOff == true);

    // A place the run configuration names is part of Place. Passed on as a choice, it would win over what the agent of the other run says.
    private static RunLimits? Of(AgentSecuritySettings? security, EnvironmentSettings? environment, RunPlace? place, bool evaluationOff)
    {
        environment = EnvironmentSettings.LimitsOf(environment);
        return security is null && environment is null && place is null && !evaluationOff
            ? null : new RunLimits(security, environment, place, EvaluationOff: evaluationOff);
    }

    /// <summary>
    /// Makes the limits of <paramref name="run"/> current until the result is disposed. After that they are gone also for whatever still runs
    /// from there: a loop that a function happened to start for the whole application must not keep the limits of that one run.
    /// </summary>
    internal static IDisposable Enter(AgentRunConfig? run) => Enter(Of(run));

    /// <summary>Makes <paramref name="limits"/> current until the result is disposed, for work that goes on after the function that started it.</summary>
    internal static IDisposable Enter(RunLimits? limits) => new Scope(limits);

    /// <summary>What these limits and <paramref name="other"/> both allow. The place stays this one's, when it has one.</summary>
    internal RunLimits And(RunLimits? other)
    {
        if (other is null)
            return this;
        var environment = new AgentRunConfig { Environment = Environment };
        RunSections.Compose(environment, new AgentRunConfig { Environment = other.Environment });
        return new RunLimits(
            Both(Security, other.Security), environment.Environment, Place ?? other.Place, Continues && other.Continues, EvaluationOff || other.EvaluationOff);
    }

    // Only what is written counts: what neither says is left to the agent that gets the limits.
    private static AgentSecuritySettings? Both(AgentSecuritySettings? one, AgentSecuritySettings? other)
    {
        if (one is null || other is null)
            return one ?? other;
        var result = one;
        if (Settings.IsSet(other, "approval") && (other.Approval == AgentApprovalPolicy.ReviewProtectedActions || !Settings.IsSet(one, "approval")))
            result = result with { Approval = other.Approval };
        if (other.Sandbox.Escape > one.Sandbox.Escape)
            result = result with { Sandbox = result.Sandbox with { Escape = other.Sandbox.Escape } };
        if (!Settings.IsSet(one, "permissionOverrides"))
            return Settings.IsSet(other, "permissionOverrides") ? result with { PermissionOverrides = other.PermissionOverrides } : result;
        if (Settings.IsSet(other, "permissionOverrides") && Missing(one.PermissionOverrides, other.PermissionOverrides) is { Length: > 0 } missing)
            result = result with { PermissionOverrides = [.. one.PermissionOverrides, .. missing] };
        return result;
    }

    /// <summary>
    /// Takes away from <paramref name="run"/> what these limits do not allow. What the run says itself still holds where it is stricter, and
    /// nothing here gives an agent more than <paramref name="definition"/> does.
    /// </summary>
    internal void ApplyTo(AgentRunConfig run, AgentSecuritySettings? definition)
    {
        RunSections.Compose(run, new AgentRunConfig { Security = SecurityOver(run, definition), Environment = Environment });
        run.Place = Place ?? run.Place;
        run.FollowsCaller |= Continues && Place is not null;
        run.EvaluationOff |= EvaluationOff;
    }

    /// <summary>
    /// The limits for a run that carries on for this one: the same agent on the same thread, which reports its background work or goes on with
    /// its goal. It works in the same place, whatever the agent's definition says.
    /// </summary>
    internal RunLimits ToContinue() => this with { Continues = true };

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
    private static ImmutableArray<PermissionOverride> Missing(ImmutableArray<PermissionOverride> own, ImmutableArray<PermissionOverride> limits)
    {
        // A waiver for one action or authority is more specific than a check on a whole function, and would win over it where they meet.
        var meeting = own
            .Where(static decision => !decision.RequiresPermission)
            .SelectMany(waiver => PermissionOverrideRegistry.ChecksWithin(limits, waiver.Selector))
            .Where(check => PermissionOverrideRegistry.Resolve(own, check) is not true).Distinct().ToList();
        return
        [
            .. limits.Where(decision => decision.RequiresPermission && PermissionOverrideRegistry.Resolve(own, decision.Selector) is not true),
            .. meeting.Select(static check => new PermissionOverride(check, RequiresPermission: true)),
            // Within such a check, a single action that both sides waive stays waived. Only one that is named in full, as another check could
            // hold for a part of anything wider.
            .. meeting
                .SelectMany(check => limits.Where(static decision => !decision.RequiresPermission).Select(waiver => waiver.Selector.And(check)))
                .OfType<PermissionOverrideSelector>()
                .Where(call => call is { FunctionName: not null, Action: not null, Authority: not null } &&
                    PermissionOverrideRegistry.Resolve(limits, call) is false && PermissionOverrideRegistry.Resolve(own, call) is false).Distinct()
                .Select(static call => new PermissionOverride(call, RequiresPermission: false)),
        ];
    }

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
