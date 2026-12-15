namespace HPD.Agent;

/// <summary>How a context-size number was obtained (proposals 028 section 3 and 059).</summary>
public enum ContextUsageConfidence
{
    /// <summary>The provider-reported size of an earlier call plus a counted or estimated tail.</summary>
    Anchored,

    /// <summary>The whole request counted by an exact counter, with no anchor.</summary>
    Counted,

    /// <summary>The whole request estimated by the fallback estimator.</summary>
    Estimated,

    /// <summary>Estimated, with allowances for content whose size cannot be measured.</summary>
    Conservative
}
