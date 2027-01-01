using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace HPD.Agent.MCP;

/// <summary>What the model gets of an MCP tool's result.</summary>
internal static class McpToolResults
{
    /// <summary>
    /// The result's content, each block as what it is: an image stays an image, whatever else the result carries.
    /// Structured content is the result when the text only repeats it, as the protocol asks of servers, and follows the
    /// content otherwise. A server that only wraps its text in an object of one property says nothing more by it, and the text is
    /// the result. A failed call says so first. The result's metadata is for the client, not the model.
    /// </summary>
    internal static object? ToModel(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var failed = result.IsError == true;
        IReadOnlyList<ContentBlock> blocks = [.. result.Content ?? []];
        var more = result.StructuredContent;
        if (more is { } wrapper && OnlyWraps(wrapper, blocks)) more = null;
        if (more is { } structured)
        {
            blocks = [.. blocks.Where(b => b is not TextContentBlock text || !Repeats(text.Text, structured))];
            if (blocks.Count == 0 && !failed) return structured.Clone();
        }

        List<AIContent> contents = [];
        if (failed) contents.Add(new TextContent("The tool reported an error."));
        contents.AddRange(blocks.ToAIContents(McpJsonUtilities.DefaultOptions));
        if (more is { } rest) contents.Add(new TextContent(rest.GetRawText()));
        return contents.Count switch { 0 => null, 1 => contents[0], _ => contents };
    }

    /// <summary>Whether it is an object of one property that holds the text: one text, or a list with a text for each item.</summary>
    private static bool OnlyWraps(JsonElement structured, IReadOnlyList<ContentBlock> blocks)
    {
        if (structured.ValueKind != JsonValueKind.Object) return false;
        JsonElement? only = null;
        foreach (var property in structured.EnumerateObject())
        {
            if (only is not null) return false;
            only = property.Value;
        }

        if (only is not { } value) return false;
        List<string> texts = [.. blocks.OfType<TextContentBlock>().Select(static block => block.Text)];
        return texts.Count == 1 && Says(texts[0], value) ||
            value.ValueKind == JsonValueKind.Array && texts.Count > 0 && value.GetArrayLength() == texts.Count &&
            value.EnumerateArray().Zip(texts, static (item, text) => Says(text, item)).All(static same => same);
    }

    private static bool Says(string text, JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.ValueEquals(text) : Repeats(text, value);

    private static bool Repeats(string text, JsonElement structured)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return JsonElement.DeepEquals(json.RootElement, structured);
        }
        catch (JsonException) { return false; }
    }
}
