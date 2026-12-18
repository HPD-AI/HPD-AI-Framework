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

/// <summary>Test-only nested whole value.</summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<TestLimits>))]
public sealed partial record TestLimits
{
    public int Calls { get; init; } = 8;
    public long? Cap { get; init; }
    public Strictness Mode { get; init; }
}

/// <summary>Test-only settings type holding whole values.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<WholeSettings>))]
public sealed partial record WholeSettings
{
    [RunConfig(Combine.Replace)] public partial TestLimits Limits { get; init; } = new();
    [RunConfig(Combine.Replace)] public partial TestLimits? Optional { get; init; }
    [RunConfig(Combine.Replace)] public partial bool Flag { get; init; }
    public partial TestLimits? Locked { get; init; }
}

[JsonSerializable(typeof(WholeSettings))]
[JsonSerializable(typeof(TestLimits))]
[JsonSerializable(typeof(TestSettings))]
[JsonSerializable(typeof(Dictionary<string, TestSettings>))]
internal sealed partial class TestSettingsJsonContext : JsonSerializerContext { }
