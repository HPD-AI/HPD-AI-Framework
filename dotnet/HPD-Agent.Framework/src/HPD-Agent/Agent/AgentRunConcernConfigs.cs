using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Agent.ClientTools;
using HPD.Events;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The system instructions of an agent. One type serves the agent definition (<see cref="AgentConfig.SystemInstructions"/>) and a run
/// (<see cref="AgentRunConfig.SystemInstructions"/>): a run that sets <see cref="Text"/> replaces the agent's instructions, and a run that
/// sets <see cref="Append"/> adds text after the effective instructions. A member a run leaves unset inherits the layer beneath.
/// </summary>
/// <remarks>
/// <see cref="Append"/> is combined by replacement like every text member, so a later layer's appended text replaces an earlier layer's
/// instead of being joined to it. A string converts implicitly to settings that set <see cref="Text"/>.
/// </remarks>
[AgentConfig(Section = "systemInstructions")]
[JsonConverter(typeof(SettingsJsonConverter<SystemInstructionsSettings>))]
public sealed partial record SystemInstructionsSettings
{
    /// <summary>Gets the instructions. In a run, a complete replacement for the agent's instructions.</summary>
    [RunConfig(Combine.Replace)] public partial string Text { get; init; } = "You are a helpful assistant.";

    /// <summary>Gets instructions appended after the effective base instructions.</summary>
    [RunConfig(Combine.Replace)] public partial string? Append { get; init; }

    /// <summary>The instructions as the model sees them: <see cref="Text"/>, then <see cref="Append"/> after a blank line when it has text.</summary>
    internal string Combined() => string.IsNullOrEmpty(Append) ? Text : string.IsNullOrEmpty(Text) ? Append : $"{Text}\n\n{Append}";

    /// <summary>Settings that set <see cref="Text"/> to the given instructions.</summary>
    /// <param name="text">The instructions.</param>
    public static implicit operator SystemInstructionsSettings(string text)
        => new() { Text = text ?? throw new ArgumentNullException(nameof(text)) };
}

/// <summary>
/// How an agent exposes tools, and the client tools of one run. One type serves the agent definition (<see cref="AgentConfig.Tools"/>) and a
/// run (<see cref="AgentRunConfig.Tools"/>); a run can change exactly the <see cref="RunConfigAttribute"/> members. A member a run leaves
/// unset inherits the layer beneath.
/// </summary>
/// <remarks>
/// <see cref="ToolMode"/> and <see cref="RequiredFunctionName"/> are the agent's definition of its tool selection and are not part of a run
/// document; a run chooses a tool mode in code through <see cref="Mode"/>, which is not written to the wire.
/// </remarks>
[AgentConfig(Section = "tools")]
[JsonConverter(typeof(SettingsJsonConverter<AgentToolsSettings>))]
public sealed partial record AgentToolsSettings
{
    /// <summary>Gets the tool mode of the agent: <c>Auto</c>, <c>None</c>, <c>RequireAny</c> or <c>RequireSpecific</c>. Default: <c>Auto</c>.</summary>
    public partial string ToolMode { get; init; } = "Auto";

    /// <summary>Gets the function the model must call when <see cref="ToolMode"/> is <c>RequireSpecific</c>.</summary>
    public partial string? RequiredFunctionName { get; init; }

    /// <summary>Gets the tool-mode override of one run. Process-local: a tool mode is not part of the run document.</summary>
    [RunConfig(Combine.Replace), SettingsLocal] public partial ChatToolMode? Mode { get; init; }

    /// <summary>Gets the additional functions exposed for one run. Process-local; a later layer's functions replace an earlier layer's.</summary>
    [RunConfig(Combine.Replace), SettingsLocal] public partial ImmutableArray<AIFunction> Additional { get; init; }

    /// <summary>Gets the client tool input for one run, replaced as a whole.</summary>
    [RunConfig(Combine.Replace)] public partial AgentClientInput? ClientInput { get; init; }

    /// <summary>Gets the connected client-app providers selected for one run. Process-local.</summary>
    [RunConfig(Combine.Replace), SettingsLocal] public partial ImmutableArray<ClientAppProviderReference> ClientAppProviders { get; init; }
}

/// <summary>Properties of one run that middleware can read. A run-only setting: the agent definition has none.</summary>
[AgentConfig(Section = "context")]
[JsonConverter(typeof(SettingsJsonConverter<AgentContextSettings>))]
public sealed partial record AgentContextSettings
{
    /// <summary>
    /// Gets the properties exposed to middleware, replaced as a whole. Data is recursively captured; custom values must implement
    /// <see cref="IAgentContextSnapshotValue"/> or be explicitly shared. A document carries JSON values; a value that is a live object has no
    /// wire form.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, object>? Properties { get; init; }

    /// <summary>
    /// Gets the host-owned property keys deliberately shared across captures. Values must be concurrency-safe and must not contain mutable
    /// per-node authority. The host owns disposal. Process-local.
    /// </summary>
    [RunConfig(Combine.Replace), SettingsLocal] public partial IReadOnlySet<string>? SharedProperties { get; init; }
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

/// <summary>
/// Streaming behavior. One type serves the agent definition (<see cref="AgentConfig.Streaming"/>) and a run
/// (<see cref="AgentRunConfig.Streaming"/>).
/// </summary>
[AgentConfig(Section = "streaming")]
[JsonConverter(typeof(SettingsJsonConverter<StreamingSettings>))]
public sealed partial record StreamingSettings
{
    /// <summary>
    /// Gets whether streaming text and reasoning deltas are coalesced into single complete events: without it a chunk is one
    /// <c>TextDeltaEvent</c> each (lower latency, progressive rendering); with it one event carries the complete text (fewer events, higher latency).
    /// Tool calls, message boundaries and other events are unaffected. Default: false.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool CoalesceDeltas { get; init; }

    /// <summary>Gets a callback that receives each event of the run. Process-local: a callback is a delegate in this process.</summary>
    [RunConfig(Combine.Replace), SettingsLocal] public partial Func<AgentEvent, Task>? Callback { get; init; }
}
