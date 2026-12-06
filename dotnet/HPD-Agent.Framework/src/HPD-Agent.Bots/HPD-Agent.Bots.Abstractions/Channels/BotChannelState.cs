using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Bots;

/// <summary>
/// What a conversation's checkpoint keeps besides its cursor (<see cref="HPD.Agent.Channels.ChannelCheckpoint.AdapterState"/>):
/// the turns still running with their placeholders, and the requests shown and still open with their platform
/// messages, so a restarted bot finishes them instead of posting them again.
/// </summary>
internal sealed record BotChannelState(
    IReadOnlyList<BotTurnState> Turns,
    IReadOnlyList<BotRequestState> Requests)
{
    public bool HasOpenWork => Turns.Count > 0 || Requests.Count > 0;

    public string Serialize() => JsonSerializer.Serialize(this, BotChannelStateJsonContext.Default.BotChannelState);

    /// <summary>The state in <paramref name="adapterState"/>; empty when there is none or it cannot be read.</summary>
    public static BotChannelState Parse(string? adapterState)
    {
        if (string.IsNullOrWhiteSpace(adapterState))
            return Empty;
        try
        {
            return JsonSerializer.Deserialize(adapterState, BotChannelStateJsonContext.Default.BotChannelState) ?? Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    public static BotChannelState Empty { get; } = new([], []);
}

/// <summary>A running turn: its execution, agent, reply target, placeholder, and the message it was showing.</summary>
internal sealed record BotTurnState(
    string Id,
    string AgentId,
    string? Target,
    string? Placeholder,
    bool PlaceholderUsed,
    string? Text);

/// <summary>A shown request still open: its ID, platform message and reply target.</summary>
internal sealed record BotRequestState(string Id, string Handle, string? Target);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BotChannelState))]
internal sealed partial class BotChannelStateJsonContext : JsonSerializerContext;
