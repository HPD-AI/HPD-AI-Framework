using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The window layer's open on a real desktop: the fixture, one of its apps, opened by name and proven by its window appearing; a name it does
/// not have is refused and starts nothing. Runs after the main smoke closed the first fixture.
/// </summary>
internal static class OpenCheck
{
    /// <summary>The name the fixture has among the desktop's apps.</summary>
    public const string App = "fixture";

    public static async Task<int> RunAsync(LiveDesktop live, IAccessibilityBackend a11y)
    {
        var failures = 0;
        void Check(bool ok, string what, string detail)
        {
            Console.WriteLine($"{(ok ? "  ok  " : "  FAIL")} {what}  [{detail}]");
            if (!ok) failures++;
        }
        var start = live.Connection.StartApp!;
        var refused = await DesktopApps.OpenAsync(start, a11y, [App], "terminal", Effect.FocusSteal, Deadline.After(TimeSpan.FromSeconds(10)));
        Check(refused.Outcome.Refusal == RefusalCode.AppNotDeclared && refused.Process is null, "open: an undeclared app is refused, nothing started", refused.Outcome.Hint ?? "");
        var opened = await DesktopApps.OpenAsync(start, a11y, [App], "Fixture", Effect.FocusSteal | Effect.CursorMove, Deadline.After(TimeSpan.FromSeconds(30)));
        Check(opened.Outcome.Effect == ActionEffect.Confirmed && opened.Window is not null, "open: the declared app starts on the desktop and its window appears",
            $"{opened.Outcome.Effect}/{opened.Outcome.Delivery}: {string.Join("; ", opened.Outcome.Evidence.Select(e => e.Detail))} {opened.Outcome.Hint}");
        if (opened.Process is not null) await opened.Process.DisposeAsync();
        Console.WriteLine(failures == 0 ? "OPEN CHECK OK" : "OPEN CHECK FAILED");
        return failures == 0 ? 0 : 1;
    }
}
