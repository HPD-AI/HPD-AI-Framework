using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>How a context-size number was obtained (proposals 028 section 3 and 059).</summary>
[JsonConverter(typeof(ContextUsageConfidenceJsonConverter))]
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

/// <summary>Reads and writes <see cref="ContextUsageConfidence"/> as its camel-case name and refuses numbers.</summary>
public sealed class ContextUsageConfidenceJsonConverter : JsonStringEnumConverter<ContextUsageConfidence>
{
    /// <summary>Creates the closed string converter.</summary>
    public ContextUsageConfidenceJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
