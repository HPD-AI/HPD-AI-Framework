using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Workflows;

/// <summary>How an agent is asked for a structured answer.</summary>
public enum StructuredOutputMode
{
    /// <summary>The provider's own JSON schema response format.</summary>
    Native,

    /// <summary>A tool the agent calls with the answer, which leaves its other tools usable.</summary>
    Tool
}

/// <summary>What happens to a node's thread between workflow runs in one session.</summary>
public enum ThreadRetention
{
    /// <summary>Each run gets a new thread, which is kept.</summary>
    NewEachRun,

    /// <summary>Runs use the same thread, so the agent remembers earlier runs.</summary>
    Reuse,

    /// <summary>Each run gets a new thread, which is deleted when the run ends.</summary>
    DeleteAfterRun
}

/// <summary>Settings of one agent node.</summary>
public sealed class AgentNodeSettings
{
    internal string? Thread { get; private set; }

    internal ThreadRetention? Retention { get; private set; }

    internal NodeApproval? Approval { get; private set; }

    internal JsonObject Output { get; } = new();

    internal AgentRunConfig? Run { get; private set; }

    internal string? Input { get; private set; }

    internal bool WithoutRequestInput { get; private set; }

    /// <summary>
    /// Writes what the agent receives, instead of the request and the answers just before it:
    /// <c>"Review {{write}} against {{research}}"</c>. <c>{{$input.request}}</c> is the request. The same as HPD-Graph's
    /// <see cref="NodeBuilder.WithInputTemplate"/>.
    /// </summary>
    public AgentNodeSettings WithInput(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        Input = template;
        return this;
    }

    /// <summary>Leaves the original request out of what the agent receives.</summary>
    public AgentNodeSettings WithoutRequest()
    {
        WithoutRequestInput = true;
        return this;
    }

    /// <summary>How the node's agent runs: any run config an agent takes.</summary>
    public AgentNodeSettings WithRunConfig(AgentRunConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Run = config;
        return this;
    }

    /// <summary>Runs the node on a thread declared with <c>AddThread</c>, which other nodes may share.</summary>
    public AgentNodeSettings UseThread(string name)
    {
        AgentNodes.RequireName(name, "Thread name");
        Thread = name;
        return this;
    }

    internal IReadOnlyList<SubAgentRunConfig>? SubAgentRuns { get; private set; }

    /// <summary>Run configs for the subagents of the node's agent, as a normal run takes them beside its own.</summary>
    public AgentNodeSettings WithSubAgentRunConfigs(params SubAgentRunConfig[] configs)
    {
        ArgumentNullException.ThrowIfNull(configs);
        SubAgentRuns = configs;
        return this;
    }

    /// <summary>Chooses what happens to the node's own thread between runs.</summary>
    public AgentNodeSettings UseOwnThread(ThreadRetention retention)
    {
        Retention = retention;
        return this;
    }

    /// <summary>
    /// Makes the agent answer with the properties of <typeparamref name="T"/>, which become the node's outputs. The
    /// type is turned into a JSON schema here, so the workflow can still be saved.
    /// </summary>
    /// <param name="serializerOptions">Supplies the type's JSON contract, which trimmed applications need.</param>
    public AgentNodeSettings StructuredOutput<T>(
        StructuredOutputMode mode = StructuredOutputMode.Native,
        JsonSerializerOptions? serializerOptions = null) =>
        StructuredOutput(AgentNodes.Schema(typeof(T), serializerOptions), mode);

    /// <summary>Makes the agent answer with an object matching a JSON schema.</summary>
    public AgentNodeSettings StructuredOutput(JsonElement schema, StructuredOutputMode mode = StructuredOutputMode.Native)
    {
        SetOutput("output", JsonNode.Parse(schema.GetRawText())!);
        Output["outputMode"] = mode.ToString();
        return this;
    }

    /// <summary>
    /// Makes the agent answer with one of several named shapes. The chosen name is the <c>matched_type</c> output.
    /// </summary>
    public AgentNodeSettings UnionOutput(IReadOnlyDictionary<string, JsonElement> variants)
    {
        ArgumentNullException.ThrowIfNull(variants);
        var union = new JsonObject();
        foreach (var (name, schema) in variants)
        {
            AgentNodes.RequireName(name, "Union variant");
            union[name] = JsonNode.Parse(schema.GetRawText());
        }

        SetOutput("union", union);
        return this;
    }

    /// <summary>Makes the agent answer with one of these types, named by type name.</summary>
    public AgentNodeSettings UnionOutput<T1, T2>(JsonSerializerOptions? serializerOptions = null) =>
        Union(serializerOptions, typeof(T1), typeof(T2));

    /// <inheritdoc cref="UnionOutput{T1, T2}"/>
    public AgentNodeSettings UnionOutput<T1, T2, T3>(JsonSerializerOptions? serializerOptions = null) =>
        Union(serializerOptions, typeof(T1), typeof(T2), typeof(T3));

    /// <inheritdoc cref="UnionOutput{T1, T2}"/>
    public AgentNodeSettings UnionOutput<T1, T2, T3, T4>(JsonSerializerOptions? serializerOptions = null) =>
        Union(serializerOptions, typeof(T1), typeof(T2), typeof(T3), typeof(T4));

    /// <inheritdoc cref="UnionOutput{T1, T2}"/>
    public AgentNodeSettings UnionOutput<T1, T2, T3, T4, T5>(JsonSerializerOptions? serializerOptions = null) =>
        Union(serializerOptions, typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5));

    /// <summary>
    /// Lets the agent hand off to another node. It must choose one of its targets; the choice is the
    /// <c>handoff_target</c> output, which the edge to each target tests.
    /// </summary>
    public AgentNodeSettings Handoff(string targetNodeId, string description)
    {
        AgentNodes.RequireName(targetNodeId, "Handoff target");
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (Output["handoff"] is not JsonObject targets)
            SetOutput("handoff", targets = new JsonObject());
        targets[targetNodeId] = description;
        return this;
    }

    private AgentNodeSettings Union(JsonSerializerOptions? serializerOptions, params Type[] types) =>
        UnionOutput(types.ToDictionary(type => type.Name, type => AgentNodes.Schema(type, serializerOptions)));

    private void SetOutput(string key, JsonNode value)
    {
        if (Output.Count > 0)
            throw new InvalidOperationException("A node has one kind of output: structured, union, or handoff.");
        Output[key] = value;
    }

    /// <summary>
    /// Needs an approval before the workflow uses the agent's answer. The same as HPD-Graph's
    /// <see cref="NodeBuilder.RequiresApproval(NodeApproval)"/>. This is the node's gate, asked after the agent has run;
    /// it is separate from the agent's own tool permissions, which the agent's settings decide. With
    /// <paramref name="autoApprove"/> the gate passes without asking anyone and a <c>WorkflowApprovalAutoApprovedEvent</c>
    /// records it; <paramref name="timeout"/> and <paramref name="onTimeout"/> then do not apply.
    /// </summary>
    public AgentNodeSettings RequiresApproval(
        string message = NodeApproval.DefaultMessage,
        TimeSpan? timeout = null,
        ApprovalTimeoutAction onTimeout = ApprovalTimeoutAction.Fail,
        Expression? when = null,
        string? description = null,
        bool autoApprove = false)
    {
        Approval = new NodeApproval
        {
            Message = message,
            Timeout = timeout,
            OnTimeout = onTimeout,
            When = when,
            Description = description,
            AutoApprove = autoApprove
        };
        return this;
    }
}

/// <summary>Agent nodes and shared threads on an HPD-Graph builder.</summary>
public static class AgentGraphBuilderExtensions
{
    /// <summary>Adds a node that runs an agent registered with the runtime.</summary>
    public static GraphBuilder AddAgent(
        this GraphBuilder builder,
        string nodeId,
        string agentId,
        Action<AgentNodeSettings>? configure = null,
        Action<NodeBuilder>? node = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return Add(builder, nodeId, new JsonObject { ["agentId"] = agentId }, configure, node);
    }

    /// <summary>
    /// Adds a node that runs an agent defined here. The definition exists only in code: the graph can run but cannot
    /// be saved with it.
    /// </summary>
    public static GraphBuilder AddAgent(
        this GraphBuilder builder,
        string nodeId,
        AgentConfig agent,
        Action<AgentNodeSettings>? configure = null,
        Action<NodeBuilder>? node = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(agent);
        Add(builder, nodeId, new JsonObject { ["inline"] = true }, configure, node);
        AgentNodes.Inline.GetOrCreateValue(builder)[nodeId] = agent;
        return builder;
    }

    /// <summary>Declares a thread that several agent nodes can share.</summary>
    public static GraphBuilder AddThread(
        this GraphBuilder builder,
        string name,
        ThreadRetention retention = ThreadRetention.NewEachRun)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AgentNodes.RequireName(name, "Thread name");
        var settings = builder.Settings is { } current
            ? JsonNode.Parse(current.GetRawText())!.AsObject()
            : new JsonObject();
        if (settings["threads"] is not JsonObject threads)
            settings["threads"] = threads = new JsonObject();
        if (threads.ContainsKey(name))
            throw new InvalidOperationException($"Thread '{name}' is already declared.");
        threads[name] = new JsonObject { ["retention"] = retention.ToString() };
        return builder.WithSettings(AgentNodes.ToElement(settings));
    }

    /// <summary>A run config for every agent node, which a node's own is layered over.</summary>
    public static GraphBuilder WithRunConfig(this GraphBuilder builder, AgentRunConfig config)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);
        var current = builder.Settings is { } existing
            ? JsonNode.Parse(existing.GetRawText())!.AsObject()
            : new JsonObject();
        current["run"] = NodeRunConfigs.Keep(builder, string.Empty, config);
        return builder.WithSettings(AgentNodes.ToElement(current));
    }

    /// <summary>
    /// Run configs for the subagents of every agent node's agent. A node that has its own uses those instead.
    /// </summary>
    public static GraphBuilder WithSubAgentRunConfigs(this GraphBuilder builder, params SubAgentRunConfig[] configs)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configs);
        var current = builder.Settings is { } existing
            ? JsonNode.Parse(existing.GetRawText())!.AsObject()
            : new JsonObject();
        current["subAgentRuns"] = NodeRunConfigs.KeepSubAgents(builder, string.Empty, configs);
        return builder.WithSettings(AgentNodes.ToElement(current));
    }

    private static GraphBuilder Add(
        GraphBuilder builder,
        string nodeId,
        JsonObject config,
        Action<AgentNodeSettings>? configure,
        Action<NodeBuilder>? node)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AgentNodes.RequireName(nodeId, "Node id");
        var settings = new AgentNodeSettings();
        configure?.Invoke(settings);
        if (settings.Thread is not null)
            config["thread"] = settings.Thread;
        if (settings.Retention is { } retention)
            config["retention"] = retention.ToString();
        if (settings.Run is { } run)
            config["run"] = NodeRunConfigs.Keep(builder, nodeId, run);
        if (settings.SubAgentRuns is { } subAgentRuns)
            config["subAgentRuns"] = NodeRunConfigs.KeepSubAgents(builder, nodeId, subAgentRuns);
        if (settings.WithoutRequestInput)
            config["includeRequest"] = false;
        foreach (var (key, value) in settings.Output)
            config[key] = value?.DeepClone();
        var element = AgentNodes.ToElement(config);
        return builder.AddHandlerNode(nodeId, nodeId, AgentNodes.HandlerName, built =>
        {
            node?.Invoke(built);
            built.WithConfig(element);
            if (settings.Approval is { } approval)
                built.RequiresApproval(approval);
            if (settings.Input is { } input)
                built.WithInputTemplate(input);
        });
    }
}

/// <summary>The agent node of a graph document: <c>{ agentId: writer }</c>.</summary>
public sealed class AgentNodeKind : IGraphNodeKind
{
    public string HandlerName => AgentNodes.HandlerName;

    public IReadOnlyList<string> Keys { get; } =
    [
        "agentId", "agent", "agentFile", "thread", "retention", "run", "subAgentRuns",
        "includeRequest", "output", "outputMode",
        "union", "handoff"
    ];

    public IEnumerable<string> Validate(string nodeId, JsonElement config)
    {
        if (!AgentNodeSpec.TryRead(config, out _, out var error))
            yield return $"Node '{nodeId}': {error}";
    }
}

/// <summary>The shape a node's answer must take. Plain text when a node has none.</summary>
internal sealed record AgentNodeOutput
{
    public JsonElement? Schema { get; init; }

    public StructuredOutputMode Mode { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Union { get; init; }

    public IReadOnlyDictionary<string, string>? Handoff { get; init; }
}

internal sealed record AgentNodeSpec(string? AgentId, bool Inline, string? Thread, ThreadRetention? Retention)
{
    public AgentNodeOutput? Output { get; init; }

    /// <summary>The node's subagent run configs as the graph writes them.</summary>
    public JsonElement? SubAgentRuns { get; init; }

    /// <summary>The node's run config as the graph writes it.</summary>
    public JsonElement? Run { get; init; }

    /// <summary>An agent written in the graph's document.</summary>
    public JsonElement? Definition { get; init; }

    /// <summary>A file holding the agent, relative to the workflow file.</summary>
    public string? File { get; init; }

    public bool IncludeRequest { get; init; } = true;

    public static bool TryRead(JsonElement? element, out AgentNodeSpec config, out string error)
    {
        config = new AgentNodeSpec(null, false, null, null);
        error = string.Empty;
        if (element is not { ValueKind: JsonValueKind.Object } value)
        {
            error = "an agent node needs settings naming its agent.";
            return false;
        }

        var includeRequest = true;
        JsonElement? definition = null;
        string? file = null;
        JsonElement? run = null;
        JsonElement? subAgentRuns = null;
        JsonElement? schema = null;
        StructuredOutputMode? mode = null;
        Dictionary<string, JsonElement>? union = null;
        Dictionary<string, string>? handoff = null;
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "agent" when property.Value.ValueKind == JsonValueKind.Object:
                    definition = property.Value.Clone();
                    break;
                case "agentFile" when property.Value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(property.Value.GetString()):
                    file = property.Value.GetString();
                    break;
                case "includeRequest" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    includeRequest = property.Value.GetBoolean();
                    break;
                case "subAgentRuns" when NodeRunConfigs.IsSubAgentData(property.Value):
                    subAgentRuns = property.Value.Clone();
                    break;
                case "run" when NodeRunConfigs.IsData(property.Value):
                    run = property.Value.Clone();
                    break;
                case "output" when AgentNodes.IsObjectSchema(property.Value):
                    schema = property.Value.Clone();
                    break;
                case "outputMode" when property.Value.ValueKind == JsonValueKind.String &&
                    Enum.TryParse<StructuredOutputMode>(property.Value.GetString(), out var parsed) &&
                    Enum.IsDefined(parsed):
                    mode = parsed;
                    break;
                case "union" when property.Value.ValueKind == JsonValueKind.Object &&
                    property.Value.EnumerateObject().Count() > 1 &&
                    property.Value.EnumerateObject().All(variant =>
                        AgentNodes.IsName(variant.Name) && AgentNodes.IsObjectSchema(variant.Value)):
                    union = property.Value.EnumerateObject()
                        .ToDictionary(variant => variant.Name, variant => variant.Value.Clone(), StringComparer.Ordinal);
                    break;
                case "handoff" when property.Value.ValueKind == JsonValueKind.Object &&
                    property.Value.EnumerateObject().Any() &&
                    property.Value.EnumerateObject().All(target =>
                        AgentNodes.IsName(target.Name) && target.Value.ValueKind == JsonValueKind.String):
                    handoff = property.Value.EnumerateObject()
                        .ToDictionary(target => target.Name, target => target.Value.GetString()!, StringComparer.Ordinal);
                    break;
                case "agentId" when property.Value.ValueKind == JsonValueKind.String:
                    config = config with { AgentId = property.Value.GetString() };
                    break;
                case "inline" when property.Value.ValueKind is JsonValueKind.True:
                    config = config with { Inline = true };
                    break;
                case "thread" when property.Value.ValueKind == JsonValueKind.String:
                    config = config with { Thread = property.Value.GetString() };
                    break;
                case "retention" when AgentNodes.TryReadRetention(property.Value, out var retention):
                    config = config with { Retention = retention };
                    break;
                default:
                    error = $"'{property.Name}' is not a setting of an agent node, or has the wrong kind of value.";
                    return false;
            }
        }

        config = config with { SubAgentRuns = subAgentRuns, Run = run, IncludeRequest = includeRequest, Definition = definition, File = file };
        var kinds = (schema is null ? 0 : 1) + (union is null ? 0 : 1) + (handoff is null ? 0 : 1);
        if (kinds == 1)
        {
            config = config with
            {
                Output = new AgentNodeOutput
                {
                    Schema = schema,
                    Mode = mode ?? StructuredOutputMode.Native,
                    Union = union,
                    Handoff = handoff
                }
            };
        }

        if (kinds > 1)
            error = "a node has one kind of output: 'output', 'union', or 'handoff'.";
        else if (mode is not null && schema is null)
            error = "'outputMode' applies to 'output' only.";
        else if (new[] { config.Inline, !string.IsNullOrWhiteSpace(config.AgentId), definition is not null, file is not null }
                     .Count(named => named) != 1)
            error = "name exactly one agent.";
        else if (config.Thread is not null && config.Retention is not null)
            error = "a shared thread sets its own retention; set it on the thread.";
        return error.Length == 0;
    }
}

internal static partial class AgentNodes
{
    public const string HandlerName = "agent";

    // Inline definitions hold live objects, so they stay beside the builder rather than in the graph.
    public static readonly ConditionalWeakTable<GraphBuilder, Dictionary<string, AgentConfig>> Inline = new();

    // Workflow ids, node ids, and thread names become parts of thread ids, agent ids, and URLs.
    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex Name();

    /// <summary>The agents a builder defined in code, which its graph cannot hold.</summary>
    public static Dictionary<string, AgentConfig> InlineAgents(GraphBuilder builder) =>
        Inline.TryGetValue(builder, out var definitions)
            ? new Dictionary<string, AgentConfig>(definitions, StringComparer.Ordinal)
            : [];

    public static bool IsName(string? value) => value is not null && Name().IsMatch(value);

    // An answer's properties become the node's outputs, so its schema describes an object.
    public static bool IsObjectSchema(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        schema.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() == "object";

    public static JsonElement Schema(Type type, JsonSerializerOptions? serializerOptions)
    {
        var schema = AIJsonUtilities.CreateJsonSchema(
            type, serializerOptions: serializerOptions ?? AIJsonUtilities.DefaultOptions);
        return IsObjectSchema(schema)
            ? schema
            : throw new ArgumentException($"'{type.Name}' is not an object type, so it cannot be a node's output.");
    }

    public static void RequireName(string value, string what)
    {
        if (!IsName(value))
            throw new ArgumentException($"{what} '{value}' may use only letters, digits, '-', and '_'.");
    }

    public static bool TryReadRetention(JsonElement value, out ThreadRetention retention)
    {
        retention = default;
        return value.ValueKind == JsonValueKind.String &&
            Enum.TryParse(value.GetString(), ignoreCase: false, out retention) &&
            Enum.IsDefined(retention);
    }

    public static JsonElement ToElement(JsonObject value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }
}
