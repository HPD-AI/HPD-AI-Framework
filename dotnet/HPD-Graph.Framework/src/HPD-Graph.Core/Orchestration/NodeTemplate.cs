using HPD.Graph.Core.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Execution;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// A node's input template. <c>{{research}}</c> is the output of the node <c>research</c> (its value when it has one),
/// <c>{{research.verdict}}</c> a field of it, and <c>{{$input.name}}</c> an input of the graph. A node that has not run,
/// or was skipped, leaves its place empty. Other braces are kept as written.
/// </summary>
public static partial class NodeTemplate
{
    private const string InputPrefix = "$input.";

    [GeneratedRegex(@"\{\{\s*(\$input\.[A-Za-z0-9_\-.]+|[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+)*)\s*\}\}")]
    private static partial Regex Placeholder();

    /// <summary>The nodes a template reads.</summary>
    public static IReadOnlyList<string> NodesRead(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return Placeholder().Matches(template)
            .Select(match => match.Groups[1].Value)
            .Where(name => !name.StartsWith(InputPrefix, StringComparison.Ordinal))
            .Select(name => name.Split('.')[0])
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Fills a template from what the graph holds.</summary>
    /// <param name="formatOutputs">
    /// How to write a node's whole output. By default its value when it has only one, and JSON otherwise.
    /// </param>
    public static string Render(
        IGraphContext context,
        string template,
        Func<IReadOnlyDictionary<string, object>, string>? formatOutputs = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(template);
        return Placeholder().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            if (name.StartsWith(InputPrefix, StringComparison.Ordinal))
                return ExpressionValues.TryRead(name, null, context, out var input) ? Write(input) : string.Empty;

            var parts = name.Split('.', 2);
            // The latest result, which a loop keeps when it clears a node's outputs to run it again.
            var channel = $"node_result:{parts[0]}";
            if (!context.Channels.Contains(channel) ||
                context.Channels[channel].Get<NodeExecutionResult>() is not NodeExecutionResult.Success success ||
                !success.PortOutputs.TryGetValue(0, out var outputs))
            {
                return string.Empty;
            }

            if (parts.Length == 2)
                return ExpressionValues.TryRead(parts[1], outputs, context, out var field) ? Write(field) : string.Empty;
            if (formatOutputs is not null)
                return formatOutputs(outputs);
            return Write(outputs.Count == 1 ? outputs.Values.First() : outputs);
        });
    }

    // Text is written as it is; anything else as JSON.
    private static string Write(object? value)
    {
        if (value is string text)
            return text;
        if (value is JsonElement { ValueKind: JsonValueKind.String } element)
            return element.GetString()!;
        var json = new StringBuilder();
        Json(json, value);
        return json.ToString();
    }

    private static void Json(StringBuilder json, object? value)
    {
        switch (value)
        {
            case null:
                json.Append("null");
                break;
            case JsonElement element:
                json.Append(element.GetRawText());
                break;
            case bool flag:
                json.Append(flag ? "true" : "false");
                break;
            case string text:
                json.Append('"').Append(JsonEncodedText.Encode(text)).Append('"');
                break;
            case IReadOnlyDictionary<string, object> map:
                json.Append('{');
                var first = true;
                foreach (var (key, item) in map)
                {
                    if (!first)
                        json.Append(',');
                    first = false;
                    Json(json, key);
                    json.Append(':');
                    Json(json, item);
                }

                json.Append('}');
                break;
            case System.Collections.IEnumerable list:
                json.Append('[');
                var at = json.Length;
                foreach (var item in list)
                {
                    if (json.Length > at)
                        json.Append(',');
                    Json(json, item);
                }

                json.Append(']');
                break;
            case IFormattable number when value.GetType().IsPrimitive || value is decimal:
                json.Append(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                break;
            default:
                Json(json, value.ToString() ?? string.Empty);
                break;
        }
    }
}
