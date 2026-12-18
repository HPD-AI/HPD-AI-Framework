using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// System.Text.Json converter for an <c>[AgentConfig]</c> record. The author puts
/// <c>[JsonConverter(typeof(SettingsJsonConverter&lt;MySettings&gt;))]</c> on the record so a source-generated
/// <see cref="JsonSerializerContext"/> uses it; it reads strictly (definition members allowed) and writes only set members.
/// </summary>
public sealed class SettingsJsonConverter<T> : JsonConverter<T> where T : class, ISettings<T>, new()
{
    /// <inheritdoc />
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return Settings.FromJson<T>(document.RootElement, T.Section);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => Settings.WriteJson(writer, value);
}

/// <summary>
/// As <see cref="SettingsJsonConverter{T}"/>, for a member that holds a run's settings (<c>AgentRunConfig.Voice</c>): it reads strictly and also
/// refuses a definition-only member with its path (<c>voice.greeting</c>), so a run document that sets one fails when it is read.
/// </summary>
public sealed class RunSettingsJsonConverter<T> : JsonConverter<T> where T : class, ISettings<T>, new()
{
    /// <inheritdoc />
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return Settings.FromJson<T>(document.RootElement, T.Section, run: true);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => Settings.WriteJson(writer, value);
}
