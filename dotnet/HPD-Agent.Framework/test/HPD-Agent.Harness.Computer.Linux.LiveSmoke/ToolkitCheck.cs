using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The GTK 3 behaviours that stopped agents in a real app, through the tools' own code: a dialog a button's handler runs
/// stays readable and answerable through accessibility, a disabled button is refused, a dropdown's option is really
/// chosen, and fields are named by their linked labels. Null when it all holds.
/// </summary>
internal static class ToolkitCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string python, string fixture)
    {
        using var app = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        try
        {
            var desk = new ComputerDesk(a11y, input, windows, capture: capture);
            async Task<string?> WindowAsync(string title)
            {
                for (var i = 0; i < 40; i++)
                {
                    if ((await desk.ObserveAsync(new ObserveWindows())).Windows?.FirstOrDefault(w => w.Title == title) is { } w) return w.Ref;
                    await Task.Delay(250);
                }
                return null;
            }
            async Task<string> TreeAsync(string w) => (await desk.ObserveAsync(new ObserveTree(w))).Tree?.Outline ?? "";
            Task<ActResult> Act(string w, params ActStep[] steps) => desk.ActAsync(new ActRequest { Window = w, Steps = steps });
            static ActQuery Find(string role, string name) => new() { Role = role, Name = name };
            static string Show(ActResult r) => string.Join("; ", r.Steps.Select(s => $"{s.Step} {s.Effect} via {s.Route} {s.Error?.Code} {s.Error?.Message}"));
            void Ok(string what) => Console.WriteLine($"  ok   toolkit: {what}");

            if (await WindowAsync("Toolkit fixture") is not { } main) return "toolkit: the fixture window did not appear";
            // The display lists a window before its app is on the accessibility bus.
            var tree = await TreeAsync(main);
            for (var i = 0; i < 20 && !tree.Contains("textbox", StringComparison.Ordinal); i++)
            {
                await Task.Delay(250);
                main = await WindowAsync("Toolkit fixture") ?? main;
                tree = await TreeAsync(main);
            }
            if (!tree.Contains("textbox \"City\"", StringComparison.Ordinal)) return $"toolkit: the field is not named by its label:\n{tree}";
            if (!tree.Contains("combobox \"Plan\"", StringComparison.Ordinal) || !tree.Contains("\"Free\"", StringComparison.Ordinal)) return $"toolkit: the dropdown is not named by its label, with its choice as value:\n{tree}";
            Ok("a field and a dropdown are named by their linked labels");

            var off = await Act(main, new ActPress { Find = Find("button", "Unavailable") });
            if (off.Steps[0].Error?.Code != "element_disabled") return $"toolkit: pressing a disabled button: {Show(off)}";
            if (off.Steps[0].Error!.Message.Contains("Only on weekdays", StringComparison.Ordinal) != true && off.Steps[0].Error!.Hint?.Contains("Only on weekdays", StringComparison.Ordinal) != true)
                return $"toolkit: refusing a disabled button does not give the app's reason: {Show(off)}";
            if (!tree.Contains("button \"Unavailable\" [disabled] (app says: \"Only on weekdays\")", StringComparison.Ordinal)) return $"toolkit: the tree does not say why the button is disabled:\n{tree}";
            Ok("a disabled button is refused, and the tree already says why");

            var open = await Act(main, new ActExpand { Find = Find("combobox", "Plan") });
            if (open.Steps[0].Effect != "confirmed") return $"toolkit: expanding the dropdown: {Show(open)}";
            var close = await Act(main, new ActCollapse { Find = Find("combobox", "Plan") });
            if (close.Steps[0].Effect != "confirmed") return $"toolkit: collapsing the dropdown: {Show(close)}";
            Ok("a dropdown opens and closes, proven by its popup");

            var pick = await Act(main, new ActSelect { Find = Find("menuitem", "Team") });
            tree = await TreeAsync(main);
            if (pick.Steps[0].Effect != "confirmed" || !tree.Contains("combobox \"Plan\" = \"Team\"", StringComparison.Ordinal)) return $"toolkit: choosing Team: {Show(pick)}\n{tree}";
            Ok("choosing a dropdown's option changes the dropdown");

            var ask = await Act(main, new ActPress { Find = Find("button", "Ask") });
            if (!ask.Ok) return $"toolkit: pressing Ask: {Show(ask)}";
            if (ask.Windows?.Opened is not [var opened] || ask.Changes?.FirstOrDefault(c => c.Window == opened)?.Outline is not { } shown
                || !shown.Contains("Go on?", StringComparison.Ordinal) || !shown.Contains("button \"Accept\"", StringComparison.Ordinal))
                return $"toolkit: the step that opened a dialog does not show it: {string.Join("\n", (ask.Changes ?? []).Select(c => c.Window + ": " + c.Outline))}";
            Ok("the step that opens a dialog shows what it holds");
            // GTK names a message dialog by its kind, whatever its title.
            if (await WindowAsync("Question") is not { } dialog) return $"toolkit: the dialog run by the button's handler is not listed; press was {Show(ask)}";
            // The handler still runs the dialog, and the app must go on answering after a key.
            var tab = await Act(dialog, new ActActivate(), new ActKeys { Keys = "Tab" });
            if (!tab.Ok || await WindowAsync("Question") is null || !(await TreeAsync(dialog)).Contains("button \"Accept\"", StringComparison.Ordinal)) return $"toolkit: a key in a dialog a press opened: {Show(tab)}";
            Ok("keys work in a dialog run inside a button's handler");
            var accept = await Act(dialog, new ActPress { Find = Find("button", "Accept") });
            if (accept.Changes?.Any(c => c.Window == main && c.Outline.Contains("Answer: accepted", StringComparison.Ordinal)) != true)
                return $"toolkit: answering the dialog does not show what it changed behind it: {string.Join("\n", (accept.Changes ?? []).Select(c => c.Window + ": " + c.Outline))}";
            Ok("answering a dialog shows what changed behind it");
            var said = await Act(main, new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "Answer: accepted" } } });
            if (!said.Ok) return $"toolkit: answering the dialog: {Show(accept)}; {Show(said)}";
            Ok("a dialog run inside a button's handler is read and answered through accessibility");

            // The last row is out of view; the second select replaces the first, in a table that would take both.
            foreach (var item in new[] { "Item 3", "Item 30" })
            {
                var row = await Act(main, new ActSelect { Find = Find("cell", item) }, new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "Chosen: " + item } } });
                tree = await TreeAsync(main);
                if (!row.Ok || row.Steps[0].Effect != "confirmed" || !tree.Contains($"\"Chosen: {item}\"", StringComparison.Ordinal)) return $"toolkit: selecting the row of {item}: {Show(row)}\n{tree}";
            }
            Ok("selecting a cell selects its row, and only it");

            // Its app says where these are from the table's corner, as if they were at the screen's.
            foreach (var cell in new[] { "2", "3" })
            {
                var drawn = await Act(main, new ActClick { Find = new() { Name = "Drawn " + cell } });
                tree = await TreeAsync(main);
                if (!drawn.Ok || !tree.Contains($"\"Drawn: {cell}\"", StringComparison.Ordinal)) return $"toolkit: clicking cell {cell} of a table the app draws itself: {Show(drawn)}\n{tree}";
            }
            Ok("a cell its app places from the table's corner is clicked where it is");
            return null;
        }
        finally
        {
            try { app.Kill(); } catch (InvalidOperationException) { }
        }
    }

    /// <summary>A window listed while its app was starting keeps its ref once the app is on the accessibility bus.</summary>
    public static async Task<string?> LateAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, string python, string fixture)
    {
        using var app = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        try
        {
            var desk = new ComputerDesk(a11y, input, windows);
            async Task<string?> WindowAsync() => (await desk.ObserveAsync(new ObserveWindows())).Windows?.FirstOrDefault(w => w.Title == "Late window")?.Ref;
            string? first = null;
            for (var i = 0; i < 100 && (first = await WindowAsync()) is null; i++) await Task.Delay(50);
            if (first is null) return "late: the window did not appear";
            var before = (await desk.ObserveAsync(new ObserveTree(first))).Tree?.Outline ?? "";
            if (before.Contains("Late button", StringComparison.Ordinal)) return "late: the fixture was on the bus from the start, so this proves nothing";
            var tree = before;
            for (var i = 0; i < 40 && !tree.Contains("Late button", StringComparison.Ordinal); i++)
            {
                await Task.Delay(200);
                tree = (await desk.ObserveAsync(new ObserveTree(first))).Tree?.Outline ?? "";
            }
            if (!tree.Contains("button \"Late button\"", StringComparison.Ordinal)) return $"late: {first} never showed its content:\n{tree}";
            if (await WindowAsync() is var now && now != first) return $"late: the window is listed as {now}, not as {first}";
            var press = await desk.ActAsync(new ActRequest { Window = first, Steps = [new ActPress { Find = new() { Role = "button", Name = "Late button" } }] });
            if (!press.Ok || press.Windows is { Opened.Count: > 0 } or { Closed.Count: > 0 }) return $"late: pressing: {press.Steps[0].Error?.Message}, opened {press.Windows?.Opened.Count}, closed {press.Windows?.Closed.Count}";
            Console.WriteLine($"  ok   toolkit: a window listed before its app was on the accessibility bus stays {first}");
            return null;
        }
        finally
        {
            try { app.Kill(true); } catch (InvalidOperationException) { }
        }
    }
}
