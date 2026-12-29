using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Where the journals of durable plans live (048 9.10, 6.7c): a plan that runs as a background operation journals through the
/// store its agent already has. A <see cref="FileSessionStore"/> keeps them in a directory of its own beside the sessions; any other
/// session store keeps them in memory for as long as that store object lives (so a runtime rebuilt over the same in-memory store
/// finds them, and a process restart does not, like the sessions themselves).
/// </summary>
internal static class ToolGraphJournals
{
    private static readonly ConditionalWeakTable<object, IGraphJournalStore> Stores = new();
    private static readonly IGraphJournalStore NoStore = new InMemoryGraphJournalStore();

    public static IGraphJournalStore For(ISessionStore? sessions) => sessions switch
    {
        null => NoStore,
        FileSessionStore file => Stores.GetValue(file, static key => new JsonGraphJournalStore(((FileSessionStore)key).ToolGraphJournalDirectory)),
        _ => Stores.GetValue(sessions, static _ => new InMemoryGraphJournalStore())
    };
}

/// <summary>
/// What a restart needs to rebuild a plan run, kept once when the plan starts (048 9.10): the validated plan, the outer call and its
/// identity, the effective run policy, and where the operation lives. Stored as string metadata of the plan's ledger.
/// </summary>
internal sealed record ToolGraphPlanRecord
{
    public required string OperationId { get; init; }

    /// <summary>The id of the outer call: the plan id, which the step calls are linked to.</summary>
    public required string PlanId { get; init; }

    /// <summary>The plan as the tool body ran it (JSON).</summary>
    public required string Plan { get; init; }

    /// <summary>The effective <see cref="ToolGraphSettings"/> of the run (JSON): limits, schema flags, <c>CountApprovalWaits</c>.</summary>
    public required string Policy { get; init; }

    /// <summary>When the plan started: expressions that read the time read this on every resume.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    public required string FunctionName { get; init; }
    public string? AgentId { get; init; }
    public string? SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? ThreadExecutionId { get; init; }
    public string? TraceId { get; init; }

    /// <summary>The identity of the outer call (<see cref="Middleware.InvocationIdentity"/>), which the steps are parented to.</summary>
    public required string InvocationId { get; init; }
    public required string IdentityExecutionId { get; init; }
    public string? ProviderCallId { get; init; }
    public required string GroupId { get; init; }
    public int GroupOrder { get; init; }

    public ToolGraphSettings ReadPolicy() =>
        JsonSerializer.Deserialize(Policy, HPDJsonContext.Default.ToolGraphSettings) ?? new ToolGraphSettings();

    public static string WritePolicy(ToolGraphSettings config) => JsonSerializer.Serialize(config, HPDJsonContext.Default.ToolGraphSettings);

    internal Dictionary<string, string> ToMetadata()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operationId"] = OperationId,
            ["planId"] = PlanId,
            ["plan"] = Plan,
            ["policy"] = Policy,
            ["startedAt"] = StartedAt.ToString("O", CultureInfo.InvariantCulture),
            ["functionName"] = FunctionName,
            ["invocationId"] = InvocationId,
            ["identityExecutionId"] = IdentityExecutionId,
            ["groupId"] = GroupId,
            ["groupOrder"] = GroupOrder.ToString(CultureInfo.InvariantCulture)
        };
        void Put(string key, string? value)
        {
            if (value is not null)
                map[key] = value;
        }
        Put("agentId", AgentId);
        Put("sessionId", SessionId);
        Put("threadId", ThreadId);
        Put("threadExecutionId", ThreadExecutionId);
        Put("traceId", TraceId);
        Put("providerCallId", ProviderCallId);
        return map;
    }

    internal static ToolGraphPlanRecord FromMetadata(IReadOnlyDictionary<string, string> map)
    {
        string Get(string key) => map.TryGetValue(key, out var value) ? value : throw new InvalidOperationException($"The plan record has no '{key}'.");
        string? Opt(string key) => map.GetValueOrDefault(key);
        return new ToolGraphPlanRecord
        {
            OperationId = Get("operationId"),
            PlanId = Get("planId"),
            Plan = Get("plan"),
            Policy = Get("policy"),
            StartedAt = DateTimeOffset.Parse(Get("startedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            FunctionName = Get("functionName"),
            InvocationId = Get("invocationId"),
            IdentityExecutionId = Get("identityExecutionId"),
            GroupId = Get("groupId"),
            GroupOrder = int.Parse(Get("groupOrder"), CultureInfo.InvariantCulture),
            AgentId = Opt("agentId"),
            SessionId = Opt("sessionId"),
            ThreadId = Opt("threadId"),
            ThreadExecutionId = Opt("threadExecutionId"),
            TraceId = Opt("traceId"),
            ProviderCallId = Opt("providerCallId")
        };
    }
}

/// <summary>
/// The plan's own record in the journal store: one more execution, <c>{operationId}~plan</c>, whose first entry carries the
/// <see cref="ToolGraphPlanRecord"/> and whose later entries are what the plan learned while it ran and a restart needs: the
/// active running time at each checkpoint, the calls whose tool body started (their effect may exist), the graphs the plan ran for
/// groups and fallbacks, and whether the plan stopped on purpose. Ending it ends the plan: it is then never resumed.
/// </summary>
/// <remarks>
/// Entries are Graph's <see cref="ExpressionValueRecordedEntry"/> (a keyed value with a function name), the one entry kind that
/// carries a value and no meaning of its own to the orchestrator; nothing but this class reads them. The Graph execution of the
/// plan itself is <c>{operationId}</c>.
/// </remarks>
internal sealed class ToolGraphPlanLedger : IAsyncDisposable
{
    /// <summary>The <see cref="ExecutionStartedEntry.GraphId"/> of a plan ledger (what tells it from the plan's graph executions).</summary>
    public const string GraphId = "toolgraph.plan";

    private const string Function = "toolgraph.ledger";

    private readonly IGraphJournalStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _effects = new(StringComparer.Ordinal);
    private readonly List<(string Id, string Items)> _inner = [];
    private long _length;
    private bool _closed;

    private ToolGraphPlanLedger(IGraphJournalStore store, ToolGraphPlanRecord record)
    {
        _store = store;
        Record = record;
    }

    public ToolGraphPlanRecord Record { get; }

    /// <summary>The active running time of the plan at its last checkpoint: what the deadline has used (downtime and approval waits excluded).</summary>
    public TimeSpan Active { get; private set; }

    /// <summary>How many times the plan was resumed.</summary>
    public int Resumes { get; private set; }

    /// <summary>The plan stopped on purpose (interrupted): a restart does not resume it by itself.</summary>
    public bool Interrupted { get; private set; }

    /// <summary>The plan is over: it is never resumed.</summary>
    public bool Ended { get; private set; }

    /// <summary>The calls whose body started, as <c>{execution}|{path}|{iteration}</c> keys.</summary>
    public IReadOnlySet<string> EffectStarted => _effects;

    /// <summary>The graphs groups and fallbacks ran, in the order they started: their execution ids and the items around the step that held them.</summary>
    public IReadOnlyList<(string Id, string Items)> Inner => _inner;

    public static string IdOf(string operationId) => operationId + "~plan";

    /// <summary>The key of a call's effect marker: the graph execution that holds its node, the node's path and its loop pass.</summary>
    public static string EffectKey(string executionId, string path, int iteration) => $"{executionId}|{path}|{iteration.ToString(CultureInfo.InvariantCulture)}";

    public static async Task<ToolGraphPlanLedger> CreateAsync(
        IGraphJournalStore store, ToolGraphPlanRecord record, string? ownerKey, CancellationToken cancellationToken = default)
    {
        var ledger = new ToolGraphPlanLedger(store, record);
        await store.AppendAsync(IdOf(record.OperationId), 0,
        [
            new ExecutionStartedEntry
            {
                Sequence = 0,
                At = DateTimeOffset.UtcNow,
                GraphId = GraphId,
                GraphVersion = "1",
                GraphChecksum = "plan",
                OwnerKey = ownerKey,
                Metadata = record.ToMetadata()
            }
        ], cancellationToken).ConfigureAwait(false);
        ledger._length = 1;
        return ledger;
    }

    /// <summary>The ledger of an operation, or null when it has none.</summary>
    public static async Task<ToolGraphPlanLedger?> OpenAsync(IGraphJournalStore store, string operationId, CancellationToken cancellationToken = default)
    {
        var entries = await store.ReadAsync(IdOf(operationId), 0, cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0 || entries[0] is not ExecutionStartedEntry { GraphId: GraphId, Metadata: { } metadata })
            return null;
        var ledger = new ToolGraphPlanLedger(store, ToolGraphPlanRecord.FromMetadata(metadata)) { _length = entries.Count };
        foreach (var entry in entries.Skip(1))
        {
            switch (entry)
            {
                case ExpressionValueRecordedEntry { Function: Function } recorded:
                    ledger.Apply(recorded.Key, recorded.Value);
                    break;
                case ExecutionEndedEntry:
                    ledger.Ended = true;
                    break;
            }
        }
        return ledger;
    }

    private void Apply(string kind, JsonElement value)
    {
        switch (kind)
        {
            case "active":
                Active = TimeSpan.FromMilliseconds(value.GetInt64());
                break;
            case "effect":
                _effects.Add(value.GetString()!);
                break;
            case "inner":
                _inner.Add((value.GetProperty("id").GetString()!, value.GetProperty("items").GetString()!));
                break;
            case "resumed":
                Resumes = value.GetInt32();
                Interrupted = false;
                break;
            case "interrupted":
                Interrupted = true;
                break;
        }
    }

    /// <summary>Records the active running time so far. The time between two checkpoints is lost by a crash: the plan gets that much more.</summary>
    /// <param name="clock">Read when it is this checkpoint's turn to be written, so of two at once the later one has the later time.</param>
    public Task CheckpointAsync(Func<TimeSpan> clock)
    {
        TimeSpan active = default;
        return AppendAsync("active", () => Number((long)(active = clock()).TotalMilliseconds), () => Active = active);
    }

    /// <summary>Records that the tool body of a call is about to run. Awaited before the body: it is on disk before the effect can exist.</summary>
    public Task EffectStartedAsync(string key) => AppendAsync("effect", () => Text(key), () => _effects.Add(key));

    /// <summary>Records a graph a group or fallback is about to run.</summary>
    public Task InnerAsync(string id, string items)
    {
        lock (_inner)
        {
            if (_inner.Any(known => known.Id == id))
                return Task.CompletedTask;
        }
        return AppendAsync("inner", () => Object(("id", id), ("items", items)), () =>
        {
            lock (_inner)
                _inner.Add((id, items));
        });
    }

    public Task ResumedAsync() => AppendAsync("resumed", () => Number(Resumes + 1), () =>
    {
        Resumes++;
        Interrupted = false;
    });

    public Task InterruptedAsync() => AppendAsync("interrupted", () => Text("interrupted"), () => Interrupted = true);

    /// <summary>The plan is over for good (finished, failed, cancelled, timed out): it is never resumed.</summary>
    public async Task EndAsync(GraphExecutionStatus status, string? code = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Ended)
                return;
            await _store.AppendAsync(IdOf(Record.OperationId), _length,
            [
                new ExecutionEndedEntry
                {
                    Sequence = _length,
                    At = DateTimeOffset.UtcNow,
                    Status = status,
                    Error = code is null ? null : new GraphJournalError { Message = code, Code = code }
                }
            ]).ConfigureAwait(false);
            _length++;
            Ended = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The run that wrote here is over, whether the plan is or not. A step it no longer waits for writes nothing more: the plan may
    /// be running again, with this ledger opened anew. Such a write fails, so a call whose body would start now does not run.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _closed = true;
        _gate.Release();
    }

    private async Task AppendAsync(string kind, Func<JsonElement> value, Action applied)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed)
                throw new OperationCanceledException("The run of this plan is over.");
            if (Ended)
                return;
            await _store.AppendAsync(IdOf(Record.OperationId), _length,
            [
                new ExpressionValueRecordedEntry { Sequence = _length, At = DateTimeOffset.UtcNow, Key = kind, Function = Function, Value = value() }
            ]).ConfigureAwait(false);
            _length++;
            applied();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static JsonElement Number(long value) => Write(writer => writer.WriteNumberValue(value));

    private static JsonElement Text(string value) => Write(writer => writer.WriteStringValue(value));

    private static JsonElement Object(params (string Name, string Value)[] members) => Write(writer =>
    {
        writer.WriteStartObject();
        foreach (var (name, value) in members)
            writer.WriteString(name, value);
        writer.WriteEndObject();
    });

    private static JsonElement Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            write(writer);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>The plan ledgers that are not over, oldest first; those of one owner (a thread) when it is given.</summary>
    public static async Task<IReadOnlyList<ToolGraphPlanLedger>> ListUnfinishedAsync(
        IGraphJournalStore store, string? ownerKey, CancellationToken cancellationToken = default)
    {
        var found = new List<ToolGraphPlanLedger>();
        foreach (var execution in await store.ListUnfinishedAsync(ownerKey, cancellationToken).ConfigureAwait(false))
        {
            if (execution.GraphId == GraphId && execution.Started.Metadata is { } metadata &&
                await OpenAsync(store, ToolGraphPlanRecord.FromMetadata(metadata).OperationId, cancellationToken).ConfigureAwait(false) is { } ledger)
                found.Add(ledger);
        }
        return found;
    }
}

/// <summary>
/// The graph Graph runs never decides replay: every node of it is idempotent to Graph. The plan's executor decides for each call
/// (a call that was waiting for an approval, or had not started its body, has no effect to be unknown), so the compiled policies
/// are kept here by node id and the graph handed to Graph has none (048 9.10; Graph's own decision cannot tell a call that started
/// its body from one that only reached the start of its node).
/// </summary>
internal static class ToolGraphReplays
{
    public static (GraphConfig Graph, Dictionary<string, NodeReplayPolicy> Replays, Dictionary<string, NodeConfig> Nodes) Neutralize(GraphConfig graph)
    {
        var replays = new Dictionary<string, NodeReplayPolicy>(StringComparer.Ordinal);
        var nodes = new Dictionary<string, NodeConfig>(StringComparer.Ordinal);
        return (Walk(graph), replays, nodes);

        GraphConfig Walk(GraphConfig current) => current with
        {
            Nodes = current.Nodes.ToDictionary(static pair => pair.Key, pair => Node(pair.Value), StringComparer.Ordinal)
        };

        NodeConfig Node(NodeConfig node)
        {
            replays[node.Id] = node.Replay;
            nodes[node.Id] = node;
            return node with
            {
                Replay = NodeReplayPolicy.Idempotent,
                SubGraph = node.SubGraph is null ? null : Walk(node.SubGraph),
                MapProcessorGraph = node.MapProcessorGraph is null ? null : Walk(node.MapProcessorGraph)
            };
        }
    }
}
