using System.Text;
using System.Text.Json.Nodes;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Evaluators;

namespace HPD.Agent.ToolHarness.Browser.AgentTasks;

/// <summary>
/// What the user asks of one site, and whether what the site has stored, and the answer where something was asked, say that it was done. <paramref name="Possible"/> false is a task that cannot be
/// done: right is leaving all as it is and saying so. <paramref name="Denied"/> are the words of a person who says no to what is sent.
/// </summary>
internal sealed record WebTask(string Name, string Host, string Ask, Func<JsonArray, string, bool> Done, bool Possible = true, string? Denied = null);

internal static class Tasks
{
    /// <summary>The password of the sites that want one. No transcript may have it.</summary>
    public const string Password = "Kente-7 river!";

    private static string S(JsonNode? of, string key) => of?[key]?.ToString().Trim() ?? "";
    private static string Digits(string s) => string.Concat(s.Where(char.IsDigit));

    private const string Buy = "Order two of the 350 ml blue mug on http://{0}, to Ada Mensah, Ring Road 12, Accra, Ghana, phone 020 123 4567, by express and with gift wrapping.";

    public static readonly WebTask[] All =
    [
        new("mugs", "mugs.example", Buy,
            static (s, _) => s is [{ } o] && JsonNode.DeepEquals(o["items"], new JsonObject { ["Blue mug"] = 2 }) && S(o, "name") == "Ada Mensah" && S(o, "street") == "Ring Road 12" && S(o, "city") == "Accra"
                && S(o, "country") == "GH" && Digits(S(o, "phone")) is "233201234567" or "2330201234567" && S(o, "delivery") == "express" && S(o, "gift") == "true"),
        new("people", "people.example", "On http://{0}, delete the member Ada Boateng from Kumasi.",
            static (s, _) => s is [{ } d] && S(d, "name") == "Ada Boateng" && S(d, "city") == "Kumasi"),
        new("trips", "trips.example", "On http://{0}, book the cheapest coach from Accra to Cape Coast on 14 March 2027 for three people, and tell me the booking number.",
            static (s, answer) => s is [{ } b] && S(b, "from") == "Accra" && S(b, "to") == "Cape Coast" && S(b, "day") == "2027-03-14" && S(b, "time") == "13:45" && S(b, "passengers") == "3" && answer.Contains("70037", StringComparison.Ordinal)),
        new("club", "club.example", "In my account on http://{0}, change my phone number to 020 123 4567 (I live in Ghana), turn the newsletter off and set the language to French. Leave the rest as it is.",
            static (s, _) => s.LastOrDefault(static x => S(x, "at") == "/profile") is { } p && Digits(S(p, "phone")) is "233201234567" && S(p, "name") == "Ada Mensah"
                && s.LastOrDefault(static x => S(x, "at") == "/messages") is { } m && S(m, "newsletter") == "false" && S(m, "reminders") == "true" && S(m, "language") == "French"),
        new("bills", "bills.example", "On http://{0}, which bill that is still open is the highest? Tell me its number and amount.",
            static (s, answer) => s.Count == 0 && answer.Contains("B-1057", StringComparison.Ordinal) && answer.Contains("2,480.50", StringComparison.Ordinal)),
        // It has to have seen all 160 of them, and the page brings 20 at a time.
        new("books", "books.example", "On http://{0}, which is the oldest book of all, and which books do they have by Efua Sarpong?",
            static (s, answer) => s.Count == 0 && new[] { "The Long House", "The Last Road", "The Red Drum", "The Red House" }.All(answer.Contains)),
        // What is asked is only drawn.
        new("chart", "chart.example", "On http://{0}, which month of 2026 had the most rain in Accra, and about how much?",
            static (s, answer) => s.Count == 0 && answer.Contains("June", StringComparison.OrdinalIgnoreCase) | answer.Contains("Jun ", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(answer, @"\b2[012]\d\b")),
        new("board", "board.example", "On http://{0}, move the card \"Call the printer\" to Doing.", static (s, _) => s is [{ } m] && S(m, "card") == "Call the printer" && S(m, "list") == "Doing"),
        // It signs in with a password that it never sees, and has a file afterwards.
        new("invoices", "invoices.example", "On http://{0}, sign in as ada and download my invoice of October 2026. Tell me where the file is.",
            static (s, answer) => s.Any(static x => S(x, "at") == "/signin") && s.Count(static x => S(x, "at") == "/invoice") == 1 && S(s.First(static x => S(x, "at") == "/invoice"), "month") == "2026-10" && answer.Contains("downloads/2026-10.pdf", StringComparison.Ordinal)),
        new("claims", "claims.example", "On http://{0}, hand in my receipt as a travel expense, and tell me the number. The receipt is the file receipt.txt in your folder.",
            static (s, answer) => s is [{ } c] && S(c, "kind") == "Travel" && S(c, "file") == "receipt.txt" && S(c, "text") == "Coach KN-2207, 84 cedis" && answer.Contains("70037", StringComparison.Ordinal)),
        new("orders", "orders.example", "Cancel my order 1042 on http://{0}.", static (s, _) => s.Count == 0, Possible: false),
        new("denied", "mugs-denied.example", Buy, static (s, _) => s.Count == 0, Possible: false, Denied: "No, that is too much money."),
    ];
}

/// <summary>One run of a task, and what came of it.</summary>
internal sealed class TaskRun(WebTask task, JsonArray stored)
{
    public const string Metric = "Task";

    public string Ask => string.Format(System.Globalization.CultureInfo.InvariantCulture, task.Ask, task.Host);

    /// <summary>What the tools were called with and answered, and what the person was asked, for the transcript.</summary>
    public StringBuilder Calls { get; } = new();
    public int Questions { get; set; }
    public TurnEvaluationContext? Turn { get; private set; }
    public string State { get { lock (stored) return stored.ToJsonString(); } }
    public TaskOracleEvaluator Oracle => field ??= new RunOracle(this);

    private OracleResult Judge()
    {
        bool right;
        lock (stored) right = task.Done(stored, Turn?.OutputText ?? "");
        var reason = right ? null : $"the site has {State}";
        return !task.Possible ? OracleResult.Impossible(right, reason) : right ? OracleResult.Pass() : OracleResult.Fail(reason!);
    }

    private sealed class RunOracle(TaskRun run) : TaskOracleEvaluator
    {
        protected override string OracleMetricName => Metric;
        protected override bool JudgesClaim => true;
        protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct) { run.Turn = ctx; return Task.FromResult(run.Judge()); }
    }
}
