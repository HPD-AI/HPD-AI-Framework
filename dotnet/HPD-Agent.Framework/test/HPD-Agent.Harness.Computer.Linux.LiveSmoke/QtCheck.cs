using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>A Qt 6 app through the tools' own code: Qt names its actions, menus and scroll bars its own way. Null when it all holds.</summary>
internal static class QtCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string python, string fixture)
    {
        using var process = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        try
        {
            if (await AppCheck.OpenAsync("qt", a11y, input, windows, capture, "Qt fixture") is not { } app) return "qt: the fixture window did not appear (python3-pyqt6 is needed)";
            await app.UseAsync("pressing a button", "saved", new ActPress { Find = AppCheck.Find("button", "Save") });
            var off = await app.Act(new ActPress { Find = AppCheck.Find("button", "Unavailable") });
            app.Check(off.Steps.FirstOrDefault()?.Error?.Code == "element_disabled", "a disabled button is refused", AppCheck.Show(off));
            await app.UseAsync("checking a checkbox", "drafts True", new ActCheck { Find = AppCheck.Find("checkbox", "Include drafts") });
            await app.UseAsync("toggling a checkbox", "drafts False", new ActToggle { Find = AppCheck.Find("checkbox", "Include drafts") });
            await app.UseAsync("choosing a radio button", "size Large", new ActCheck { Find = AppCheck.Find("radio", "Large") });
            await app.UseAsync("typing into a field", "city Oslo", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "Oslo" }, new ActKeys { Keys = "tab" });
            var set = await app.Act(new ActSetValue { Find = AppCheck.Find("textbox", "City"), Value = "Rome" });
            app.Check(set.Ok && (await app.OneAsync("textbox", "City"))?.Value == "Rome", "setting a field's value", AppCheck.Show(set));
            var code = await app.Act(new ActSetValue { Find = AppCheck.Find("textbox", "Code"), Value = "B-2" });
            app.Check(!code.Ok && (await app.OneAsync("textbox", "Code"))?.Value == "A-1", "a read-only field is not written", $"{AppCheck.Show(code)}; now {(await app.OneAsync("textbox", "Code"))?.Value}");
            await app.UseAsync("stepping a spin button", "count 4", new ActIncrement { Find = AppCheck.Find("spinbutton", "Count") });
            await app.UseAsync("switching a tab", "tab Week", new ActSelect { Find = AppCheck.Find("tab", "Week") });
            await app.ConfirmAsync("opening a dropdown", new ActExpand { Find = AppCheck.Find("combobox", "Region") });
            await app.ConfirmAsync("closing a dropdown", new ActCollapse { Find = AppCheck.Find("combobox", "Region") });
            await app.UseAsync("choosing a dropdown's option", "region West", new ActSelect { Find = new ActQuery { Name = "West" } });
            await app.UseAsync("selecting a table's row", "rows 2", new ActSelect { Find = AppCheck.Find("cell", "Order 2") });
            await app.UseAsync("selecting another row instead", "rows 7", new ActSelect { Find = AppCheck.Find("cell", "Order 7") });
            await app.MoveAsync("scrolling an area down", "terms at ", new ActScroll { Find = new ActQuery { Name = "Terms" }, Direction = "down" });
            await app.UseAsync("scrolling an area back up", "terms at 0", new ActScroll { Find = new ActQuery { Name = "Terms" }, Direction = "up", Amount = 5 });
            await app.MoveAsync("scrolling a list that has no scroll bar", "log at ", new ActScroll { Find = new ActQuery { Name = "Log" }, Direction = "down" });
            await app.UseAsync("scrolling it back up by one of its entries", "log at 0", new ActScroll { Find = new ActQuery { Name = "Entry 9" }, Direction = "up", Amount = 9 });
            await app.UseAsync("running a menu item", "opened", new ActMenu { Path = ["File", "Open"] });
            await app.UseAsync("running an item two menus deep", "opened Report.txt", new ActMenu { Path = ["File", "Recent", "Report.txt"] });
            // All of it at full speed: capitals, signs, and characters that are lent a key, which the app may look up long after it was pressed.
            var text = string.Concat(Enumerable.Repeat("The Quick \u201cbrown\u201d fox \u2013 \u0142\u014d\u00df (12%) jumps\u2026 ", 40)).Trim();
            await app.UseAsync("typing a long text", "city " + text, new ActType { Find = AppCheck.Find("textbox", "City"), Text = text, Mode = "replace" }, new ActKeys { Keys = "tab" });
            // The same field twice without leaving it, while a dropdown's option and the open tab say they are focused too.
            await app.ConfirmAsync("typing into a field", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "one", Mode = "replace" });
            await app.ConfirmAsync("typing into the same field again", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "two", Mode = "replace" });
            await app.UseAsync("typing another alphabet", "city " + AppCheck.OtherAlphabets, new ActType { Find = AppCheck.Find("textbox", "City"), Text = AppCheck.OtherAlphabets, Mode = "replace" }, new ActKeys { Keys = "tab" });
            // Another keyboard layout: characters on other keys, behind AltGr, and on no key at all.
            await SetLayoutAsync("de");
            await app.UseAsync("typing on a German keyboard", "city Zyx @{[~]} \u00df\u20ac/?-_ \u014d", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "Zyx @{[~]} \u00df\u20ac/?-_ \u014d", Mode = "replace" }, new ActKeys { Keys = "tab" });
            // Undo takes back all that was typed; the key a US keyboard has there is y, which would take back nothing.
            await app.UseAsync("a shortcut on a German keyboard", "city ", new ActType { Find = AppCheck.Find("textbox", "City"), Text = "Oslo", Mode = "replace" }, new ActKeys { Keys = "ctrl+z" }, new ActKeys { Keys = "tab" });
            await SetLayoutAsync("us");
            if (app.Failed is not null) Console.WriteLine(await app.OutlineAsync());
            return app.Failed;
        }
        finally
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
        }
    }

    private static async Task SetLayoutAsync(string layout)
    {
        using var set = Process.Start("setxkbmap", [layout]);
        await set.WaitForExitAsync();
        await Task.Delay(300);
    }
}
