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
    /// content otherwise. A failed call says so first. The result's metadata is for the client, not the model.
    /// </summary>
    internal static object? ToModel(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var failed = result.IsError == true;
        IReadOnlyList<ContentBlock> blocks = [.. result.Content ?? []];
        if (result.StructuredContent is { } structured)
        {
            blocks = [.. blocks.Where(b => b is not TextContentBlock text || !Repeats(text.Text, structured))];
            if (blocks.Count == 0 && !failed) return structured.Clone();
        }

        List<AIContent> contents = [];
        if (failed) contents.Add(new TextContent("The tool reported an error."));
        contents.AddRange(blocks.ToAIContents(McpJsonUtilities.DefaultOptions));
        if (result.StructuredContent is { } rest) contents.Add(new TextContent(rest.GetRawText()));
        return contents.Count switch { 0 => null, 1 => contents[0], _ => contents };
    }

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
