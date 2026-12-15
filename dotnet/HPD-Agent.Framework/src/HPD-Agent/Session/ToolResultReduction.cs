namespace HPD.Agent;

/// <summary>
/// The deterministic tool-result stage that runs before a compaction strategy (038 'Tool results'). Old, large tool
/// results are replaced by bounded stubs; calls, call IDs and arguments stay, so call and result pairing remains valid.
/// </summary>
public sealed record ToolResultReduction
{
    /// <summary>Gets how many of the newest tool-call groups are never reduced. Defaults to 4.</summary>
    public int RecentToolCallGroups { get; init; } = 4;

    /// <summary>Gets the estimated token size above which a result is replaced by a stub. Defaults to 500.</summary>
    public int MaxResultTokens { get; init; } = 500;
}
