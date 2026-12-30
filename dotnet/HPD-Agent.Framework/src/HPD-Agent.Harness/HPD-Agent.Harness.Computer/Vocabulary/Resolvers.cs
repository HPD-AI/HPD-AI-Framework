using System.Collections.Concurrent;
using System.Collections.Frozen;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>The canonical role chosen for one element, and how.</summary>
/// <param name="Role">The canonical role; <see cref="Role.Unknown"/> when no rule claims the native role.</param>
/// <param name="Variant">The variant the matching rule names (e.g. <c>multiline</c>), if any.</param>
/// <param name="Matched">Whether a rule matched. False means the native role is unmapped, which is a positive statement.</param>
/// <param name="SkippedUnknown">Whether a more specific rule was skipped because one of its reads was Unknown.</param>
/// <param name="Unproven">Whether the matching rule is still marked <c>verify</c> in the spec.</param>
internal readonly record struct RoleResolution(Role Role, string? Variant, bool Matched, bool SkippedUnknown, bool Unproven);

/// <summary>
/// Applies the generated native role rules. Rules for the element's native role
/// are tried in this order: rules that name a subrole, then rules with
/// conditions, then the plain rule; spec order within each group. A <c>when</c>
/// condition (all must hold) that reads Unknown skips its rule, so an
/// unreadable refinement falls back to the unrefined role instead of guessing.
/// An <c>unless</c> condition (any excludes) excludes only on a known true.
/// </summary>
internal static class RoleResolver
{
    public static RoleResolution Resolve(AccessibilityPlatform platform, INativeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.NativeRole is not { } native) return new(Role.Unknown, null, false, false, false);
        var skippedUnknown = false;
        foreach (var rule in For(platform, native))
        {
            if (rule.Subroles.Length > 0 && !rule.Subroles.Contains(facts.NativeSubrole, StringComparer.Ordinal)) continue;
            switch (Holds(rule, facts))
            {
                case true: return new(rule.Role, rule.Variant, true, skippedUnknown, rule.Unproven);
                case null: skippedUnknown = true; break;
            }
        }
        return new(Role.Unknown, null, false, skippedUnknown, false);
    }

    private static readonly ConcurrentDictionary<AccessibilityPlatform, ILookup<string, RoleRule>> ByRole = new();

    /// <summary>A native role's rules in the order they are tried.</summary>
    private static IEnumerable<RoleRule> For(AccessibilityPlatform platform, string native) =>
        ByRole.GetOrAdd(platform, static p => NativeRoleRules.For(p)
            .OrderBy(r => r.Subroles.Length > 0 ? 0 : r.When.Length > 0 || r.Unless.Length > 0 ? 1 : 2).ToLookup(r => r.NativeRole, StringComparer.Ordinal))[native];

    /// <summary>Whether a rule of this native role tests such a condition: a backend whose reads each cost a call reads only those facts.</summary>
    /// <remarks>A rule that what is known already rules out asks nothing.</remarks>
    internal static bool Asks(AccessibilityPlatform platform, INativeFacts facts, params ReadOnlySpan<ConditionKind> kinds)
    {
        if (facts.NativeRole is not { } native) return false;
        foreach (var rule in For(platform, native))
        {
            var (asks, open) = (false, true);
            foreach (var c in rule.When)
                if (kinds.Contains(c.Kind)) asks = true;
                else if (Condition.Evaluate(c, facts) is { IsUnknown: false } known && !known.IsTrue()) open = false;
            foreach (var c in rule.Unless)
                if (kinds.Contains(c.Kind)) asks = true;
                else if (Condition.Evaluate(c, facts).IsTrue()) open = false;
            if (asks && open) return true;
        }
        return false;
    }

    /// <summary>True: the rule applies. False: it does not. Null: a <c>when</c> read was Unknown.</summary>
    private static bool? Holds(RoleRule rule, INativeFacts facts)
    {
        foreach (var c in rule.When)
        {
            var e = Condition.Evaluate(c, facts);
            if (e.IsUnknown) return null;
            if (!e.IsTrue()) return false;
        }
        foreach (var c in rule.Unless)
            if (Condition.Evaluate(c, facts).IsTrue()) return false;
        return true;
    }
}

/// <summary>The states established for one element.</summary>
/// <param name="Present">States with positive native evidence.</param>
/// <param name="Unknown">States whose evidence could not be read. Neither present nor absent.</param>
/// <param name="Hooks">States the spec leaves to hand-written code on this platform (e.g. AX offscreen from bounds).</param>
internal sealed record StateResolution(IReadOnlySet<State> Present, IReadOnlySet<State> Unknown, IReadOnlySet<State> Hooks)
{
    /// <summary>
    /// Whether a value may be read: false only when <see cref="State.Secure"/> is known absent. A secure
    /// element, or one whose secure state could not be read, is never read back or echoed (fail-safe).
    /// Backends decide this here, from the generated <c>secure</c> rules, never from their own native test.
    /// </summary>
    public bool MayBeSecure => Present.Contains(State.Secure) || Unknown.Contains(State.Secure);
}

/// <summary>
/// Applies the generated native state rules. A state is present only when every
/// required condition reads Known true (after negation) and, if the rule has
/// alternatives, at least one alternative does. A rule with an Unknown read and
/// no false read reports the state as Unknown.
/// </summary>
internal static class StateResolver
{
    private static readonly IReadOnlySet<State> None = FrozenSet<State>.Empty;

    public static StateResolution Resolve(AccessibilityPlatform platform, Role role, INativeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        HashSet<State>? present = null, unknown = null, hooks = null;
        foreach (var rule in NativeStateRules.For(platform))
        {
            if (rule.AppliesTo.Length > 0 && !rule.AppliesTo.Contains(role)) continue;
            if (rule.NativeRoles.Length > 0 && (facts.NativeRole is null || !rule.NativeRoles.Contains(facts.NativeRole, StringComparer.Ordinal))) continue;
            if (rule.All.Length == 0 && rule.Any.Length == 0)
            {
                if (rule.Hook is not null) (hooks ??= []).Add(rule.State);
                // A rule that only restricts the native role (AT-SPI secure = PASSWORD_TEXT) holds by that match alone.
                else if (rule.NativeRoles.Length > 0) (present ??= []).Add(rule.State);
                continue;
            }
            var sawUnknown = false; var failed = false;
            foreach (var c in rule.All)
            {
                var e = Condition.Evaluate(c, facts);
                if (e.IsUnknown) sawUnknown = true;
                else if (!e.IsTrue()) { failed = true; break; }
            }
            if (!failed && rule.Any.Length > 0)
            {
                var anyTrue = false; var anyUnknown = false;
                foreach (var c in rule.Any)
                {
                    var e = Condition.Evaluate(c, facts);
                    if (e.IsTrue()) { anyTrue = true; break; }
                    if (e.IsUnknown) anyUnknown = true;
                }
                if (!anyTrue) { if (anyUnknown) sawUnknown = true; else failed = true; }
            }
            if (failed && rule.Unsaid is { } untold && Array.TrueForAll(untold, c => Condition.Evaluate(c, facts).IsTrue())) (failed, sawUnknown) = (false, true);
            if (failed) continue;
            if (sawUnknown) (unknown ??= []).Add(rule.State);
            else (present ??= []).Add(rule.State);
        }
        if (present is not null) unknown?.ExceptWith(present);
        return new(present ?? None, unknown ?? None, hooks ?? None);
    }
}

internal static class Condition
{
    public static Evidence<bool> Evaluate(NativeCondition c, INativeFacts facts)
    {
        var e = c.Kind switch
        {
            ConditionKind.ParentRole => facts.ParentRole is { } parent
                ? Evidence<bool>.Known(RoleInfo.TryParse(c.Name, out var want) && want == parent)
                : Evidence<bool>.Unknown("parent role not resolved"),
            ConditionKind.Subrole => Evidence<bool>.Known(string.Equals(facts.NativeSubrole, c.Name, StringComparison.Ordinal)),
            ConditionKind.NativeRole => facts.NativeRole is null ? Evidence<bool>.Unknown("native role not read") : Evidence<bool>.Known(string.Equals(facts.NativeRole, c.Name, StringComparison.Ordinal)),
            _ => facts.Test(c),
        };
        return c.Negate ? e.Not() : e;
    }
}

/// <summary>
/// Whether a container is virtualized, from the generated per-OS conditions (spec <c>virtualization.detect</c>):
/// true when any holds, Unknown when none holds but one could not be read (treat as virtualized: bounded), else false.
/// </summary>
internal static class Virtualization
{
    /// <param name="role">The container's canonical role: only <see cref="VirtualizationInfo.Collections"/> are virtualized.
    /// Null where facts are read before roles (AT-SPI reads ChildCount first): then the conditions alone decide.</param>
    public static Evidence<bool> Detect(AccessibilityPlatform platform, Role? role, INativeFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (role is { } r && Array.IndexOf(VirtualizationInfo.Collections, r) < 0) return Evidence<bool>.Known(false);
        string? unknown = null;
        foreach (var c in NativeVirtualization.Detect(platform))
        {
            var e = Condition.Evaluate(c, facts);
            if (e.IsTrue()) return Evidence<bool>.Known(true);
            if (e.IsUnknown) unknown ??= $"{c.Kind} {c.Name} unreadable";
        }
        return unknown is null ? Evidence<bool>.Known(false) : Evidence<bool>.Unknown(unknown);
    }
}
