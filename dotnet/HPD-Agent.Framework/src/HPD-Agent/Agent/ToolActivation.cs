namespace HPD.Agent;

/// <summary>How a body-requested activation of one capability ended.</summary>
internal enum ActivationStatus
{
    /// <summary>The capability was activated by this request.</summary>
    Activated,
    /// <summary>The thread had already activated the capability.</summary>
    AlreadyActive,
    /// <summary>The activation failed; <see cref="ActivationOutcome.ReasonCode"/> says why.</summary>
    Failed
}

/// <summary>The outcome of one capability of a body-requested activation.</summary>
/// <param name="Capability">The activation capability (collapsed container) the request resolved to.</param>
/// <param name="Status">How the activation ended.</param>
/// <param name="ReasonCode">A stable failure code, set when <paramref name="Status"/> is <see cref="ActivationStatus.Failed"/>.</param>
internal sealed record ActivationOutcome(string Capability, ActivationStatus Status, string? ReasonCode = null);
