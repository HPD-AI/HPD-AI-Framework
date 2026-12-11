namespace HPD.Agent.Providers.TypeSafe;

/// <summary>TypeSafe-specific provider construction configuration.</summary>
public sealed class TypeSafeProviderConfig : global::HPD.Agent.IProviderConfig
{
    /// <summary>Timeout, in milliseconds, applied to the underlying HTTP client.</summary>
    public int? TimeoutMs { get; set; }
}
