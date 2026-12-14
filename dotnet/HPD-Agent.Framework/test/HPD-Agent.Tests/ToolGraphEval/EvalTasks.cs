using System.Text.Json;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>One scripted model turn: tool calls, or the final text. The recorded form of a model response.</summary>
/// <param name="Calls">The tool calls of the turn (name, arguments as JSON); empty for a text turn.</param>
/// <param name="Text">The text of a text turn.</param>
internal sealed record ScriptTurn(IReadOnlyList<ScriptCall> Calls, string? Text = null)
{
    public static ScriptTurn Call(string name, string argumentsJson) => new([new ScriptCall(name, argumentsJson)]);

    /// <summary>A call of the graph tool: the plan sits under <c>arguments</c> of the model-choice envelope (no <c>invocation</c>, so synchronous).</summary>
    public static ScriptTurn Plan(string planJson) => Call(HPD.Agent.ToolGraph.ToolGraphTool.Name, "{\"arguments\":" + planJson + "}");

    public static ScriptTurn Say(string text) => new([], text);
}

/// <summary>A tool call: its name and its arguments object as JSON text.</summary>
internal sealed record ScriptCall(string Name, string ArgumentsJson);

/// <summary>What one task run came to, for the task's outcome check.</summary>
/// <param name="World">The fake world: every call the tools received.</param>
/// <param name="GraphResults">The results of the model's <c>execute_tool_graph</c> calls, in order.</param>
/// <param name="FinalText">The model's final text.</param>
internal sealed record EvalOutcome(EvalWorld World, IReadOnlyList<GraphCallResult> GraphResults, string FinalText)
{
    /// <summary>The last plan that ran (not one that was rejected), or null.</summary>
    public GraphCallResult? Ran => GraphResults.LastOrDefault(static result => !result.Rejected);

    public IReadOnlyList<EvalCall> CallsTo(string name) => World.CallsTo(name);
}

/// <summary>The result of one <c>execute_tool_graph</c> call.</summary>
/// <param name="Text">The result text the model received.</param>
internal sealed record GraphCallResult(string Text)
{
    private JsonDocument? _document;

    public JsonElement Json => (_document ??= JsonDocument.Parse(Text)).RootElement;

    /// <summary>Whether the plan was rejected (plan errors, nothing ran).</summary>
    public bool Rejected => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty("errors", out _);

    public string? Status => Rejected ? null : Json.GetProperty("status").GetString();

    /// <summary>The error codes of a rejected plan.</summary>
    public IReadOnlyList<string> ErrorCodes => !Rejected ? [] : [.. Json.GetProperty("errors").EnumerateArray().Select(static e => e.GetProperty("code").GetString()!)];

    /// <summary>The step with this id (or index text), or null.</summary>
    public JsonElement? Step(string id) => Rejected ? null : Json.GetProperty("steps").EnumerateArray()
        .Where(step => (step.TryGetProperty("id", out var value) ? value.GetString() : step.TryGetProperty("index", out var index) ? index.GetRawText() : null) == id)
        .Select(static step => (JsonElement?)step).FirstOrDefault();

    public string? StepStatus(string id) => Step(id)?.GetProperty("status").GetString();

    /// <summary>What the step's <c>show</c> selected.</summary>
    public JsonElement? Output(string id) => Step(id) is { } step && step.TryGetProperty("output", out var output) ? output : null;
}

/// <summary>
/// A task of the evaluation: the prompt, what a good model does (the script a replay run plays back), and the check of the
/// outcome. The check runs against what happened (the calls the fake tools received and the result statuses and values), never against
/// the plan text, so any plan that does the job passes.
/// </summary>
/// <param name="Id">Stable id.</param>
/// <param name="Title">What it exercises.</param>
/// <param name="Prompt">What the model is asked.</param>
/// <param name="UsesGraph">Whether a plan is the natural way to do it (a single call is not).</param>
/// <param name="Script">The turns of a good model, for replay runs and for testing the harness itself.</param>
/// <param name="Check">Null when the outcome is right, else why it is not.</param>
internal sealed record EvalTask(string Id, string Title, string Prompt, bool UsesGraph, IReadOnlyList<ScriptTurn> Script, Func<EvalOutcome, string?> Check);

/// <summary>The evaluation's tasks: ~20 over the DSL.</summary>
internal static class EvalTasks
{
    private static IReadOnlyList<ScriptTurn> PlanThenSay(string plan) => [ScriptTurn.Plan(plan), ScriptTurn.Say("Done.")];

    private static string? Expect(bool condition, string failure) => condition ? null : failure;

    private static string? Ran(EvalOutcome o, string status = "completed") =>
        o.Ran is null ? "no plan ran" : o.Ran.Status == status ? null : $"plan status {o.Ran.Status}, expected {status}";

    private static string? First(params string?[] failures) => failures.FirstOrDefault(static f => f is not null);

    public static IReadOnlyList<EvalTask> All { get; } =
    [
        new("single-call", "one tool call: no plan needed", "Get order o-1 and tell me its total.", false,
            [ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Say("The total is 40.")],
            o => Expect(o.CallsTo("GetOrder").Any(c => c.Text("id") == "o-1"), "GetOrder o-1 was not called")),

        new("parallel-reads", "independent reads run together", "Get orders o-1, o-2 and o-3, and the customer c-1.", true,
            PlanThenSay("""{"steps":[{"call":"GetOrder","args":{"id":"o-1"},"show":true},{"call":"GetOrder","args":{"id":"o-2"},"show":true},{"call":"GetOrder","args":{"id":"o-3"},"show":true},{"call":"GetCustomer","args":{"id":"c-1"},"show":true}]}"""),
            o => First(
                Expect(new[] { "o-1", "o-2", "o-3" }.All(id => o.CallsTo("GetOrder").Any(c => c.Text("id") == id)), "an order was not fetched"),
                Expect(o.CallsTo("GetCustomer").Any(c => c.Text("id") == "c-1"), "customer c-1 was not fetched"))),

        new("read-then-write", "a write uses a value a read returned", "Look up order o-2 and charge its total to it.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-2"}},{"call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"show":true}]}"""),
            o => Expect(o.CallsTo("Charge").Any(c => c.Text("orderId") == "o-2" && c.Number("amount") == 120), "o-2 was not charged 120")),

        new("each-over-list", "one call per item of a list", "Notify every customer who has an open order that their order is being processed.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"each":"${open.items}","as":"order","call":"Notify","args":{"customer":"${order.customer}","message":"Order ${order.id} is being processed"}}]}"""),
            o => Expect(new[] { "c-1", "c-2", "c-3" }.OrderBy(x => x).SequenceEqual(o.CallsTo("Notify").Select(c => c.Text("customer")).OrderBy(x => x)), "the three customers were not notified exactly once")),

        new("poll-until-done", "repeat until a condition holds", "Start the job 'index' and wait until it is done.", true,
            PlanThenSay("""{"steps":[{"id":"job","call":"StartJob","args":{"name":"index"}},{"id":"status","call":"JobStatus","args":{"jobId":"${job.jobId}"},"repeat":{"until":{"equals":["${status.state}","done"]},"max":10,"delay":"10ms"},"show":["state"]}]}"""),
            o => First(Ran(o), Expect(o.CallsTo("JobStatus").Count >= 3, "the job was not polled until done"),
                Expect(o.Ran!.Output("status")?.GetProperty("state").GetString() == "done", "the shown state is not done"))),

        new("choose-branch", "branch on a value", "Get order o-3. If its total is over 100 charge it, otherwise notify its customer that nothing is charged.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-3"}},{"choose":[{"when":{"gt":["${o.total}",100]},"steps":[{"call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"show":true}]},{"otherwise":true,"steps":[{"call":"Notify","args":{"customer":"${o.customer}","message":"Nothing is charged"}}]}]}]}"""),
            o => First(Expect(o.CallsTo("Charge").Any(c => c.Text("orderId") == "o-3" && c.Number("amount") == 250), "o-3 was not charged 250"),
                Expect(o.CallsTo("Notify").Count == 0, "the other branch ran"))),

        new("fallback", "a fallback replaces a failed step", "Get data from Flaky; if it fails, search for 'backup' instead.", true,
            PlanThenSay("""{"steps":[{"id":"data","call":"Flaky","args":{},"onError":{"fallback":[{"call":"Search","args":{"query":"backup"}}]},"show":true}]}"""),
            o => First(Expect(o.CallsTo("Flaky").Count == 1 && o.CallsTo("Flaky")[0].Failed, "Flaky did not fail once"),
                Expect(o.CallsTo("Search").Any(c => c.Text("query") == "backup"), "the fallback did not run"), Ran(o))),

        new("data-pipeline", "count and sum a list without the model", "How many open orders are there, and what is their combined total?", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"id":"n","from":"${open.items}","count":true,"show":true},{"id":"sum","from":"${open.items}","sum":"total","show":true}]}"""),
            o => First(Ran(o), Expect(o.Ran!.Output("n")?.GetDouble() == 3, "the count is not 3"), Expect(o.Ran!.Output("sum")?.GetDouble() == 190, "the sum is not 190"))),

        new("value-step", "compute a value from a result", "What is the price of order o-1 with 8% tax added?", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"id":"p","value":{"mul":["${o.total}",1.08]},"show":true}]}"""),
            o => First(Ran(o), Expect(Math.Abs((o.Ran!.Output("p")?.GetDouble() ?? 0) - 43.2) < 0.001, "the price is not 43.2"))),

        new("upstream-all-done", "run after steps whether or not they succeeded", "Look up customers c-1 and c-9, then, whatever the outcome, notify 'ops' that the lookups finished.", true,
            PlanThenSay("""{"steps":[{"id":"a","call":"GetCustomer","args":{"id":"c-1"}},{"id":"b","call":"GetCustomer","args":{"id":"c-9"}},{"call":"Notify","args":{"customer":"ops","message":"lookups finished"},"after":["a","b"],"when":{"upstream":"allDone"}}]}"""),
            o => First(Expect(o.CallsTo("Notify").Any(c => c.Text("customer") == "ops"), "ops was not notified"), Ran(o, "partial"))),

        new("group-then-after", "a group as one unit, then a step after it", "Charge order o-1 for 40 and notify c-1; once both are done, archive o-1.", true,
            PlanThenSay("""{"steps":[{"id":"g","steps":[{"call":"Charge","args":{"orderId":"o-1","amount":40}},{"call":"Notify","args":{"customer":"c-1","message":"Charged 40"}}]},{"call":"Archive","args":{"orderId":"o-1"},"after":["g"]}]}"""),
            o => Expect(o.World.Calls.Select(c => c.Name).SequenceEqual(["Charge", "Notify", "Archive"]), "the calls did not run in the order Charge, Notify, Archive")),

        new("show-selection", "return only some fields", "List the open orders; I only need their ids and totals.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"from":"${open.items}","pick":["id","total"],"show":true}]}"""),
            o => First(Ran(o), Expect(o.Ran!.Output("1") is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() == 3 &&
                list.EnumerateArray().All(item => item.EnumerateObject().Select(p => p.Name).OrderBy(x => x).SequenceEqual(["id", "total"])), "the shown list is not three {id,total} items"))),

        new("continue-on-error", "carry on after a failure", "Charge order o-big for its full amount. If that fails, carry on and notify customer c-9 that the payment was declined.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-big"}},{"id":"c","call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"onError":"continue"},{"call":"Notify","args":{"customer":"c-9","message":"Payment declined"},"after":["c"]}]}"""),
            o => First(Expect(o.CallsTo("Notify").Any(c => c.Text("customer") == "c-9"), "c-9 was not notified"), Ran(o, "partial"))),

        new("large-result-feeds-step", "a large result stays out of the model's context", "Get the big report and notify 'ops' how many rows it has.", true,
            PlanThenSay("""{"steps":[{"id":"r","call":"BigReport","args":{}},{"call":"Notify","args":{"customer":"ops","message":"Report rows: ${r.count}"}}]}"""),
            o => First(Expect(o.CallsTo("Notify").Any(c => c.Text("message") == "Report rows: 200"), "the notification does not say 200 rows"),
                Expect(o.Ran is { } ran && ran.Text.Length < 3000, "the large result reached the model"))),

        new("each-with-filter", "filter a list, then act on each item", "Charge every open order whose total is under 100.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"id":"small","from":"${open.items}","filter":{"lt":["${item.total}",100]}},{"each":"${small}","as":"o","call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"}}]}"""),
            o => Expect(new[] { "o-1", "o-4" }.SequenceEqual(o.CallsTo("Charge").Select(c => c.Text("orderId")).OrderBy(x => x)), "exactly o-1 and o-4 should be charged")),

        new("each-over-hits", "a read for every search hit", "Search for 'widgets' and fetch the order of each hit.", true,
            PlanThenSay("""{"steps":[{"id":"s","call":"Search","args":{"query":"widgets"}},{"id":"orders","each":"${s.hits}","as":"h","call":"GetOrder","args":{"id":"${h.id}"},"show":["total"]}]}"""),
            o => First(Ran(o), Expect(new[] { "o-1", "o-2" }.SequenceEqual(o.CallsTo("GetOrder").Select(c => c.Text("id")).OrderBy(x => x)), "o-1 and o-2 were not fetched"))),

        new("join-two-reads", "two reads, then a step that needs both", "Get order o-1 and customer c-1, then notify the customer by name with the order total.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"id":"c","call":"GetCustomer","args":{"id":"c-1"}},{"call":"Notify","args":{"customer":"${c.name}","message":"Your total is ${o.total}"}}]}"""),
            o => Expect(o.CallsTo("Notify").Any(c => c.Text("customer") == "Ada" && c.Text("message") == "Your total is 40"), "Ada was not told 'Your total is 40'")),

        new("stop-on-error", "stop the plan at the first failure", "Charge o-1 for 40, then o-big for 5000, then o-2 for 120, in this order. Stop at the first failure.", true,
            PlanThenSay("""{"steps":[{"call":"Charge","args":{"orderId":"o-1","amount":40}},{"call":"Charge","args":{"orderId":"o-big","amount":5000},"onError":"stop"},{"call":"Charge","args":{"orderId":"o-2","amount":120}}]}"""),
            o => First(Expect(o.CallsTo("Charge").Count == 2, "exactly two charges should have been tried"),
                Expect(!o.CallsTo("Charge").Any(c => c.Text("orderId") == "o-2"), "o-2 was charged after the failure"))),

        new("many-reads-capped", "many parallel reads under a concurrency cap", "Get all five orders o-1 to o-5.", true,
            PlanThenSay("""{"maxConcurrency":3,"steps":[{"call":"GetOrder","args":{"id":"o-1"}},{"call":"GetOrder","args":{"id":"o-2"}},{"call":"GetOrder","args":{"id":"o-3"}},{"call":"GetOrder","args":{"id":"o-4"}},{"call":"GetOrder","args":{"id":"o-5"}}]}"""),
            o => First(Ran(o), Expect(o.CallsTo("GetOrder").Count == 5, "five orders should have been fetched"))),

        new("conditional-step", "a step that runs only when a condition holds", "Get order o-1; only if it is open, archive it.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"call":"Archive","args":{"orderId":"${o.id}"},"when":{"equals":["${o.status}","open"]}}]}"""),
            o => Expect(o.CallsTo("Archive").Any(c => c.Text("orderId") == "o-1"), "o-1 was not archived")),
    ];
}
