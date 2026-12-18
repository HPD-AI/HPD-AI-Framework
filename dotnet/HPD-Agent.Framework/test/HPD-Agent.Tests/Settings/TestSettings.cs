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

/// <summary>Test-only nested group, two levels down: a replaced member and a narrowing member.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<DeepSettings>))]
public sealed partial record DeepSettings
{
    [RunConfig(Combine.Replace)] public partial int Level { get; init; } = 1;
    [RunConfig(Combine.Narrow)] public partial Strictness Mode { get; init; }
}

/// <summary>Test-only nested group holding a deeper group and a definition-only member.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<InnerSettings>))]
public sealed partial record InnerSettings
{
    [RunConfig(Combine.Replace)] public partial int Calls { get; init; } = 8;
    [RunConfig(Combine.Replace)] public partial long? Cap { get; init; }
    [RunConfig(Combine.Narrow)] public partial ImmutableArray<string> Denied { get; init; }
    public partial long? Locked { get; init; }
    public partial DeepSettings Deep { get; init; } = new();
}

/// <summary>Test-only nested group with no run-settable member: a run cannot change anything inside it.</summary>
[AgentConfig]
[JsonConverter(typeof(SettingsJsonConverter<FrozenSettings>))]
public sealed partial record FrozenSettings
{
    public partial int Size { get; init; } = 4;
}

/// <summary>Test-only top-level settings type holding nested groups.</summary>
[AgentConfig(Section = "outer")]
[JsonConverter(typeof(SettingsJsonConverter<OuterSettings>))]
public sealed partial record OuterSettings
{
    [RunConfig(Combine.Replace)] public partial bool Flag { get; init; }
    public partial InnerSettings Inner { get; init; } = new();
    public partial FrozenSettings Frozen { get; init; } = new();
}

[JsonSerializable(typeof(OuterSettings))]
[JsonSerializable(typeof(InnerSettings))]
[JsonSerializable(typeof(DeepSettings))]
[JsonSerializable(typeof(FrozenSettings))]
[JsonSerializable(typeof(WholeSettings))]
[JsonSerializable(typeof(TestLimits))]
[JsonSerializable(typeof(TestSettings))]
[JsonSerializable(typeof(Dictionary<string, TestSettings>))]
internal sealed partial class TestSettingsJsonContext : JsonSerializerContext { }
