using System.Text.Json;

namespace HPD.Agent.Client;

/// <summary>
/// AOT-safe builder for the run settings an input event carries. It writes the server's run wire shape: one section per
/// setting (<c>clients.chat</c>, <c>systemInstructions</c>, <c>security</c>, <c>streaming</c>, ...), the object the
/// server's <c>AgentRunConfig</c> reader accepts. A section left unset is not written. A section this builder has no
/// typed form for is passed as lossless JSON.
/// </summary>
public sealed record HpdAgentRunConfig
{
    /// <summary>The chat client's provider, model and sampling options: <c>clients.chat</c>.</summary>
    public HpdAgentRunChatConfig? Chat { get; init; }

    /// <summary>Replaces or adds to the agent's system instructions: <c>systemInstructions</c>.</summary>
    public HpdAgentRunSystemInstructions? SystemInstructions { get; init; }

    /// <summary>The agent's tool approval, sandbox and per-tool permission decisions: <c>security</c>.</summary>
    public HpdAgentRunSecurity? Security { get; init; }

    /// <summary>Whether the stream coalesces text deltas: <c>streaming.coalesceDeltas</c>.</summary>
    public bool? CoalesceDeltas { get; init; }

    /// <summary>The <c>compaction</c> section as JSON.</summary>
    public JsonElement? Compaction { get; init; }

    /// <summary>The <c>goals</c> section as JSON.</summary>
    public JsonElement? Goals { get; init; }

    /// <summary>The <c>environment</c> section as JSON. It only takes away from what the agent's definition grants.</summary>
    public JsonElement? Environment { get; init; }

    /// <summary>The <c>structuredOutput</c> member as JSON.</summary>
    public JsonElement? StructuredOutput { get; init; }

    /// <summary>Serializes only fields explicitly set by the caller.</summary>
    public JsonElement ToJsonElement()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (Chat is not null)
            {
                writer.WritePropertyName("clients");
                writer.WriteStartObject();
                writer.WritePropertyName("chat");
                Chat.WriteTo(writer);
                writer.WriteEndObject();
            }
            if (SystemInstructions is not null)
            {
                writer.WritePropertyName("systemInstructions");
                SystemInstructions.WriteTo(writer);
            }
            if (Security is not null)
            {
                writer.WritePropertyName("security");
                Security.WriteTo(writer);
            }
            if (CoalesceDeltas is { } coalesce)
            {
                writer.WritePropertyName("streaming");
                writer.WriteStartObject();
                writer.WriteBoolean("coalesceDeltas", coalesce);
                writer.WriteEndObject();
            }
            WriteElement(writer, "compaction", Compaction);
            WriteElement(writer, "goals", Goals);
            WriteElement(writer, "environment", Environment);
            WriteElement(writer, "structuredOutput", StructuredOutput);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteElement(Utf8JsonWriter writer, string name, JsonElement? value)
    {
        if (value is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } element)
            return;
        writer.WritePropertyName(name);
        element.WriteTo(writer);
    }
}

/// <summary>The chat client of a run, written as <c>clients.chat</c>.</summary>
public sealed record HpdAgentRunChatConfig
{
    /// <summary>The provider's key (<c>clients.chat.provider.key</c>).</summary>
    public string? ProviderKey { get; init; }
    public string? ModelName { get; init; }
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    public double? TopP { get; init; }
    public double? FrequencyPenalty { get; init; }
    public double? PresencePenalty { get; init; }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (ProviderKey is not null)
        {
            writer.WritePropertyName("provider");
            writer.WriteStartObject();
            writer.WriteString("key", ProviderKey);
            writer.WriteEndObject();
        }
        if (ModelName is not null)
            writer.WriteString("modelName", ModelName);
        if (Temperature is { } temperature)
            writer.WriteNumber("temperature", temperature);
        if (MaxOutputTokens is { } maxOutputTokens)
            writer.WriteNumber("maxOutputTokens", maxOutputTokens);
        if (TopP is { } topP)
            writer.WriteNumber("topP", topP);
        if (FrequencyPenalty is { } frequencyPenalty)
            writer.WriteNumber("frequencyPenalty", frequencyPenalty);
        if (PresencePenalty is { } presencePenalty)
            writer.WriteNumber("presencePenalty", presencePenalty);
        writer.WriteEndObject();
    }
}

/// <summary>A run's system instructions, written as <c>systemInstructions</c>.</summary>
public sealed record HpdAgentRunSystemInstructions
{
    /// <summary>Replaces the agent's instructions.</summary>
    public string? Text { get; init; }

    /// <summary>Is added after the instructions.</summary>
    public string? Append { get; init; }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (Text is not null)
            writer.WriteString("text", Text);
        if (Append is not null)
            writer.WriteString("append", Append);
        writer.WriteEndObject();
    }
}

/// <summary>Whether protected actions are reviewed, or approved without asking.</summary>
public enum HpdAgentApprovalPolicy
{
    ReviewProtectedActions,
    AutoApprove
}

/// <summary>What the sandbox does when an action asks to leave it.</summary>
public enum HpdAgentSandboxEscape
{
    Ask,
    Deny
}

/// <summary>One decision about whether calling a tool needs permission.</summary>
/// <param name="FunctionName">The tool the decision is for.</param>
/// <param name="RequiresPermission">Whether calling it asks for permission.</param>
public sealed record HpdAgentPermissionOverride(string FunctionName, bool RequiresPermission);

/// <summary>A run's security settings, written as <c>security</c>.</summary>
public sealed record HpdAgentRunSecurity
{
    public HpdAgentApprovalPolicy? Approval { get; init; }
    public HpdAgentSandboxEscape? SandboxEscape { get; init; }

    /// <summary>
    /// Written as <c>security.permissionOverrides</c>. A run that sets the list must restate the overrides the agent
    /// already has: it can add to them, never drop one.
    /// </summary>
    public IReadOnlyList<HpdAgentPermissionOverride>? PermissionOverrides { get; init; }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (Approval is { } approval)
        {
            writer.WriteString("approval", approval switch
            {
                HpdAgentApprovalPolicy.AutoApprove => "autoApprove",
                _ => "reviewProtectedActions"
            });
        }
        if (SandboxEscape is { } escape)
        {
            writer.WritePropertyName("sandbox");
            writer.WriteStartObject();
            writer.WriteString("escape", escape == HpdAgentSandboxEscape.Deny ? "deny" : "ask");
            writer.WriteEndObject();
        }
        if (PermissionOverrides is not null)
        {
            writer.WritePropertyName("permissionOverrides");
            writer.WriteStartArray();
            foreach (var item in PermissionOverrides)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("selector");
                writer.WriteStartObject();
                writer.WriteString("functionName", item.FunctionName);
                writer.WriteEndObject();
                writer.WriteBoolean("requiresPermission", item.RequiresPermission);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }
}
