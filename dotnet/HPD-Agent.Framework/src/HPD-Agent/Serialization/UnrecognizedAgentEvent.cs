using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Serialization;

/// <summary>
/// An event whose wire discriminator the application's codec does not register. It keeps the envelope readable
/// and carries every other field unchanged, so a journal that contains it still loads, forks and replays.
/// It implements no event capability, so readers that select events by type pass over it.
/// </summary>
[EventRegistrationExcluded]
public sealed record UnrecognizedAgentEvent : AgentEvent
{
    internal const string ModuleId = "hpd.unrecognized";

    [JsonConstructor]
    internal UnrecognizedAgentEvent()
    {
    }

    /// <summary>Gets the wire discriminator the event was written with.</summary>
    [JsonIgnore]
    public string Discriminator { get; internal init; } = string.Empty;

    /// <summary>Gets the fields that are not part of the common event envelope.</summary>
    [JsonInclude]
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Payload { get; internal set; }
}
