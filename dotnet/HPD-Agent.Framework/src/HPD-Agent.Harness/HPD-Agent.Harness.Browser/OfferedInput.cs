using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>What of the tools' input this agent can use, with the names it can give.</summary>
/// <param name="Files">It can give a page files.</param>
/// <param name="Pictures">It is given pictures, and can point into them.</param>
/// <param name="Browsers">Their names; none when there is only one.</param>
internal sealed record OfferedInput(bool Scripts, bool HandOver, bool Files, bool Pictures, IReadOnlyList<string> Secrets, IReadOnlyList<string> Browsers)
{
    // By what a function and the ones that are shown in its place have in common.
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, HPDAIFunctionFactory.HPDAIFunction>> All = new();

    private string Key => $"{Scripts} {HandOver} {Files} {Pictures} {string.Join('\n', Secrets)}\0{string.Join('\n', Browsers)}";

    /// <summary>The tool as it is shown. The same one each time, so that a request begins as the one before did.</summary>
    public HPDAIFunctionFactory.HPDAIFunction Of(HPDAIFunctionFactory.HPDAIFunction tool) =>
        All.GetValue(tool.ContractDescriptor!, static _ => new()).GetOrAdd(Key, static (_, x) =>
        {
            var schema = JsonNode.Parse(x.tool.JsonSchema.GetRawText())!;
            x.This.Cut(schema);
            return x.tool.ShownAs(JsonSerializer.SerializeToElement(schema, BrowserJson.Default.JsonNode));
        }, (tool, This: this));

    private void Cut(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray many:
                for (var i = many.Count - 1; i >= 0; i--) if (Leaves(many[i])) many.RemoveAt(i); else Cut(many[i]);
                break;
            case JsonObject one:
                if (one["properties"] is JsonObject properties)
                {
                    if (!Pictures && properties.ContainsKey("capture") && properties.ContainsKey("ref")) foreach (var name in new[] { "capture", "x", "y", "width", "height" }) properties.Remove(name);
                    if (properties["browser"] is JsonObject browser) { if (Browsers.Count == 0) properties.Remove("browser"); else Names(browser, Browsers); }
                    if (properties["secret"] is JsonObject secret) Names(secret, Secrets);
                }
                foreach (var (_, inner) in one.ToArray()) Cut(inner);
                break;
        }
    }

    private static void Names(JsonObject of, IReadOnlyList<string> names) => of["enum"] = new JsonArray([.. names.Select(static n => (JsonNode)n)]);

    /// <summary>Whether this is one of several shapes that the agent cannot use.</summary>
    private bool Leaves(JsonNode? shape) => shape is JsonObject o && o["properties"] is JsonObject properties && ((properties["step"] as JsonObject)?["const"]?.GetValue<string>() switch
    {
        "script" => !Scripts,
        "handOver" => !HandOver,
        _ => false,
    } || !Files && properties.ContainsKey("files") || Secrets.Count == 0 && properties.ContainsKey("secret"));
}
