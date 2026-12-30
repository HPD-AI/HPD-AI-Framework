using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>One call a fake tool received.</summary>
/// <param name="Name">The tool.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="GroupId">The invocation group it ran in: the calls of one plan layer share it.</param>
/// <param name="StartMs">When the body started, in milliseconds since the world was created.</param>
/// <param name="EndMs">When the body ended.</param>
/// <param name="Failed">Whether the body threw.</param>
internal sealed record EvalCall(string Name, JsonElement Arguments, string GroupId, double StartMs, double EndMs, bool Failed)
{
    public string Text(string property) => Arguments.TryGetProperty(property, out var value)
        ? value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()
        : "";

    /// <summary>The numeric argument (a number or numeric text); NaN when absent or not a number.</summary>
    public double Number(string property) => Arguments.TryGetProperty(property, out var value)
        ? value.ValueKind == JsonValueKind.Number ? value.GetDouble()
            : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN
        : double.NaN;
}

/// <summary>
/// The deterministic fake world of the evaluation: an order system with a few read-only and state-changing tools, each with a
/// fixed delay, that records every call it receives (what ran, in what order, and when). One world per task run.
/// </summary>
internal sealed class EvalWorld
{
    /// <summary>What a call does before its fixed delay: a test makes the order of the calls certain here.</summary>
    public Func<EvalWorld, string, CancellationToken, Task>? BeforeDelay { get; init; }

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<EvalCall> _calls = new();
    private int _flakyCalls;
    private readonly ConcurrentDictionary<string, int> _polls = new();
    private int _jobs;

    /// <summary>Every call, in the order the tools started them.</summary>
    public IReadOnlyList<EvalCall> Calls => _calls.OrderBy(static call => call.StartMs).ToList();

    public IReadOnlyList<EvalCall> CallsTo(string name) => Calls.Where(call => call.Name == name).ToList();

    private static readonly (string Id, string Customer, int Total, string Status)[] Orders =
    [
        ("o-1", "c-1", 40, "open"), ("o-2", "c-2", 120, "open"), ("o-3", "c-1", 250, "shipped"),
        ("o-4", "c-3", 30, "open"), ("o-5", "c-2", 15, "closed"), ("o-big", "c-9", 5000, "open")
    ];

    private static readonly Dictionary<string, string> Customers = new(StringComparer.Ordinal)
    {
        ["c-1"] = "Ada", ["c-2"] = "Grace", ["c-3"] = "Edsger"
    };

    private const string OrderShape = """{"type":"object","properties":{"id":{"type":"string"},"customer":{"type":"string"},"total":{"type":"integer"},"status":{"type":"string"}},"required":["id","customer","total","status"]}""";

    /// <summary>The tools of the world.</summary>
    public IReadOnlyList<AIFunction> Tools()
    {
        return
        [
            Tool("ListOrders", "Lists orders, optionally only those with a status (open, shipped, closed).", true, 20,
                """{"type":"object","properties":{"status":{"type":"string"}}}""",
                """{"type":"object","properties":{"items":{"type":"array","items":""" + OrderShape + """},"total":{"type":"integer"}},"required":["items","total"]}""",
                args =>
                {
                    var status = args.TryGetProperty("status", out var s) ? s.GetString() : null;
                    var items = Orders.Where(o => o.Id != "o-big" && (status is null || o.Status == status)).Select(Order).ToList();
                    return new JsonObject { ["items"] = new JsonArray(items.ToArray()), ["total"] = items.Count };
                }),
            Tool("GetOrder", "Gets one order by id.", true, 40,
                """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""", OrderShape,
                args =>
                {
                    var id = args.GetProperty("id").GetString();
                    var order = Orders.FirstOrDefault(o => o.Id == id);
                    return order.Id is null ? throw new InvalidOperationException("order not found") : Order(order);
                }),
            Tool("GetCustomer", "Gets one customer by id.", true, 80,
                """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""",
                """{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"},"tier":{"type":"string"}},"required":["id","name","tier"]}""",
                args =>
                {
                    var id = args.GetProperty("id").GetString()!;
                    return Customers.TryGetValue(id, out var name)
                        ? new JsonObject { ["id"] = id, ["name"] = name, ["tier"] = "gold" }
                        : throw new InvalidOperationException("customer not found");
                }),
            Tool("Charge", "Charges an order. Amounts over 1000 are declined.", false, 30,
                """{"type":"object","properties":{"orderId":{"type":"string"},"amount":{"type":"number"}},"required":["orderId","amount"]}""",
                """{"type":"object","properties":{"chargeId":{"type":"string"},"status":{"type":"string"}},"required":["chargeId","status"]}""",
                args => args.GetProperty("amount").GetDouble() > 1000
                    ? throw new InvalidOperationException("payment declined")
                    : new JsonObject { ["chargeId"] = "ch-" + args.GetProperty("orderId").GetString(), ["status"] = "charged" }),
            Tool("Notify", "Sends a message to a customer.", false, 10,
                """{"type":"object","properties":{"customer":{"type":"string"},"message":{"type":"string"}},"required":["customer","message"]}""",
                """{"type":"object","properties":{"sent":{"type":"boolean"}},"required":["sent"]}""",
                _ => new JsonObject { ["sent"] = true }),
            Tool("Archive", "Archives an order.", false, 15,
                """{"type":"object","properties":{"orderId":{"type":"string"}},"required":["orderId"]}""",
                """{"type":"object","properties":{"archived":{"type":"boolean"}},"required":["archived"]}""",
                _ => new JsonObject { ["archived"] = true }),
            Tool("StartJob", "Starts a background job.", false, 10,
                """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"]}""",
                _ => new JsonObject { ["jobId"] = "job-" + Interlocked.Increment(ref _jobs) }),
            Tool("JobStatus", "Gets the state of a job: running, then done.", true, 5,
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"]}""",
                """{"type":"object","properties":{"state":{"type":"string"},"progress":{"type":"integer"}},"required":["state","progress"]}""",
                args =>
                {
                    var polls = _polls.AddOrUpdate(args.GetProperty("jobId").GetString()!, 1, static (_, n) => n + 1);
                    return new JsonObject { ["state"] = polls >= 3 ? "done" : "running", ["progress"] = Math.Min(100, polls * 40) };
                }),
            Tool("Search", "Searches titles. Returns hits with ids.", true, 30,
                """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""",
                """{"type":"object","properties":{"hits":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"}},"required":["id","title"]}}},"required":["hits"]}""",
                args => args.GetProperty("query").GetString() switch
                {
                    "widgets" => Hits(("o-1", "Blue widget"), ("o-2", "Red widget")),
                    "backup" => Hits(("b-1", "Backup copy")),
                    _ => Hits()
                }),
            Tool("BigReport", "Returns a large report of 200 rows and the row count.", true, 60,
                """{"type":"object","properties":{}}""",
                """{"type":"object","properties":{"rows":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer"},"value":{"type":"integer"}},"required":["id","value"]}},"count":{"type":"integer"}},"required":["rows","count"]}""",
                _ => new JsonObject
                {
                    ["rows"] = new JsonArray(Enumerable.Range(1, 200).Select(i => (JsonNode)new JsonObject { ["id"] = i, ["value"] = i * 7 }).ToArray()),
                    ["count"] = 200
                }),
            Tool("Flaky", "Returns data; fails the first time it is called.", true, 10,
                """{"type":"object","properties":{}}""",
                """{"type":"object","properties":{"data":{"type":"string"}},"required":["data"]}""",
                _ => Interlocked.Increment(ref _flakyCalls) == 1
                    ? throw new InvalidOperationException("temporarily unavailable")
                    : new JsonObject { ["data"] = "ok" })
        ];
    }

    private static JsonNode Order((string Id, string Customer, int Total, string Status) o) =>
        new JsonObject { ["id"] = o.Id, ["customer"] = o.Customer, ["total"] = o.Total, ["status"] = o.Status };

    private static JsonNode Hits(params (string Id, string Title)[] hits) =>
        new JsonObject { ["hits"] = new JsonArray(hits.Select(h => (JsonNode)new JsonObject { ["id"] = h.Id, ["title"] = h.Title }).ToArray()) };

    private AIFunction Tool(
        string name, string description, bool readOnly, int delayMs, string argumentsSchema, string resultSchema, Func<JsonElement, JsonNode> body) =>
        HPDAIFunctionFactory.Create(
            async (arguments, context, cancellationToken) =>
            {
                var json = arguments.GetJson().Clone();
                var start = _clock.Elapsed.TotalMilliseconds;
                var failed = false;
                try
                {
                    if (BeforeDelay is { } before)
                        await before(this, name, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(body(json).ToJsonString());
                    return document.RootElement.Clone();
                }
                catch
                {
                    failed = true;
                    throw;
                }
                finally
                {
                    _calls.Enqueue(new EvalCall(name, json, context.InvocationIdentity.GroupId, start, _clock.Elapsed.TotalMilliseconds, failed));
                }
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Description = description,
                ReadOnly = readOnly,
                FunctionPermission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = false, Authority = "function/" + name, Source = PermissionDeclarationSource.FrameworkDefault
                },
                SchemaProvider = () => JsonDocument.Parse(argumentsSchema).RootElement.Clone(),
                ReturnJsonSchema = JsonDocument.Parse(resultSchema).RootElement.Clone()
            });
}
