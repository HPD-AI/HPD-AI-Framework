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

    /// <summary>Gets the policy that replaces the declared one, or null. The layer beneath is first in the list, and a later one cannot name a policy of its own.</summary>
    internal static string? ResolvePolicy(IEnumerable<PermissionOverride>? overrides, PermissionOverrideSelector call)
        => ResolveMatch(overrides?.Where(static value => value.PolicyDescriptorId is not null), call)?.PolicyDescriptorId;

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
            declaredSelectors.AddRange(function.HPDOptions.AskedPermissions.Select(asked => new PermissionOverrideSelector(function.Name, null, asked.Authority)));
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
/// <param name="Selector">The function, action, or authority it is for.</param>
/// <param name="RequiresPermission">Whether permission is required.</param>
/// <param name="PolicyDescriptorId">The stable ID of the policy that decides in place of the declared one; null keeps the declared one. Only an agent's definition can name one.</param>
[SettingsJson]
public sealed record PermissionOverride(PermissionOverrideSelector Selector, bool RequiresPermission,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PolicyDescriptorId = null);
