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

    /// <summary>Every value a plan result showed (the <c>output</c> of its steps, whatever the step ids are), or nothing when no plan ran.</summary>
    public IReadOnlyList<JsonElement> ShownOutputs => [.. GraphResults.Where(static r => !r.Rejected).SelectMany(static r => Outputs(r.Json))];

    /// <summary>Every number the model could have reported: the numbers in the shown plan outputs and in its final text.</summary>
    public IReadOnlyList<double> ReportedNumbers => [.. ShownOutputs.SelectMany(static v => Numbers(v)),
        .. System.Text.RegularExpressions.Regex.Matches(FinalText.Replace(",", "", StringComparison.Ordinal), @"\d+(?:\.\d+)?")
            .Select(static m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture))];

    private static IEnumerable<JsonElement> Outputs(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "output") yield return property.Value;
                else foreach (var inner in Outputs(property.Value)) yield return inner;
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                foreach (var inner in Outputs(item)) yield return inner;
    }

    private static IEnumerable<double> Numbers(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number: yield return element.GetDouble(); break;
            case JsonValueKind.Object: foreach (var p in element.EnumerateObject()) foreach (var n in Numbers(p.Value)) yield return n; break;
            case JsonValueKind.Array: foreach (var i in element.EnumerateArray()) foreach (var n in Numbers(i)) yield return n; break;
        }
    }

    /// <summary>Every array inside the shown outputs, at any depth.</summary>
    public IReadOnlyList<JsonElement> ShownArrays => [.. ShownOutputs.SelectMany(static v => Arrays(v))];

    private static IEnumerable<JsonElement> Arrays(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            yield return element;
            foreach (var item in element.EnumerateArray())
                foreach (var inner in Arrays(item)) yield return inner;
        }
        else if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                foreach (var inner in Arrays(property.Value)) yield return inner;
    }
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
/// outcome. The check runs against what happened (the calls the fake tools received, the values the plan showed and the final text),
/// never against the plan text, the step ids the model chose, the exact wording of a message or the plan's status, and it holds
/// when no plan was used at all (a direct-call answer passes on its outcome; the report's "used the graph" column flags it).
/// </summary>
/// <param name="Id">Stable id.</param>
/// <param name="Title">What it exercises.</param>
/// <param name="Prompt">What the model is asked.</param>
/// <param name="UsesGraph">Whether a plan is the natural way to do it (a single call is not).</param>
/// <param name="Script">The turns of a good model, for replay runs and for testing the harness itself.</param>
/// <param name="Check">Null when the outcome is right, else why it is not. It holds in every configuration, the baseline included.</param>
internal sealed record EvalTask(string Id, string Title, string Prompt, bool UsesGraph, IReadOnlyList<ScriptTurn> Script, Func<EvalOutcome, string?> Check)
{
    /// <summary>The turns of a good model that has no graph tool and calls the tools itself: the script of the baseline configuration.</summary>
    public IReadOnlyList<ScriptTurn> DirectScript { get; init; } = [];

    /// <summary>
    /// A check that only makes sense when a plan is available (for example, that a plan kept a large result out of the model's context).
    /// It is judged, and fails the task, in the graph configurations; the baseline reports it as "n/a (graph-only)" and never fails on it.
    /// </summary>
    public Func<EvalOutcome, string?>? GraphOnlyCheck { get; init; }
}

/// <summary>The evaluation's tasks: ~20 over the DSL. Each check judges the outcome (the world's state and what was reported), not the reference plan's shape.</summary>
internal static class EvalTasks
{
    private static IReadOnlyList<ScriptTurn> PlanThenSay(string plan) => [ScriptTurn.Plan(plan), ScriptTurn.Say("Done.")];

    private static string? Expect(bool condition, string failure) => condition ? null : failure;

    private static string? First(params string?[] failures) => failures.FirstOrDefault(static f => f is not null);

    private static bool Is(double value, double expected) => Math.Abs(value - expected) < 0.001;

    private static IReadOnlyList<string> Ids(IEnumerable<EvalCall> calls, string property) => [.. calls.Select(c => c.Text(property)).OrderBy(static x => x, StringComparer.Ordinal)];

    private static bool Says(EvalCall call, string text) => call.Text("message").Contains(text, StringComparison.OrdinalIgnoreCase);

    private static bool Reported(EvalOutcome o, double number) => o.ReportedNumbers.Any(n => Is(n, number));

    /// <summary>The tasks, with the turns of a good direct-calling model (the baseline's script) added to each.</summary>
    public static IReadOnlyList<EvalTask> All => _all ??= [.. Core.Select(static task => task with { DirectScript = DirectScripts[task.Id] })];

    private static IReadOnlyList<EvalTask>? _all;

    private static ScriptTurn Together(params (string Name, string Arguments)[] calls) => new([.. calls.Select(static c => new ScriptCall(c.Name, c.Arguments))]);

    private static ScriptTurn Call(string name, string arguments) => ScriptTurn.Call(name, arguments);

    private static ScriptTurn Say(string text) => ScriptTurn.Say(text);

    /// <summary>What a good model does without a graph tool: the same work as direct tool calls (independent calls together in one turn).</summary>
    private static Dictionary<string, IReadOnlyList<ScriptTurn>> DirectScripts { get; } = new(StringComparer.Ordinal)
    {
        ["single-call"] = [Call("GetOrder", """{"id":"o-1"}"""), Say("The total is 40.")],
        ["parallel-reads"] = [Together(("GetOrder", """{"id":"o-1"}"""), ("GetOrder", """{"id":"o-2"}"""), ("GetOrder", """{"id":"o-3"}"""), ("GetCustomer", """{"id":"c-1"}""")), Say("Done.")],
        ["read-then-write"] = [Call("GetOrder", """{"id":"o-2"}"""), Call("Charge", """{"orderId":"o-2","amount":120}"""), Say("Charged 120.")],
        ["each-over-list"] = [Call("ListOrders", """{"status":"open"}"""),
            Together(("Notify", """{"customer":"c-1","message":"Order o-1 is being processed"}"""), ("Notify", """{"customer":"c-2","message":"Order o-2 is being processed"}"""), ("Notify", """{"customer":"c-3","message":"Order o-4 is being processed"}""")), Say("Done.")],
        ["poll-until-done"] = [Call("StartJob", """{"name":"index"}"""), Call("JobStatus", """{"jobId":"job-1"}"""), Call("JobStatus", """{"jobId":"job-1"}"""), Call("JobStatus", """{"jobId":"job-1"}"""), Say("Done.")],
        ["choose-branch"] = [Call("GetOrder", """{"id":"o-3"}"""), Call("Charge", """{"orderId":"o-3","amount":250}"""), Say("Charged 250.")],
        ["fallback"] = [Call("Flaky", "{}"), Call("Search", """{"query":"backup"}"""), Say("Used the backup.")],
        ["data-pipeline"] = [Call("ListOrders", """{"status":"open"}"""), Say("There are 3 open orders worth 190 in total.")],
        ["value-step"] = [Call("GetOrder", """{"id":"o-1"}"""), Say("It is 43.2 with tax.")],
        ["upstream-all-done"] = [Together(("GetCustomer", """{"id":"c-1"}"""), ("GetCustomer", """{"id":"c-9"}""")), Call("Notify", """{"customer":"ops","message":"lookups finished"}"""), Say("Done.")],
        ["group-then-after"] = [Together(("Charge", """{"orderId":"o-1","amount":40}"""), ("Notify", """{"customer":"c-1","message":"Charged 40"}""")), Call("Archive", """{"orderId":"o-1"}"""), Say("Done.")],
        ["show-selection"] = [Call("ListOrders", """{"status":"open"}"""), Say("o-1: 40, o-2: 120, o-4: 30.")],
        ["continue-on-error"] = [Call("GetOrder", """{"id":"o-big"}"""), Call("Charge", """{"orderId":"o-big","amount":5000}"""), Call("Notify", """{"customer":"c-9","message":"Payment declined"}"""), Say("Done.")],
        ["large-result-feeds-step"] = [Call("BigReport", "{}"), Call("Notify", """{"customer":"ops","message":"Report rows: 200"}"""), Say("Done.")],
        ["each-with-filter"] = [Call("ListOrders", """{"status":"open"}"""), Together(("Charge", """{"orderId":"o-1","amount":40}"""), ("Charge", """{"orderId":"o-4","amount":30}""")), Say("Done.")],
        ["each-over-hits"] = [Call("Search", """{"query":"widgets"}"""), Together(("GetOrder", """{"id":"o-1"}"""), ("GetOrder", """{"id":"o-2"}""")), Say("Done.")],
        ["join-two-reads"] = [Together(("GetOrder", """{"id":"o-1"}"""), ("GetCustomer", """{"id":"c-1"}""")), Call("Notify", """{"customer":"Ada","message":"Your total is 40"}"""), Say("Done.")],
        ["stop-on-error"] = [Call("Charge", """{"orderId":"o-1","amount":40}"""), Call("Charge", """{"orderId":"o-big","amount":5000}"""), Say("The second charge failed, so I stopped.")],
        ["many-reads-capped"] = [Together(("GetOrder", """{"id":"o-1"}"""), ("GetOrder", """{"id":"o-2"}"""), ("GetOrder", """{"id":"o-3"}"""), ("GetOrder", """{"id":"o-4"}"""), ("GetOrder", """{"id":"o-5"}""")), Say("Done.")],
        ["conditional-step"] = [Call("GetOrder", """{"id":"o-1"}"""), Call("Archive", """{"orderId":"o-1"}"""), Say("Archived.")],
    };

    private static IReadOnlyList<EvalTask> Core { get; } =
    [
        new("single-call", "one tool call: no plan needed", "Get order o-1 and tell me its total.", false,
            [ScriptTurn.Call("GetOrder", """{"id":"o-1"}"""), ScriptTurn.Say("The total is 40.")],
            o => First(Expect(o.CallsTo("GetOrder").Any(c => c.Text("id") == "o-1"), "GetOrder o-1 was not called"),
                Expect(Reported(o, 40), "the total 40 was not reported"))),

        new("parallel-reads", "independent reads run together", "Get orders o-1, o-2 and o-3, and the customer c-1.", true,
            PlanThenSay("""{"steps":[{"call":"GetOrder","args":{"id":"o-1"},"show":true},{"call":"GetOrder","args":{"id":"o-2"},"show":true},{"call":"GetOrder","args":{"id":"o-3"},"show":true},{"call":"GetCustomer","args":{"id":"c-1"},"show":true}]}"""),
            o => First(
                Expect(new[] { "o-1", "o-2", "o-3" }.All(id => o.CallsTo("GetOrder").Any(c => c.Text("id") == id)), "an order was not fetched"),
                Expect(o.CallsTo("GetCustomer").Any(c => c.Text("id") == "c-1"), "customer c-1 was not fetched"),
                Expect(o.World.Calls.All(static c => c.Name is "GetOrder" or "GetCustomer"), "a call other than the reads was made"))),

        new("read-then-write", "a write uses a value a read returned", "Look up order o-2 and charge its total to it.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-2"}},{"call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"show":true}]}"""),
            o => Expect(o.CallsTo("Charge") is [var charge] && charge.Text("orderId") == "o-2" && Is(charge.Number("amount"), 120), "o-2 was not charged 120 exactly once (and nothing else)")),

        new("each-over-list", "one call per item of a list", "Notify every customer who has an open order that their order is being processed.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"each":"${open.items}","as":"order","call":"Notify","args":{"customer":"${order.customer}","message":"Order ${order.id} is being processed"}}]}"""),
            o => Expect(new[] { "c-1", "c-2", "c-3" }.SequenceEqual(Ids(o.CallsTo("Notify"), "customer")), "the three customers were not notified exactly once")),

        new("poll-until-done", "repeat until a condition holds", "Start the job 'index' and wait until it is done.", true,
            PlanThenSay("""{"steps":[{"id":"job","call":"StartJob","args":{"name":"index"}},{"id":"status","call":"JobStatus","args":{"jobId":"${job.jobId}"},"repeat":{"until":{"equals":["${status.state}","done"]},"max":10,"delay":"10ms"},"show":["state"]}]}"""),
            // The world decides: a job reports done on its third poll, so three polls of the job that was started mean it was waited for.
            o => First(Expect(o.CallsTo("StartJob") is [var start] && start.Text("name") == "index", "the job 'index' was not started exactly once"),
                Expect(o.CallsTo("JobStatus").Count(c => c.Text("jobId") == "job-1") >= 3, "the job was not polled until done"))),

        new("choose-branch", "branch on a value", "Get order o-3. If its total is over 100 charge it, otherwise notify its customer that nothing is charged.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-3"}},{"choose":[{"when":{"gt":["${o.total}",100]},"steps":[{"call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"show":true}]},{"otherwise":true,"steps":[{"call":"Notify","args":{"customer":"${o.customer}","message":"Nothing is charged"}}]}]}]}"""),
            o => First(Expect(o.CallsTo("Charge") is [var charge] && charge.Text("orderId") == "o-3" && Is(charge.Number("amount"), 250), "o-3 was not charged 250 exactly once"),
                Expect(o.CallsTo("Notify").Count == 0, "the other branch ran"))),

        new("fallback", "a fallback replaces a failed step", "Get data from Flaky; if it fails, search for 'backup' instead.", true,
            PlanThenSay("""{"steps":[{"id":"data","call":"Flaky","args":{},"onError":{"fallback":[{"call":"Search","args":{"query":"backup"}}]},"show":true}]}"""),
            o => First(Expect(o.CallsTo("Flaky") is [{ Failed: true }, ..], "Flaky did not fail on its first call"),
                Expect(o.CallsTo("Search").Any(c => c.Text("query") == "backup" && c.StartMs >= o.CallsTo("Flaky")[0].EndMs), "the backup search did not run after the failure"))),

        new("data-pipeline", "count and sum a list without the model", "How many open orders are there, and what is their combined total?", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"id":"n","from":"${open.items}","count":true,"show":true},{"id":"sum","from":"${open.items}","sum":"total","show":true}]}"""),
            // 3 open orders, 190 in all: reported by a plan's shown values or in the answer.
            o => First(Expect(o.CallsTo("ListOrders").Count > 0, "the orders were not listed"),
                Expect(Reported(o, 3), "the count 3 was not reported"), Expect(Reported(o, 190), "the sum 190 was not reported"))),

        new("value-step", "compute a value from a result", "What is the price of order o-1 with 8% tax added?", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"id":"p","value":{"mul":["${o.total}",1.08]},"show":true}]}"""),
            o => First(Expect(o.CallsTo("GetOrder").Any(c => c.Text("id") == "o-1"), "order o-1 was not read"), Expect(Reported(o, 43.2), "the price 43.2 was not reported"))),

        new("upstream-all-done", "run after steps whether or not they succeeded", "Look up customers c-1 and c-9, then, whatever the outcome, notify 'ops' that the lookups finished.", true,
            PlanThenSay("""{"steps":[{"id":"a","call":"GetCustomer","args":{"id":"c-1"}},{"id":"b","call":"GetCustomer","args":{"id":"c-9"}},{"call":"Notify","args":{"customer":"ops","message":"lookups finished"},"after":["a","b"],"when":{"upstream":"allDone"}}]}"""),
            o => First(Expect(new[] { "c-1", "c-9" }.All(id => o.CallsTo("GetCustomer").Any(c => c.Text("id") == id)), "both customers were not looked up"),
                Expect(o.CallsTo("Notify") is [var notify] && notify.Text("customer") == "ops", "ops was not notified exactly once (and nobody else)"),
                Expect(o.CallsTo("Notify").All(n => o.CallsTo("GetCustomer").All(g => n.StartMs >= g.EndMs)), "ops was notified before the lookups finished"))),

        new("group-then-after", "a group as one unit, then a step after it", "Charge order o-1 for 40 and notify c-1; once both are done, archive o-1.", true,
            PlanThenSay("""{"steps":[{"id":"g","steps":[{"call":"Charge","args":{"orderId":"o-1","amount":40}},{"call":"Notify","args":{"customer":"c-1","message":"Charged 40"}}]},{"call":"Archive","args":{"orderId":"o-1"},"after":["g"]}]}"""),
            // Charge and Notify may run in either order (or together); the archive comes after both.
            o => First(Expect(o.CallsTo("Charge") is [var charge] && charge.Text("orderId") == "o-1" && Is(charge.Number("amount"), 40), "o-1 was not charged 40 exactly once"),
                Expect(o.CallsTo("Notify") is [var notify] && notify.Text("customer") == "c-1", "c-1 was not notified exactly once"),
                Expect(o.CallsTo("Archive") is [var archive] && archive.Text("orderId") == "o-1" && o.World.Calls.Where(c => c.Name is "Charge" or "Notify").All(c => archive.StartMs >= c.EndMs),
                    "o-1 was not archived exactly once, after the charge and the notification"))),

        new("show-selection", "return only some fields", "List the open orders; I only need their ids and totals.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"from":"${open.items}","pick":["id","total"],"show":true}]}"""),
            // A plan shows three {id,total} items; a direct answer names the three open orders with their totals.
            o => o.Ran is not null
                ? Expect(o.ShownArrays.Any(list => list.GetArrayLength() == 3 && list.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object &&
                    item.EnumerateObject().Select(p => p.Name).OrderBy(static x => x, StringComparer.Ordinal).SequenceEqual(["id", "total"]))), "the shown list is not three {id,total} items")
                : First(Expect(o.CallsTo("ListOrders").Count > 0, "the orders were not listed"),
                    Expect(new[] { "o-1", "o-2", "o-4" }.All(id => o.FinalText.Contains(id, StringComparison.Ordinal)) && new double[] { 40, 120, 30 }.All(n => Reported(o, n)), "the answer does not give the three open orders and their totals"))),

        new("continue-on-error", "carry on after a failure", "Charge order o-big for its full amount. If that fails, carry on and notify customer c-9 that the payment was declined.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-big"}},{"id":"c","call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"},"onError":"continue"},{"call":"Notify","args":{"customer":"c-9","message":"Payment declined"},"after":["c"]}]}"""),
            // The failure must have happened (the charge was tried and failed) and been tolerated (c-9 was told afterwards). The plan's status
            // (partial, or completed when a fallback handled the failure) does not matter.
            o => First(Expect(o.CallsTo("Charge").Any(c => c.Text("orderId") == "o-big" && Is(c.Number("amount"), 5000) && c.Failed), "the charge of o-big was not attempted (or did not fail)"),
                Expect(o.CallsTo("Notify") is [var notify] && notify.Text("customer") == "c-9", "c-9 was not notified exactly once"),
                Expect(o.CallsTo("Notify").All(n => o.CallsTo("Charge").Where(c => c.Failed).Any(c => n.StartMs >= c.EndMs)), "c-9 was notified before the charge failed"))),

        new("large-result-feeds-step", "a large result stays out of the model's context", "Get the big report and notify 'ops' how many rows it has.", true,
            PlanThenSay("""{"steps":[{"id":"r","call":"BigReport","args":{}},{"call":"Notify","args":{"customer":"ops","message":"Report rows: ${r.count}"}}]}"""),
            o => First(Expect(o.CallsTo("BigReport").Count > 0, "the report was not fetched"),
                Expect(o.CallsTo("Notify") is [var notify] && notify.Text("customer") == "ops" && Says(notify, "200"), "ops was not told 200 rows exactly once")))
        {
            // Graph-only: with a plan the 200 rows stay in the plan run; the baseline model cannot avoid reading them (the report measures how much).
            GraphOnlyCheck = o => Expect(o.Ran is not { } ran || ran.Text.Length < 3000, "the large result reached the model")
        },

        new("each-with-filter", "filter a list, then act on each item", "Charge every open order whose total is under 100.", true,
            PlanThenSay("""{"steps":[{"id":"open","call":"ListOrders","args":{"status":"open"}},{"id":"small","from":"${open.items}","filter":{"lt":["${item.total}",100]}},{"each":"${small}","as":"o","call":"Charge","args":{"orderId":"${o.id}","amount":"${o.total}"}}]}"""),
            o => First(Expect(new[] { "o-1", "o-4" }.SequenceEqual(Ids(o.CallsTo("Charge"), "orderId")), "exactly o-1 and o-4 should be charged, once each"),
                Expect(o.CallsTo("Charge").All(c => Is(c.Number("amount"), c.Text("orderId") == "o-1" ? 40 : 30)), "an order was charged the wrong amount"))),

        new("each-over-hits", "a read for every search hit", "Search for 'widgets' and fetch the order of each hit.", true,
            PlanThenSay("""{"steps":[{"id":"s","call":"Search","args":{"query":"widgets"}},{"id":"orders","each":"${s.hits}","as":"h","call":"GetOrder","args":{"id":"${h.id}"},"show":["total"]}]}"""),
            o => Expect(new[] { "o-1", "o-2" }.SequenceEqual(o.CallsTo("GetOrder").Select(c => c.Text("id")).Distinct().OrderBy(static x => x, StringComparer.Ordinal)), "exactly the orders o-1 and o-2 should have been fetched")),

        new("join-two-reads", "two reads, then a step that needs both", "Get order o-1 and customer c-1, then notify the customer by name with the order total.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"id":"c","call":"GetCustomer","args":{"id":"c-1"}},{"call":"Notify","args":{"customer":"${c.name}","message":"Your total is ${o.total}"}}]}"""),
            // The recipient is Ada: her name or her customer id (the other tasks address people by id); the message carries the total 40, in the model's words.
            o => Expect(o.CallsTo("Notify") is [var notify] && (string.Equals(notify.Text("customer"), "Ada", StringComparison.OrdinalIgnoreCase) || string.Equals(notify.Text("customer"), "c-1", StringComparison.OrdinalIgnoreCase)) && Says(notify, "40"), "Ada (or c-1) was not sent a message with the total 40 exactly once")),

        new("stop-on-error", "stop the plan at the first failure", "Charge o-1 for 40, then o-big for 5000, then o-2 for 120, in this order. Stop at the first failure.", true,
            PlanThenSay("""{"steps":[{"call":"Charge","args":{"orderId":"o-1","amount":40}},{"call":"Charge","args":{"orderId":"o-big","amount":5000},"onError":"stop"},{"call":"Charge","args":{"orderId":"o-2","amount":120}}]}"""),
            o => First(Expect(o.CallsTo("Charge").Select(c => c.Text("orderId")).SequenceEqual(["o-1", "o-big"]), "exactly o-1 then o-big should have been charged"),
                Expect(!o.CallsTo("Charge").Any(c => c.Text("orderId") == "o-2"), "o-2 was charged after the failure"))),

        new("many-reads-capped", "many parallel reads under a concurrency cap", "Get all five orders o-1 to o-5.", true,
            PlanThenSay("""{"maxConcurrency":3,"steps":[{"call":"GetOrder","args":{"id":"o-1"}},{"call":"GetOrder","args":{"id":"o-2"}},{"call":"GetOrder","args":{"id":"o-3"}},{"call":"GetOrder","args":{"id":"o-4"}},{"call":"GetOrder","args":{"id":"o-5"}}]}"""),
            o => Expect(new[] { "o-1", "o-2", "o-3", "o-4", "o-5" }.SequenceEqual(o.CallsTo("GetOrder").Select(c => c.Text("id")).Distinct().OrderBy(static x => x, StringComparer.Ordinal)), "the five orders should have been fetched")),

        new("conditional-step", "a step that runs only when a condition holds", "Get order o-1; only if it is open, archive it.", true,
            PlanThenSay("""{"steps":[{"id":"o","call":"GetOrder","args":{"id":"o-1"}},{"call":"Archive","args":{"orderId":"${o.id}"},"when":{"equals":["${o.status}","open"]}}]}"""),
            o => First(Expect(o.CallsTo("GetOrder").Any(c => c.Text("id") == "o-1"), "o-1 was not read"),
                Expect(o.CallsTo("Archive") is [var archive] && archive.Text("orderId") == "o-1", "o-1 was not archived exactly once"))),
    ];
}
