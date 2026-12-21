using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The GTK 3 behaviours that stopped agents in a real app, through the tools' own code: a dialog a button's handler runs
/// stays readable and answerable through accessibility, a disabled button is refused, a dropdown's option is really
/// chosen, and fields are named by their linked labels. Null when it all holds.
/// </summary>
internal static class ToolkitCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, string python, string fixture)
    {
        using var app = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        try
        {
            var desk = new ComputerDesk(a11y, input, windows);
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
            var tree = await TreeAsync(main);
            if (!tree.Contains("textbox \"City\"", StringComparison.Ordinal)) return $"toolkit: the field is not named by its label:\n{tree}";
            if (!tree.Contains("combobox \"Plan\"", StringComparison.Ordinal) || !tree.Contains("\"Free\"", StringComparison.Ordinal)) return $"toolkit: the dropdown is not named by its label, with its choice as value:\n{tree}";
            Ok("a field and a dropdown are named by their linked labels");

            var off = await Act(main, new ActPress { Find = Find("button", "Unavailable") });
            if (off.Steps[0].Error?.Code != "element_disabled") return $"toolkit: pressing a disabled button: {Show(off)}";
            Ok("a disabled button is refused");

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
            // GTK names a message dialog by its kind, whatever its title.
            if (await WindowAsync("Question") is not { } dialog) return $"toolkit: the dialog run by the button's handler is not listed; press was {Show(ask)}";
            var accept = await Act(dialog, new ActPress { Find = Find("button", "Accept") });
            var said = await Act(main, new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "Answer: accepted" } } });
            if (!said.Ok) return $"toolkit: answering the dialog: {Show(accept)}; {Show(said)}";
            Ok("a dialog run inside a button's handler is read and answered through accessibility");
            return null;
        }
        finally
        {
            try { app.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
