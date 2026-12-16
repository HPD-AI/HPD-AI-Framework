using System.Text.Json.Serialization;

namespace HPD.Agent.Permissions;

/// <summary>
/// Resolves and validates permission overrides: an agent definition's
/// (<see cref="AgentConfig.Permissions"/>) and a run's (<see cref="AgentSecuritySettings.PermissionOverrides"/>).
/// </summary>
internal static class PermissionOverrideRegistry
{
    /// <summary>Gets the most specific override matching <paramref name="call"/>, or null when none matches.</summary>
    internal static bool? Resolve(IEnumerable<PermissionOverride>? overrides, PermissionOverrideSelector call)
    {
        var match = overrides?.Where(value => value.Selector.Matches(call))
            .OrderBy(value => value.Selector.Specificity).LastOrDefault();
        return match?.RequiresPermission;
    }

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
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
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

/// <summary>
/// Pairs one typed override selector with its required/not-required decision. A run replaces an entry as a whole, and a document
/// that misspells a member or leaves one out is refused, so a typo cannot waive an approval.
/// </summary>
[WholeValue]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PermissionOverride(
    [property: JsonRequired] PermissionOverrideSelector Selector,
    [property: JsonRequired] bool RequiresPermission);
