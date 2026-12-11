namespace HPD.Agent.Providers.TypeSafe;

/// <summary>TypeSafe-specific provider construction configuration.</summary>
public sealed class TypeSafeProviderConfig : global::HPD.Agent.IProviderConfig
{
    /// <summary>Timeout, in milliseconds, applied to the underlying HTTP client.</summary>
    public int? TimeoutMs { get; set; }

    /// <summary>
    /// Whether Jev reads up to 262,144 tokens a request instead of 64k (32k per question), by sending
    /// <c>TypeSafe-Danger-Zone-Long-Context: true</c>. TypeSafe documents long-context requests as slower.
    /// </summary>
    public bool? LongContext { get; set; }
}
