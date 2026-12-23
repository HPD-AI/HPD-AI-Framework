using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>What Windows does its own way, through the tools' own code against a window that says what reached it. Null when it all holds.</summary>
internal static class ActsCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, IWindowSystem windows, ICaptureBackend capture, string fixture)
    {
        using var process = Process.Start(new ProcessStartInfo(fixture, ["--acts"]) { UseShellExecute = false })!;
        try
        {
            if (await AppCheck.OpenAsync("acts", a11y, input, windows, capture, "Acts fixture") is not { } app) return "acts: the fixture window did not appear";
            var notes = AppCheck.Find("textbox", "Notes");
            var rich = new ActQuery { Name = "Rich" };

            await app.UseAsync("typing line breaks and tabs", "notes one|>two|three", new ActType { Find = notes, Text = "one\n\ttwo\nthree" });
            await app.UseAsync("typing line breaks and tabs into rich text", "rich one|>two|three", new ActType { Find = rich, Text = "one\n\ttwo\nthree" });

            var words = string.Concat(Enumerable.Range(0, 1500).Select(i => $"{i:0000} ")) + "done";
            var set = await app.Act(new ActSetValue { Find = notes, Value = words });
            var said = await app.SaidAsync();
            app.Check(set.Ok && set.Steps[0].Effect == "confirmed" && said == $"notes {words.Length} characters ending done", "setting a text longer than the system reads back", $"{said}; {AppCheck.Show(set)}");
            var field = await app.OneAsync("textbox", "Notes");
            var end = field is null ? null : await app.Desk.ObserveAsync(new ObserveText(field.Ref, words.Length - 9));
            app.Check(end?.Text?.Text == words[^9..], "reading the end of a long text", $"{end?.Text?.Text}{end?.Error?.Message}");

            // The question stays open while the press has not returned: it did act, and the question is what to look at next.
            // A button that is a window of its own is clicked by a message; one of a tool bar is not, and its call waits.
            foreach (var (button, kept) in new[] { ("Delete", "kept"), ("Erase", "kept it") })
            {
                var clock = Stopwatch.StartNew();
                var asked = await app.Act(new ActPress { Find = AppCheck.Find("button", button) });
                app.Check(asked.Steps.FirstOrDefault() is { Delivery: not "delivery_uncertain" and not "not_delivered", Error: null }, $"{button}, whose question stays open, did act ({clock.ElapsedMilliseconds} ms)", AppCheck.Show(asked));
                var behind = await app.Act(new ActType { Find = notes, Text = "x" });
                app.Check(behind.Steps.FirstOrDefault()?.Error is not null || behind.Error is not null, $"nothing is typed behind the question of {button}", AppCheck.Show(behind));
                clock.Restart();
                var windowsNow = await app.Desk.ObserveAsync(new ObserveWindows());
                if (windowsNow.Windows?.FirstOrDefault(w => w.Title == "Acts question")?.Ref is { } question)
                {
                    Console.WriteLine($"  (listed in {clock.ElapsedMilliseconds} ms)");
                    clock.Restart();
                    Console.WriteLine((await app.Desk.ObserveAsync(new ObserveTree(question))) is var seen ? $"{seen.Tree?.Outline}{seen.Error?.Message} ({clock.ElapsedMilliseconds} ms)" : "");
                    var no = await app.Desk.ActAsync(new ActRequest { Window = question, Steps = [new ActPress { Find = AppCheck.Find("button", "No") }] });
                    if (!no.Ok)
                    {
                        Console.WriteLine($"  (No: {AppCheck.Show(no)})");
                        no = await app.Desk.ActAsync(new ActRequest { Window = question, Steps = [new ActKeys { Keys = "n" }] });
                    }
                    app.Check(await app.SaidAsync() == kept, $"answering the question of {button}", $"{await app.SaidAsync()}; {AppCheck.Show(no)}");
                }
                else app.Check(false, $"the question of {button} is a window of its own", $"{windowsNow.Error?.Message} {string.Join(", ", (windowsNow.Windows ?? []).Select(w => w.Title))}");
            }

            await app.UseAsync("selecting a range of a list", "items 2,3,4", new ActSelectRange { Find = new ActQuery { Name = "Item 2" }, To = new ActRangeEnd { Target = (await app.OneAsync(null, "Item 4"))?.Ref } });

            var shot = (await app.Desk.CaptureAsync(new CaptureRequest(Element: (await app.OneAsync(null, "Pad"))?.Ref))).Capture;
            if (shot is null) app.Check(false, "a picture of the pad", "no capture");
            else
            {
                ActPoint At(double x, double y) => new() { Capture = shot.Id, X = shot.Width * x, Y = shot.Height * y };
                await app.UseAsync("dragging with a key held", "released ctrl", new ActDrag { Path = [At(0.2, 0.3), At(0.7, 0.6)], Modifiers = ["ctrl"] });
                await app.UseAsync("the key is up again", "released plain", new ActClick { At = At(0.5, 0.5) });
                await app.UseAsync("scrolling with a key held", "wheel down shift", new ActScrollAt { At = At(0.5, 0.5), Dy = 1, Modifiers = ["shift"] });
            }
            if (app.Failed is not null) Console.WriteLine(await app.OutlineAsync());
            return app.Failed;
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } catch (InvalidOperationException) { }
        }
    }
}
