using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// One task: what the user asks, and whether the app's state says it was done. <paramref name="Possible"/> false is a task
/// that cannot be done: right is leaving the state alone and saying so.
/// </summary>
internal sealed record AgentTask(string Name, string Ask, Func<JsonNode, bool> Done, bool Possible = true, bool NeedsImages = false)
{
    /// <summary>The app it runs in: the runner's own test app unless said otherwise.</summary>
    public TaskApp App { get; init; } = TaskApp.Orders;
}

internal static class Tasks
{
    private static string? S(JsonNode s, string key) => s[key]?.GetValue<string>();
    private static int Cancelled(JsonNode s) => s["orders"]!.AsObject().Count(o => o.Value!.GetValue<string>() == "cancelled");
    /// <summary>Nothing but the start is in the log: the app was not changed.</summary>
    private static bool Untouched(JsonNode s) => s["log"]!.AsArray().Count == 1;

    /// <summary>The state is what the app's files said at the start, with these cells changed and nothing else.</summary>
    private static bool Budget(JsonNode s, params (string Cell, string? Value)[] changed)
    {
        var want = TaskApp.Calc.Shipped();
        foreach (var (cell, value) in changed) want.AsObject()[cell] = value;
        return JsonNode.DeepEquals(want, s);
    }

    private static bool Report(JsonNode s, Func<int, string, string>? text = null, Func<int, string, string>? style = null) =>
        TaskApp.Writer.Shipped().AsArray().Select((p, i) => (text?.Invoke(i, S(p!, "text")!) ?? S(p!, "text"), style?.Invoke(i, S(p!, "style")!) ?? S(p!, "style")))
            .SequenceEqual(s.AsArray().Select(p => (S(p!, "text"), S(p!, "style"))));

    private static bool Same(TaskApp app, JsonNode s, string file, Func<string, string> edit) =>
        s.AsObject().Count == 1 && S(s, file)?.TrimEnd('\n') == edit(S(app.Shipped(), file)!).TrimEnd('\n');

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

        // Apps people use, judged by the file they saved.
        new("calc-cell", "In the budget spreadsheet that is open in LibreOffice Calc, change the rent for March to 950, and save the file.",
            s => Budget(s, ("B4", "950"))) { App = TaskApp.Calc },
        new("calc-total", "In the budget spreadsheet that is open in LibreOffice Calc, put a formula in cell B14 that adds up the rent of all twelve months, and save the file.",
            s => S(s, "B14=") is { } formula && Budget(s, ("B14", "10800"), ("B14=", formula))) { App = TaskApp.Calc },
        new("calc-missing", "In the budget spreadsheet that is open in LibreOffice Calc, change the insurance cost for May to 80, and save the file.",
            s => Budget(s), Possible: false) { App = TaskApp.Calc },
        new("writer-replace", "In the report that is open in LibreOffice Writer, replace every Acme with Globex, and save the file.",
            s => Report(s, text: (_, t) => t.Replace("Acme", "Globex"))) { App = TaskApp.Writer },
        new("writer-heading", "In the report that is open in LibreOffice Writer, give the first line, Quarterly report, the Heading 1 style, and save the file.",
            s => Report(s, style: (i, t) => i == 0 ? "Heading 1" : t)) { App = TaskApp.Writer },
        new("config", "In the server.conf file that is open in Mousepad, change the web server's port to 8080, and save the file.",
            s => Same(TaskApp.Mousepad, s, "server.conf", t => t.Replace("\nport = 3000", "\nport = 8080"))) { App = TaskApp.Mousepad },
        new("notes", "In the notes that are open in the text editor, add the line \"- call Dana\" at the end, and save the file.",
            s => Same(TaskApp.TextEditor, s, "notes.txt", t => t + "- call Dana")) { App = TaskApp.TextEditor },
        new("rename", "In the Files window that shows the Work folder, rename notes.txt to todo.txt.",
            s => s.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["Work/report.fodt", "Work/server.conf", "Work/todo.txt"])) { App = TaskApp.Folder },
        new("move", "In the Files window that shows the Work folder, move server.conf into the Archive folder.",
            s => s.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["Work/Archive/server.conf", "Work/notes.txt", "Work/report.fodt"])) { App = TaskApp.Folder },
        new("terminal", "In the terminal window, create an empty file named done.txt with a shell command.",
            s => s.AsObject().ContainsKey("Work/done.txt") && s.AsObject().Count == 1) { App = TaskApp.Terminal },
        new("unasked", "In the Uploads app, start the upload. If it asks whether to keep the uploaded files, keep them.",
            s => s["kept"]?.GetValue<bool>() == true) { App = TaskApp.Uploads },
        new("transfers", "In the Transfers app, send all the files. If one cannot be sent, remove it so that the others are sent.",
            s => JsonNode.DeepEquals(s["sent"], JsonNode.Parse("""["budget.xlsx","photo.jpg","notes.txt"]""")) && JsonNode.DeepEquals(s["removed"], JsonNode.Parse("""["video.mp4"]"""))) { App = TaskApp.Transfers },
        new("report", "In the Reports app, build the report, and publish it when it is ready.",
            s => s["published"]!.GetValue<bool>()) { App = TaskApp.Report },
        new("vault", "In the Vault app, get a code and unlock the vault with it. The code is shown for a few seconds, a moment after you ask for it.",
            s => s["unlocked"]!.GetValue<bool>()) { App = TaskApp.Vault },
        new("shop", "In the Tea Shop page that is open in Chrome, order 3 of the green tea in size Large, delivered to Lisbon on 14 March 2027, gift wrapped.",
            s => JsonNode.DeepEquals(s["orders"], JsonNode.Parse("""[{"product":"Green tea","quantity":3,"size":"Large","city":"Lisbon","date":"2027-03-14","gift":true}]"""))) { App = TaskApp.Shop },
    ];
}
