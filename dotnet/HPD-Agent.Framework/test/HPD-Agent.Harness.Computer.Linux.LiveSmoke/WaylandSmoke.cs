using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The Wayland part of the Linux smoke (run inside wayland-a11y-session.sh: headless sway): physical input through the
/// virtual keyboard and pointer, and capture through screencopy, checked through AT-SPI. Accessibility actions and
/// window placement are the X11 smoke's (a Wayland client cannot place its window).
/// </summary>
internal sealed class WaylandSmoke(IAccessibilityBackend backend, int fixtureProcessId, IInputBackend? input, ICaptureBackend? capture, IWindowSystem? windows = null)
{
    private readonly List<string> _failures = [];

    private void Check(bool ok, string what, string? detail = null)
    {
        Console.WriteLine($"{(ok ? "  ok  " : "  FAIL")} {what}{(detail is null ? "" : "  [" + detail + "]")}");
        if (!ok) _failures.Add(what);
    }

    public async Task<int> RunAsync()
    {
        Check(input is not null, "a Wayland input backend (virtual keyboard and pointer)", input is null ? null : string.Join(", ", input.AvailableRoutes.Select(r => r.Id)));
        Check(capture is not null, "a Wayland capture backend (screencopy)");
        WindowInfo? window = null;
        for (var i = 0; i < 60 && window is null; i++)
        {
            window = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.FirstOrDefault(w => w.ProcessId == fixtureProcessId);
            if (window is null) await Task.Delay(250);
        }
        Check(window is not null, "fixture window listed by process id");
        if (window is null || input is null || capture is null) return Finish();
        // The app tells the accessibility bus of its window before the compositor has put it on the screen.
        (Rect Content, bool Focused)? sway = null;
        for (var i = 0; i < 40 && sway is null; i++)
        {
            sway = SwayIpc.Candidates(window.Id) is [var only] ? (only.Rects[0], only.Active) : null;
            if (sway is null) await Task.Delay(250);
        }
        Check(sway is not null, "the compositor knows the window", sway?.ToString());

        var tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
        var entryNode = tree.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture entry" && n.Role.Role == Role.TextBox);
        var entry = entryNode is null ? Evidence<LiveElement>.Unknown("not observed") : await backend.ResolveAsync(entryNode.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
        Check(entry.IsKnown, "entry resolves", entry.ToString());
        if (!entry.IsKnown) return Finish();
        await backend.PerformAsync(entry.Value!, new AccessibleActionRequest(AccessibleAction.Focus), Deadline.After(TimeSpan.FromSeconds(5)));

        var headless = InputRouteCatalog.Allowed("headless");
        var headed = InputRouteCatalog.Allowed("headed");
        var typed = await TextTyping.TypeAsync(input, backend, entry.Value!, window.Id, " on wayland é✓", headless, Deadline.After(TimeSpan.FromSeconds(20)));
        Check(typed.Effect == ActionEffect.Confirmed, "headless typing through the virtual keyboard, read back", $"{typed.Effect} via {typed.Route}: {string.Join("; ", typed.Evidence.Select(e => e.Detail))} {typed.Hint}");

        var before = (await backend.ReadPropertiesAsync(entry.Value!, [Property.Value], Deadline.After(TimeSpan.FromSeconds(5))))[Property.Value];
        KeyInfo.Parse("backspace", out var backspace, out _, out _);
        var key = await input.SendAsync(new KeyChordInput([], backspace), window.Id, headless, Deadline.After(TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        var after = (await backend.ReadPropertiesAsync(entry.Value!, [Property.Value], Deadline.After(TimeSpan.FromSeconds(5))))[Property.Value];
        Check(before.IsKnown && after.IsKnown && after.Value == before.Value![..^1], "backspace removes the last character", $"{key.Route}: {before} -> {after}");

        // Act over Wayland: a query target, replace typing read back, and keys aimed at the field.
        var computer = new ComputerDesk(backend, input, windows, TimeSpan.FromSeconds(15));
        await computer.ObserveAsync(new ObserveWindows());
        var act = await computer.ActAsync(new ActRequest
        {
            Window = computer.WindowRef(window.Id),
            Steps =
            [
                new ActType { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Text = "act on wayland", Mode = "replace" },
                new ActKeys { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Keys = "backspace" },
                new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "act on waylan" } } },
            ],
        });
        Check(act.Ok && act.Steps[0].Typing?.Outcome == "confirmed", "act: a batch types, keys and waits through the virtual keyboard",
            string.Join("; ", act.Steps.Select(st => $"{st.Step} {st.Effect}{(st.Typing is { } t ? " " + t.Outcome : "")}{(st.Error is { } e ? " " + e.Code + ": " + e.Message : "")}")));

        KeyInfo.Parse("f4", out var f4, out _, out _);
        var blocked = await input.SendAsync(new KeyChordInput([Modifier.Alt], f4), window.Id, headed, Deadline.After(TimeSpan.FromSeconds(5)));
        Check(blocked.Refusal == RefusalCode.BlockedCombo, "a blocked shortcut is refused", blocked.Refusal?.ToString());

        var shot = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.FromSeconds(1), Deadline.After(TimeSpan.FromSeconds(15)));
        Check(shot.Ok && shot.Image!.Route == "wl_wlr_screencopy" && sway is { } s && shot.Image!.NativeBounds == s.Content,
            "capture the window through screencopy at its compositor rectangle", shot.Ok ? $"{shot.Image!.MediaType} {shot.Image!.Width}x{shot.Image!.Height}, native {shot.Image!.NativeBounds}" : shot.ToString());
        var desk = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Display), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(15)));
        Check(desk.Ok, "capture the display", desk.Ok ? $"{desk.Image!.Width}x{desk.Image!.Height}, native {desk.Image!.NativeBounds}" : desk.ToString());

        // Pointer: a Wayland client's extents are relative to its own surface, so the checkbox's place on screen is
        // the window's compositor rectangle plus its AT-SPI extents.
        var noPolicy = await input.SendAsync(new ClickInput(new ScreenPoint(1, 1, shot.Ok ? shot.Image!.CaptureId : "cap-0")), window.Id, headless, Deadline.After(TimeSpan.FromSeconds(5)));
        Check(noPolicy.Refusal == RefusalCode.PolicyDenied, "a headless click is refused: the virtual pointer moves the cursor", noPolicy.Hint);
        if (shot.Ok)
        {
            var hover = await input.SendAsync(new HoverInput(new ScreenPoint(shot.Image!.Width / 2.0, shot.Image!.Height / 2.0, shot.Image!.CaptureId)), window.Id, headed, Deadline.After(TimeSpan.FromSeconds(10)));
            Check(hover.Delivery == Delivery.DeliveredUnverified, "hover moves the virtual pointer (delivered, unverified)", $"{hover.Delivery} via {hover.Route}: {hover.Hint}");
        }
        tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
        var box = tree.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture checkbox" && n.Role.Role == Role.Checkbox);
        if (box is null || !box.Bounds.IsKnown || !shot.Ok || sway is null) Check(false, "click the checkbox through a capture", $"box {box?.Bounds}");
        else
        {
            var was = box.States.Present.Contains(State.Checked);
            var b = box.Bounds.Value;
            var x = sway.Value.Content.X + b.X + Math.Min(8, b.Width / 2);
            var y = sway.Value.Content.Y + b.Y + b.Height / 2;
            var (u, v) = CaptureLedger.ToImage(shot.Image!, x, y);
            var click = await input.SendAsync(new ClickInput(new ScreenPoint(Math.Floor(u), Math.Floor(v), shot.Image!.CaptureId)), window.Id, headed, Deadline.After(TimeSpan.FromSeconds(10)));
            await Task.Delay(400);
            tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
            var now = tree.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture checkbox" && n.Role.Role == Role.Checkbox)?.States.Present.Contains(State.Checked);
            Check(click.Delivery != Delivery.NotDelivered && now == !was, "click the checkbox through a capture: the state flips",
                $"{click.Effect} via {click.Route}: {click.Hint}; extents {b}; checked {was} -> {now}");
        }
        await WindowLayerAsync(window);
        return Finish();
    }

    /// <summary>The window layer through zwlr_foreign_toplevel_management: what sway honours, and refusals for what Wayland lacks.</summary>
    private async Task WindowLayerAsync(WindowInfo window)
    {
        Check(windows is not null, "a Wayland window system (wlr foreign toplevel management)");
        if (windows is null) return;
        async Task<Outcome> Op(WindowSubject s, Rect? at = null) =>
            await WindowOperations.RunAsync(WindowSystem.LinuxWayland, windows, backend, window.Id, new WindowRequest(s, at), InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(20)));
        static string Show(Outcome o) => $"{o.Effect}/{o.Delivery} via {o.Route}{(o.Refusal is { } r ? " " + RefusalInfo.Token(r) : "")}: {string.Join("; ", o.Evidence.Select(e => e.Detail))} {o.Hint}";
        foreach (var s in new[] { WindowSubject.Maximize, WindowSubject.Restore, WindowSubject.Minimize, WindowSubject.Restore, WindowSubject.Activate })
            Console.WriteLine($"  info window layer {WindowCatalog.Token(s)}: {Show(await Op(s))}");
        var place = await Op(WindowSubject.MoveResize, new Rect(10, 10, 800, 600));
        Check(place.Refusal == RefusalCode.ActionUnsupported, "window layer: Wayland cannot place another client's window (refused)", Show(place));
        var allowed = InputRouteCatalog.Allowed("headed") | Effect.ClipboardRead | Effect.ClipboardWrite;
        var text = $"hpd wayland clipboard é✓ {Guid.NewGuid():N}";
        var wrote = await ClipboardOperations.WriteAsync(WindowSystem.LinuxWayland, windows, text, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
        Check(wrote.Effect == ActionEffect.Confirmed, "clipboard: write through data control, read back", Show(wrote));
        var read = await ClipboardOperations.ReadAsync(WindowSystem.LinuxWayland, windows, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
        Check(read.Text.IsKnown && read.Text.Value == text, "clipboard: read the text", $"{read.Text} via {read.Route}");
        await using (var other = WaylandWindowSystem.TryOpen())
        {
            var theirs = await ClipboardOperations.ReadAsync(WindowSystem.LinuxWayland, other, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
            Check(theirs.Text.IsKnown && theirs.Text.Value == text, "clipboard: another client reads the text the helper put there", $"{theirs.Text} via {theirs.Route}");
        }
        var close = await Op(WindowSubject.Close);
        Check(close.Effect == ActionEffect.Confirmed, "window layer: close through the foreign toplevel; the window is gone", Show(close));
    }

    private int Finish()
    {
        Console.WriteLine(_failures.Count == 0 ? "WAYLAND SMOKE OK" : $"WAYLAND SMOKE FAILED: {string.Join("; ", _failures)}");
        return _failures.Count == 0 ? 0 : 1;
    }
}
