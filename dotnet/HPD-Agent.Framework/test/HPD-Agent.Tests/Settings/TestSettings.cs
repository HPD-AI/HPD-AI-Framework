using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent;

namespace HPD.Agent.Tests.AgentConfigSettings;

public enum Strictness { Loose, Normal, Strict }

/// <summary>Test-only settings type; the one extra author line is the JsonConverter attribute.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<TestSettings>))]
public sealed partial record TestSettings
{
    [RunConfig(Combine.Replace)] public partial bool ShowResultShape { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial long? MaxInlineResultBytes { get; init; }
    [RunConfig(Combine.Replace)] public partial string? Label { get; init; }
    [RunConfig(Combine.Narrow)] public partial ImmutableArray<string> DeniedTools { get; init; }
    [RunConfig(Combine.Subset)] public partial ImmutableArray<string> AllowedTools { get; init; } = ["a", "b", "c"];
    [RunConfig(Combine.Narrow)] public partial Strictness Mode { get; init; }
    public partial long? MaxReadBytesPerTurn { get; init; }
}

[JsonSerializable(typeof(TestSettings))]
[JsonSerializable(typeof(Dictionary<string, TestSettings>))]
internal sealed partial class TestSettingsJsonContext : JsonSerializerContext { }
