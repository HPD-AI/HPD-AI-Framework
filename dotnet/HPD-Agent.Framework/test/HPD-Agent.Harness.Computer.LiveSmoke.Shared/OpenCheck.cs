using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The window layer's open through a real unit: the fixture declared as an app, opened by name in the unit, proven by its
/// window appearing; an undeclared name is refused and starts nothing. Runs after the main smoke closed the first fixture.
/// </summary>
internal static class OpenCheck
{
    public static async Task<int> RunAsync(ISandboxSession session, IAccessibilityBackend a11y, IReadOnlyList<string> fixtureCommand)
    {
        var declared = new[] { new DesktopApp("Fixture", fixtureCommand) };
        var failures = 0;
        void Check(bool ok, string what, string detail)
        {
            Console.WriteLine($"{(ok ? "  ok  " : "  FAIL")} {what}  [{detail}]");
            if (!ok) failures++;
        }
        var refused = await DesktopApps.OpenAsync((cmd, ct) => SandboxDesktopProcesses.StartAppAsync(session, cmd, cancellationToken: ct),
            a11y, declared, "terminal", Effect.FocusSteal, Deadline.After(TimeSpan.FromSeconds(10)));
        Check(refused.Outcome.Refusal == RefusalCode.AppNotDeclared && refused.Process is null, "open: an undeclared app is refused, nothing started", refused.Outcome.Hint ?? "");
        var opened = await DesktopApps.OpenAsync((cmd, ct) => SandboxDesktopProcesses.StartAppAsync(session, cmd, cancellationToken: ct),
            a11y, declared, "fixture", Effect.FocusSteal | Effect.CursorMove, Deadline.After(TimeSpan.FromSeconds(30)));
        Check(opened.Outcome.Effect == ActionEffect.Confirmed && opened.Window is not null, "open: the declared app starts in the unit and its window appears",
            $"{opened.Outcome.Effect}/{opened.Outcome.Delivery}: {string.Join("; ", opened.Outcome.Evidence.Select(e => e.Detail))} {opened.Outcome.Hint}");
        if (opened.Process is not null) await opened.Process.DisposeAsync();
        Console.WriteLine(failures == 0 ? "OPEN CHECK OK" : "OPEN CHECK FAILED");
        return failures == 0 ? 0 : 1;
    }
}
