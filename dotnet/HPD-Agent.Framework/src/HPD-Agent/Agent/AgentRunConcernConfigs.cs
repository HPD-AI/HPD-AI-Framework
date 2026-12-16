using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Agent.ClientTools;
using HPD.Events;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

// The run-only concerns of a run. Each is declared once, as a settings record whose members are marked [RunOverridable]; the
// source generator emits its XxxOverrides type (OverrideValue members, Resets, Apply, Layer, strict FromJson, JSON schema), which
// AgentRunConfig holds. A concern has no agent-side definition: its library defaults are the record's own defaults.

/// <summary>System-instruction behavior of one run: replace the agent's instructions, or append to the effective ones.</summary>
public sealed record SystemInstructionsSettings
{
    /// <summary>Gets a complete replacement for the agent default instructions.</summary>
    [RunOverridable]
    public string? Override { get; init; }

    /// <summary>Gets instructions appended after the effective base instructions; two layers' text is joined by a newline.</summary>
    [RunOverridable(Combine.Append)]
    public string? Append { get; init; }
}

/// <summary>Tool exposure and client-tool input of one run.</summary>
public sealed record AgentToolsSettings
{
    /// <summary>Gets the tool-mode override. Process-local: a tool mode is not part of the run document.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ChatToolMode? Mode { get; init; }

    /// <summary>Gets additional functions exposed for this run. Process-local; a later layer's functions follow an earlier layer's.</summary>
    [RunOverridable(Combine.Append), ProcessLocal, JsonIgnore]
    public ImmutableArray<AIFunction> Additional { get; init; } = ImmutableArray<AIFunction>.Empty;

    /// <summary>Gets the client tool input for this run, replaced as a whole.</summary>
    [RunOverridable]
    public AgentClientInput? ClientInput { get; init; }

    /// <summary>Gets the connected client-app providers selected for this run. Process-local.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public ImmutableArray<ClientAppProviderReference> ClientAppProviders { get; init; } = ImmutableArray<ClientAppProviderReference>.Empty;
}

/// <summary>Properties of one run that middleware can read.</summary>
public sealed record AgentContextSettings
{
    /// <summary>
    /// Gets the properties exposed to middleware, replaced as a whole. Data is recursively captured; custom values must implement
    /// <see cref="IAgentContextSnapshotValue"/> or be explicitly shared. A document carries JSON values; a value that is a live
    /// object has no wire form.
    /// </summary>
    [RunOverridable]
    public ImmutableDictionary<string, object>? Properties { get; init; }

    /// <summary>
    /// Gets the host-owned property keys deliberately shared across captures. Values must be concurrency-safe and must not contain
    /// mutable per-node authority. The host owns disposal. Process-local.
    /// </summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public IReadOnlySet<string>? SharedProperties { get; init; }
}

/// <summary>A custom context data value with explicit capture ownership.</summary>
/// <remarks>Return a fresh value of the same type with independently owned mutable data.
/// The returned value must support capture again. Capture is synchronous and must not acquire
/// disposable resources; resource-bearing instances must instead have a host-owned lifetime.</remarks>
public interface IAgentContextSnapshotValue
{
    /// <summary>Creates an independent context value for an invocation.</summary>
    object CaptureContextSnapshot();
}

/// <summary>A context value whose entire reachable data is immutable and may be shared safely.</summary>
/// <remarks>Implementing this interface asserts immutability, including nested collections.
/// Read-only collection interfaces and records alone do not establish this guarantee.</remarks>
public interface IAgentImmutableContextValue { }

/// <summary>Streaming behavior of one run.</summary>
public sealed record StreamingSettings
{
    /// <summary>Gets whether streaming deltas are coalesced.</summary>
    [RunOverridable]
    public bool? CoalesceDeltas { get; init; }

    /// <summary>Gets a callback that receives each event of the run. Process-local: a callback is a delegate in this process.</summary>
    [RunOverridable, ProcessLocal, JsonIgnore]
    public Func<AgentEvent, Task>? Callback { get; init; }
}

// This declaration of each generated overrides type exists only so the source-generated JSON contexts of this assembly can see
// it: they cannot see generated code. The generated half carries the members, the strict reader and the layering.

/// <summary>The run's system-instruction settings, generated from <see cref="SystemInstructionsSettings"/>.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<SystemInstructionsSettingsOverrides>))]
public sealed partial record SystemInstructionsSettingsOverrides;

/// <summary>The run's tool settings, generated from <see cref="AgentToolsSettings"/>.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<AgentToolsSettingsOverrides>))]
public sealed partial record AgentToolsSettingsOverrides;

/// <summary>The run's context settings, generated from <see cref="AgentContextSettings"/>.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<AgentContextSettingsOverrides>))]
public sealed partial record AgentContextSettingsOverrides;

/// <summary>The run's streaming settings, generated from <see cref="StreamingSettings"/>.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<StreamingSettingsOverrides>))]
public sealed partial record StreamingSettingsOverrides;

/// <summary>The run's security settings, generated from <see cref="AgentSecuritySettings"/>.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<AgentSecuritySettingsOverrides>))]
public sealed partial record AgentSecuritySettingsOverrides;
