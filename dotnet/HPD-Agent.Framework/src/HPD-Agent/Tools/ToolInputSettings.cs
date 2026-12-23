using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// How much of a tool's input schema the model is sent. What the tool accepts, how a call is checked, permissions and inspection always
/// use the full schema.
/// </summary>
public enum InputSchemaMode
{
    /// <summary>The tool's JSON Schema. In a large one that repeats a field, name and schema alike, the descriptions stand where it first occurs.</summary>
    Full,

    /// <summary>
    /// The same contract as short text generated from the schema: every field, note and limit once, repeated shapes named. The full schema
    /// is sent when the text would not be shorter.
    /// </summary>
    Compact,

    /// <summary>Only the top-level fields. The tool's own description has to explain the rest; a wrong call is answered with the shape it should have had.</summary>
    Hidden
}

/// <summary>
/// How much of each tool's input schema the model is sent. A tool's mode is its entry in <see cref="Tools"/>, else what its author
/// declared (<c>[AIFunction(InputSchema = …)]</c>), else <see cref="Default"/>, else <see cref="InputSchemaMode.Full"/>. One type serves the
/// agent definition and a run; layers merge <see cref="Tools"/> by name.
/// </summary>
[AgentConfig(Section = "toolInputs")]
[JsonConverter(typeof(SettingsJsonConverter<ToolInputSettings>))]
public sealed partial record ToolInputSettings : ISettingsLayering<ToolInputSettings>
{
    /// <summary>Gets the mode of every tool that has no entry and whose author declared none. Null (the default) means <see cref="InputSchemaMode.Full"/>.</summary>
    [RunConfig(Combine.Replace)] public partial InputSchemaMode? Default { get; init; }

    /// <summary>
    /// Gets the mode of single tools by the name the model sees, MCP and client tools included. A name no visible tool has does nothing. A run's
    /// entries are added to the agent's and win for the same name; a run that sets this to null drops the agent's entries.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, InputSchemaMode>? Tools { get; init; }

    /// <summary>These settings with <paramref name="mode"/> for each named tool, and every other entry kept.</summary>
    /// <param name="mode">How much of the input schema the model is sent.</param>
    /// <param name="tools">The names the model sees.</param>
    public ToolInputSettings Use(InputSchemaMode mode, params ReadOnlySpan<string> tools)
    {
        var entries = Tools ?? ImmutableDictionary.Create<string, InputSchemaMode>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tool, nameof(tools));
            entries = entries.SetItem(tool, mode);
        }
        return this with { Tools = entries };
    }

    /// <summary>The mode of one tool.</summary>
    /// <param name="tool">The name the model sees.</param>
    /// <param name="declared">What the tool's author declared; null when nothing.</param>
    internal InputSchemaMode ModeOf(string tool, InputSchemaMode? declared) =>
        Tools is { } entries && entries.TryGetValue(tool, out var mode) ? mode : declared ?? Default ?? InputSchemaMode.Full;

    ToolInputSettings? ISettingsLayering<ToolInputSettings>.LayerOver(ToolInputSettings lower, string path) =>
        Tools is { } higher && lower.Tools is { } beneath
            ? Settings.LayerMembers(lower, this with { Tools = beneath.SetItems(higher) }, path)
            : null;

    internal IEnumerable<string> Validate(string path)
    {
        if (Default is { } mode && !Enum.IsDefined(mode))
            yield return $"{path}.Default is invalid.";
        foreach (var (tool, entry) in Tools ?? ImmutableDictionary<string, InputSchemaMode>.Empty)
        {
            if (string.IsNullOrWhiteSpace(tool))
                yield return $"{path}.Tools must not contain empty names.";
            else if (!Enum.IsDefined(entry))
                yield return $"{path}.Tools.{tool} is invalid.";
        }
    }
}
