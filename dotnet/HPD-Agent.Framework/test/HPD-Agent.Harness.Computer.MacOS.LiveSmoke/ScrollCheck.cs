using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>AppKit's own scroll areas through the tools: every direction, a list, and the end. Null when it all holds.</summary>
internal static class ScrollCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string fixture)
    {
        using var process = Process.Start(new ProcessStartInfo(fixture))!;
        try
        {
            if (await AppCheck.OpenAsync("appkit", a11y, input, windows, capture, "Scroll fixture") is not { } app) return "appkit: the window did not appear";
            static ActScroll Terms(string direction, int amount = 1) => new() { Find = new ActQuery { Name = "Terms" }, Direction = direction, Amount = amount };
            await app.MoveAsync("scrolling text down", "terms at 0,", Terms("down"));
            await app.MoveAsync("scrolling text further down", "terms at 0,", Terms("down"));
            await app.UseAsync("scrolling text back up", "terms at 0,0", Terms("up", 5));
            await app.MoveAsync("scrolling text right", "terms at ", Terms("right"));
            await app.UseAsync("scrolling text back left", "terms at 0,0", Terms("left", 9));
            await app.ConfirmAsync("scrolling up at the top", Terms("up"));
            await app.MoveAsync("scrolling a list down", "entries at 0,", new ActScroll { Find = new ActQuery { Name = "Entries" }, Direction = "down" });
            await app.UseAsync("scrolling a list back up", "entries at 0,0", new ActScroll { Find = new ActQuery { Name = "Entries" }, Direction = "up", Amount = 5 });
            await app.UseAsync("selecting a table's row", "chosen 2", new ActSelect { Find = new ActQuery { Role = "row", Nth = 1 } });
            await app.UseAsync("selecting a row by its cell", "chosen 4", new ActSelect { Find = new ActQuery { Role = "cell", Nth = 3 } });
            if (app.Failed is not null) Console.WriteLine(await app.OutlineAsync());
            return app.Failed;
        }
        finally { try { process.Kill(); } catch (InvalidOperationException) { } }
    }
}
