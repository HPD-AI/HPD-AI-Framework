using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Workflows;

/// <summary>
/// How one node run asks for its answer's shape, and reads it back. Provider-native output uses the response format;
/// tool output, unions, and handoffs use output tools, which end the turn when called.
/// </summary>
internal sealed class AnswerShape
{
    public const string MatchedType = "matched_type";
    public const string HandoffTarget = "handoff_target";

    private const string Answer = "answer";
    private const string ResultTool = "return_result";
    private const string HandoffPrefix = "handoff_to_";

    private readonly AgentNodeOutput? _output;

    // Output tool name to the union variant or handoff target it stands for.
    private readonly Dictionary<string, string> _tools = new(StringComparer.Ordinal);
    private readonly List<AIFunction> _functions = [];

    private AnswerShape(AgentNodeOutput? output) => _output = output;

    public ChatResponseFormat? ResponseFormat { get; private init; }

    public static AnswerShape For(AgentNodeOutput? output)
    {
        var shape = new AnswerShape(output)
        {
            ResponseFormat = output is { Schema: { } native, Mode: StructuredOutputMode.Native }
                ? ChatResponseFormat.ForJsonSchema(native, "result")
                : null
        };
        if (output is { Schema: { } schema, Mode: StructuredOutputMode.Tool })
            shape.AddTool(ResultTool, string.Empty, "Submit the final result.", schema);
        foreach (var (name, variant) in output?.Union ?? new Dictionary<string, JsonElement>())
            shape.AddTool($"return_{name}", name, Description(variant) ?? $"Submit a {name} result.", variant);
        foreach (var (target, description) in output?.Handoff ?? new Dictionary<string, string>())
        {
            shape.AddTool(HandoffPrefix + target, target, $"Hand off to {target}. {description}",
                AgentNodes.ToElement(new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }));
        }

        return shape;
    }

    public AgentRunConfig? RunConfig()
    {
        if (_functions.Count == 0)
            return null;
        var config = new AgentRunConfig
        {
            // The agent may use its own tools first, but must end by calling one of these.
            Tools = new AgentToolsSettingsOverrides { Additional = System.Collections.Immutable.ImmutableArray.CreateRange(_functions), Mode = ChatToolMode.RequireAny }
        };
        if (_output?.Handoff is { } targets)
        {
            config.SystemInstructions = new SystemInstructionsSettingsOverrides
            {
                Append = HandoffInstructions(
                    targets.ToDictionary(pair => pair.Key, pair => pair.Value))
            };
        }

        return config;
    }

    private static string HandoffInstructions(IReadOnlyDictionary<string, string> targets) => string.Join("\n",
    [
        "",
        "## Available Handoffs",
        "You MUST use one of the following handoff functions to route this request to the appropriate handler:",
        "",
        .. targets.Select(target => $"- **{HandoffPrefix}{target.Key}()**: {target.Value}"),
        "",
        "Analyze the user's request and call the appropriate handoff function."
    ]);

    /// <summary>The node's outputs from a finished turn.</summary>
    public Dictionary<string, object> Read(string nodeId, AgentTurnResult turn)
    {
        if (_output is null)
            return new Dictionary<string, object> { [Answer] = turn.Text };
        if (ResponseFormat is not null)
            return Properties(nodeId, turn.Text);

        var call = turn.ToolCalls.FirstOrDefault(candidate => _tools.ContainsKey(candidate.Name))
            ?? throw new InvalidOperationException(
                $"The agent of node '{nodeId}' ended without calling one of: {string.Join(", ", _tools.Keys)}.");
        if (_output.Handoff is not null)
        {
            var outputs = new Dictionary<string, object> { [HandoffTarget] = _tools[call.Name] };
            if (!string.IsNullOrWhiteSpace(turn.Text))
                outputs[Answer] = turn.Text.Trim();
            return outputs;
        }

        var values = Properties(nodeId, string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        if (_output.Union is not null)
            values[MatchedType] = _tools[call.Name];
        return values;
    }

    private void AddTool(string name, string meaning, string description, JsonElement schema)
    {
        _tools[name] = meaning;
        _functions.Add(HPDAIFunctionFactory.Create(
            invocation: (_, _, _) => Task.FromResult<object?>(null),
            options: new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Description = description,
                SchemaProvider = () => schema,
                // Marks a tool whose call is the answer: it is not run, and the turn ends.
                AdditionalProperties = new Dictionary<string, object?> { ["Kind"] = "Output" }
            }));
    }

    private static string? Description(JsonElement schema) =>
        schema.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
            ? description.GetString()
            : null;

    // Each property of the answer is one output, so conditions can test it by name.
    private static Dictionary<string, object> Properties(string nodeId, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var values = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    object? value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => property.Value.TryGetInt64(out var whole)
                            ? whole
                            : property.Value.GetDouble(),
                        JsonValueKind.Null => null,
                        _ => property.Value.Clone()
                    };
                    if (value is not null)
                        values[property.Name] = value;
                }

                return values;
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"The agent of node '{nodeId}' did not answer with JSON.", exception);
        }

        throw new InvalidOperationException($"The agent of node '{nodeId}' did not answer with a JSON object.");
    }
}
