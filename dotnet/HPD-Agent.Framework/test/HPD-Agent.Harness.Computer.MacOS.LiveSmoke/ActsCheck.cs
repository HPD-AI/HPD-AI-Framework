using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>What macOS does its own way, through the tools' own code against a window that says what reached it. Null when it all holds.</summary>
internal static class ActsCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, IWindowSystem windows, ICaptureBackend capture, string fixture, string layout)
    {
        using var process = Process.Start(new ProcessStartInfo(fixture, [layout]))!;
        try
        {
            if (await AppCheck.OpenAsync("acts", a11y, input, windows, capture, "Acts fixture") is not { } app) return "acts: the window did not appear";
            app.Check(await app.SaidAsync() == $"ready on {layout}", $"typing on {layout}", await app.SaidAsync());
            // cmd+q is never sent, on any layout; cmd+a shows that the key of a US "a", which types "q" here, is not taken for it.
            foreach (var key in new[] { "a", "z", "w", "m", ",", "1" })
                await app.UseAsync($"the shortcut cmd+{key}", $"shortcut {key}", new ActKeys { Keys = $"cmd+{(key == "," ? "comma" : key)}" });

            var notes = AppCheck.Find("textbox", "Notes");
            var set = await app.Act(new ActSetValue { Find = notes, Value = "first line\nsecond line" });
            var said = await app.SaidAsync();
            app.Check(set.Ok && set.Steps[0].Committed == "committed" && said == "notes heard 22, undo true", "a text set at once is an edit to its app", $"{said}; committed {set.Steps.FirstOrDefault()?.Committed}; {AppCheck.Show(set)}");
            var more = await app.Act(new ActType { Find = notes, Text = " and more" });
            var text = (await app.OneAsync("textbox", "Notes"))?.Value;
            app.Check(more.Ok && text == "first line\nsecond line and more", "typing goes on at its end", $"{text}; {AppCheck.Show(more)}");
            var range = await app.Act(new ActSelectRange { Find = notes, Text = "first", To = new ActRangeEnd { Target = (await app.OneAsync("textbox", "Notes"))?.Ref, Text = "second" } });
            app.Check(range.Ok && range.Steps[0].Effect == "confirmed", "a range within a text is selected", AppCheck.Show(range));

            var named = await app.Act(new ActSetValue { Find = AppCheck.Find("textbox", "Name"), Value = "other.txt" });
            app.Check(!named.Ok && (await app.OneAsync("textbox", "Name"))?.Value == "report.txt", "a file's name is not written as text", $"{(await app.OneAsync("textbox", "Name"))?.Value}; {AppCheck.Show(named)}");

            var shot = (await app.Desk.CaptureAsync(new CaptureRequest(Element: (await app.OneAsync(null, "Pad"))?.Ref))).Capture;
            if (shot is null) app.Check(false, "a picture of the pad", "no capture");
            else
            {
                ActPoint At(double x, double y) => new() { Capture = shot.Id, X = shot.Width * x, Y = shot.Height * y };
                await app.UseAsync("dragging with a key held", "released alt", new ActDrag { Path = [At(0.2, 0.3), At(0.7, 0.6)], Modifiers = ["alt"] });
                await app.UseAsync("the key is up again", "released plain", new ActClick { At = At(0.5, 0.5) });
                await app.UseAsync("scrolling with a key held", "wheel alt", new ActScrollAt { At = At(0.5, 0.5), Dy = 1, Modifiers = ["alt"] });
            }

            var away = await app.Act(new ActMinimize());
            await Task.Delay(1500);
            var listed = (await app.Desk.ObserveAsync(new ObserveWindows())).Windows?.Any(w => w.Title == "Acts fixture") == true;
            app.Check(away.Ok && listed, "an app whose only window is minimized is listed", $"listed {listed}; {AppCheck.Show(away)}");
            var back = await app.Act(new ActActivate());
            app.Check(back.Ok, "its window comes back", AppCheck.Show(back));
            await Task.Delay(1000);
            var open = (await app.Desk.ObserveAsync(new ObserveWindows())).Windows ?? [];
            app.Check(open.Where(w => w.Focused == true).Select(w => w.Title).SequenceEqual(["Acts fixture"]), "the window in front is listed as the one with the keyboard, and no other is",
                string.Join(", ", open.Select(w => $"\"{w.Title}\" focused {w.Focused?.ToString() ?? "unknown"}")));
            if (app.Failed is not null) Console.WriteLine(await app.OutlineAsync());
            return app.Failed;
        }
        finally
        {
            // SIGTERM: the fixture puts the keyboard layout back.
            using (var end = Process.Start("/bin/kill", [process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])) end.WaitForExit(3000);
            if (!process.WaitForExit(3000)) process.Kill();
        }
    }
}
