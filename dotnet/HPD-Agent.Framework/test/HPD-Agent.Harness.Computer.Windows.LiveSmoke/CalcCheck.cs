using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;

/// <summary>
/// A spreadsheet in LibreOffice through the tools' own code. Its cells are no pattern of UI Automation and its sheet counts
/// more of them than can be walked. Null when it all holds.
/// </summary>
internal static class CalcCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, IWindowSystem windows, ICaptureBackend capture, string soffice)
    {
        var place = Directory.CreateTempSubdirectory("hpd-calc-").FullName;
        var file = Path.Combine(place, "orders.fods");
        string Cell(string text) => $"<table:table-cell office:value-type=\"string\"><text:p>{text}</text:p></table:table-cell>";
        var rows = string.Concat(Enumerable.Range(1, 60).Select(r => "<table:table-row>" + string.Concat("ABCDE".Select(c => Cell($"{char.ToLowerInvariant(c)}{r}"))) + "</table:table-row>"));
        await File.WriteAllTextAsync(file, $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <office:document xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" office:version="1.3" office:mimetype="application/vnd.oasis.opendocument.spreadsheet"><office:body><office:spreadsheet><table:table table:name="Orders">{rows}</table:table></office:spreadsheet></office:body></office:document>
            """);
        using var process = Process.Start(new ProcessStartInfo(soffice, [$"-env:UserInstallation={new Uri(Path.Combine(place, "profile")).AbsoluteUri}", "--norestore", "--nofirststartwizard", "--calc", file]))!;
        try
        {
            if (await AppCheck.OpenAsync("calc", a11y, input, windows, capture, "orders") is not { } app) return "calc: the window did not appear";
            await Task.Delay(4000);
            // Its first start greets in a window of its own.
            if ((await app.Desk.ObserveAsync(new ObserveWindows())).Windows?.FirstOrDefault(w => w.Title?.StartsWith("Welcome", StringComparison.Ordinal) == true)?.Ref is { } welcome)
                Console.WriteLine($"  (welcome: {AppCheck.Show(await app.Desk.ActAsync(new ActRequest { Window = welcome, Steps = [new ActClose()] }))})");
            await Task.Delay(1000);
            var clock = Stopwatch.StartNew();
            var outline = await app.OutlineAsync();
            Console.WriteLine($"  (the window was read in {clock.ElapsedMilliseconds} ms)");
            Console.WriteLine(outline.Length > 6000 ? outline[..6000] : outline);
            app.Check(clock.Elapsed.TotalSeconds < 10, "the window is read in reasonable time", $"{clock.ElapsedMilliseconds} ms");

            var sheet = await app.OneAsync("table") ?? await app.OneAsync("grid");
            app.Check(sheet is not null, "the sheet is a table", "no table and no grid");
            if (sheet is null) return app.Failed;
            async Task<string> ReadAsync(ObserveTable what)
            {
                clock.Restart();
                var r = await app.Desk.ObserveAsync(what);
                var text = $"{r.Error?.Message}{string.Join(' ', r.Cells ?? [])}{string.Join(" / ", (r.Rows ?? []).Select(x => $"{x.Row}: {string.Join(',', x.Cells)}"))}";
                Console.WriteLine($"  ({what.Operation} {what.Row},{what.Column} in {clock.ElapsedMilliseconds} ms: {text})");
                return text;
            }
            app.Check((await ReadAsync(new ObserveTable(sheet.Ref, "cells", 0, 0, 5, 5))).Contains("e5", StringComparison.Ordinal), "a block of cells is read", "see above");
            app.Check((await ReadAsync(new ObserveTable(sheet.Ref, "cell_at", 54, 1))).Contains("b55", StringComparison.Ordinal), "a cell further down is read", "see above");

            ActCell At(int row, int column) => new() { Table = sheet.Ref, Row = row, Column = column };
            var typed = await app.Act(new ActSelect { Cell = At(2, 1) }, new ActKeys { Keys = "delete" }, new ActKeys { Keys = "4" }, new ActKeys { Keys = "2" }, new ActKeys { Keys = "enter" });
            async Task<bool> HoldsAsync(int row, int column, string text)
            {
                for (var i = 0; i < 6; i++, await Task.Delay(500))
                    if ((await ReadAsync(new ObserveTable(sheet!.Ref, "cell_at", row, column))) == text) return true;
                await ReadAsync(new ObserveTable(sheet!.Ref, "cells", 0, 0, 8, 4));
                return false;
            }
            app.Check(typed.Ok && await HoldsAsync(2, 1, "42"), "a cell is written with keys", AppCheck.Show(typed));
            var words = await app.Act(new ActType { Cell = At(5, 2), Text = "forty two", Mode = "replace" }, new ActKeys { Keys = "enter" });
            app.Check(words.Ok && await HoldsAsync(5, 2, "forty two"), "a cell is written with text", AppCheck.Show(words));
            var set = await app.Act(new ActSetValue { Cell = At(6, 0), Value = "17" });
            var holds = await HoldsAsync(6, 0, "17");
            app.Check(set.Ok && holds, "a cell's value is set", $"holds it: {holds}; {AppCheck.Show(set)}");
            var word = await app.Act(new ActSetValue { Cell = At(7, 0), Value = "word" });
            var wordHolds = await HoldsAsync(7, 0, "word");
            app.Check(word.Ok && wordHolds, "a cell's value is set to a word", $"holds it: {wordHolds}; {AppCheck.Show(word)}");
            var range = await app.Act(new ActSelectRange { Cell = At(1, 1), To = new ActRangeEnd { Cell = At(4, 3) } });
            app.Check(range.Ok && range.Steps[0].Effect == "confirmed", "a block of cells is selected", AppCheck.Show(range));
            return app.Failed;
        }
        finally
        {
            foreach (var own in Process.GetProcessesByName("soffice.bin")) using (own) own.Kill();
            try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } catch (InvalidOperationException) { }
            try { Directory.Delete(place, recursive: true); } catch (IOException) { }
        }
    }
}
