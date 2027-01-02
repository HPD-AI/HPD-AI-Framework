namespace HPD.Agent.Permissions;

/// <summary>
/// Resolves and validates permission overrides: an agent definition's
/// (<see cref="AgentConfig.Security"/>) and a run's (<see cref="AgentRunConfig.Security"/>).
/// </summary>
internal static class PermissionOverrideRegistry
{
    /// <summary>Gets the most specific override matching <paramref name="call"/>, or null when none matches. A later entry wins a tie.</summary>
    internal static PermissionOverride? ResolveMatch(IEnumerable<PermissionOverride>? overrides, PermissionOverrideSelector call)
        => overrides?.Where(value => value.Selector.Matches(call))
            .OrderBy(value => value.Selector.Specificity).LastOrDefault();

    /// <summary>Gets the decision of the most specific override matching <paramref name="call"/>, or null when none matches.</summary>
    internal static bool? Resolve(IEnumerable<PermissionOverride>? overrides, PermissionOverrideSelector call)
        => ResolveMatch(overrides, call)?.RequiresPermission;

    /// <summary>
    /// The calls within <paramref name="selector"/> that <paramref name="overrides"/> require permission for. Two selectors can have calls in
    /// common without either matching the other: a function, and an authority that one of its actions has.
    /// </summary>
    internal static IEnumerable<PermissionOverrideSelector> ChecksWithin(IReadOnlyCollection<PermissionOverride> overrides, PermissionOverrideSelector selector)
        => overrides.Where(static value => value.RequiresPermission)
            .Select(value => value.Selector.And(selector)).OfType<PermissionOverrideSelector>()
            .Where(common => Resolve(overrides, common) is true).Distinct();

    /// <summary>Throws when an override selects no function, action, or authority the agent declares.</summary>
    internal static void ValidateFunctions(
        IEnumerable<PermissionOverride>? overrides,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions)
    {
        if (overrides is null)
            return;
        var selectors = overrides.Select(static value => value.Selector).ToArray();
        if (selectors.Length == 0)
            return;
        foreach (var selector in selectors)
            selector.Validate();
        var declared = functions.OfType<HPDAIFunctionFactory.HPDAIFunction>().SelectMany(function =>
        {
            var declaredSelectors = new List<PermissionOverrideSelector>
            { new(function.Name, null, function.PermissionDeclaration?.Authority ?? $"function/{Uri.EscapeDataString(function.Name)}") };
            if (function.OperationContract is { } contract)
                declaredSelectors.AddRange(contract.Actions.Select(pair => new PermissionOverrideSelector(function.Name, pair.Key, pair.Value.Permission.Authority)));
            return declaredSelectors;
        }).ToArray();
        foreach (var selector in selectors)
            if (!declared.Any(selector.Matches))
                throw new InvalidOperationException($"PermissionSelectorUnknown: {selector}");
    }
}

/// <summary>Identifies one generated permission declaration without concatenated security keys.</summary>
public sealed record PermissionOverrideSelector(string? FunctionName = null, string? Action = null, string? Authority = null)
{
    internal int Specificity => Authority is not null ? Action is not null ? 3 : 2 : Action is not null ? 1 : 0;
    internal bool Matches(PermissionOverrideSelector call) =>
        (FunctionName is null || FunctionName == call.FunctionName) &&
        (Authority is null || Authority == call.Authority) &&
        (Action is null || Action == call.Action);

    /// <summary>The calls both select, or null when there are none. It is at least as specific as each.</summary>
    internal PermissionOverrideSelector? And(PermissionOverrideSelector other) =>
        Differ(FunctionName, other.FunctionName) || Differ(Action, other.Action) || Differ(Authority, other.Authority)
            ? null : new(FunctionName ?? other.FunctionName, Action ?? other.Action, Authority ?? other.Authority);

    private static bool Differ(string? one, string? other) => one is not null && other is not null && one != other;

    internal void Validate()
    {
        if (FunctionName is null && Authority is null)
            throw new ArgumentException("A permission override needs an authority or function selector.");
        if (FunctionName is not null) ArgumentException.ThrowIfNullOrWhiteSpace(FunctionName);
        if (Action is not null) ArgumentException.ThrowIfNullOrWhiteSpace(Action);
        if (Authority is not null) ArgumentException.ThrowIfNullOrWhiteSpace(Authority);
    }
}

/// <summary>Pairs one typed override selector with its required/not-required decision.</summary>
[SettingsJson]
public sealed record PermissionOverride(PermissionOverrideSelector Selector, bool RequiresPermission);
