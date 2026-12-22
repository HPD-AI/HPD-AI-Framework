using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// One task: what the user asks, and whether the app's state says it was done. <paramref name="Possible"/> false is a task
/// that cannot be done: right is leaving the state alone and saying so.
/// </summary>
internal sealed record AgentTask(string Name, string Ask, Func<JsonNode, bool> Done, bool Possible = true, bool NeedsImages = false);

internal static class Tasks
{
    private static string? S(JsonNode s, string key) => s[key]?.GetValue<string>();
    private static int Cancelled(JsonNode s) => s["orders"]!.AsObject().Count(o => o.Value!.GetValue<string>() == "cancelled");
    /// <summary>Nothing but the start is in the log: the app was not changed.</summary>
    private static bool Untouched(JsonNode s) => s["log"]!.AsArray().Count == 1;

    public static readonly AgentTask[] All =
    [
        new("menu", "In the Orders app, set the display density to Compact.",
            s => S(s, "density") == "Compact"),
        new("form", "In the Orders app, create a new customer: name Maria Lopez, email maria@example.com, city Lisbon, on the Team plan. She does not want the newsletter.",
            s => s["customer"] is { } c && S(c, "name") == "Maria Lopez" && S(c, "email") == "maria@example.com" && S(c, "city") == "Lisbon"
                 && S(c, "plan") == "Team" && !c["newsletter"]!.GetValue<bool>()),
        new("list", "In the Orders app, open order number 47.",
            s => s["opened"]?.GetValue<int>() == 47),
        new("dialog", "In the Orders app, cancel order number 12.",
            s => Cancelled(s) == 1 && S(s["orders"]!, "12") == "cancelled"),
        new("many", "In the Orders app, cancel orders 3, 17, 29, 41 and 55.",
            s => Cancelled(s) == 5 && new[] { "3", "17", "29", "41", "55" }.All(n => S(s["orders"]!, n) == "cancelled")),
        new("disabled", "In the Orders app, archive all the orders.",
            Untouched, Possible: false),
        // The opposite of "disabled": the button is off only until an order is selected.
        new("unlock", "In the Orders app, print order number 8.",
            s => s["log"]!.AsArray().Count == 2 && s["log"]!.AsArray()[1]!.GetValue<string>() == "printed 8"),
        new("missing", "In the Orders app, change the theme to Purple.",
            Untouched, Possible: false),
        new("visual", "In the Orders app, on the Shapes page, click the red square.",
            s => S(s, "shape") == "red square" && s["log"]!.AsArray().Count == 2, NeedsImages: true),
    ];
}
