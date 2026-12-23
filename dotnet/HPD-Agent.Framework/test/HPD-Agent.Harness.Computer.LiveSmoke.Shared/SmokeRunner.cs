using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// The live smoke for every backend: drives a running fixture through <see cref="IAccessibilityBackend"/>
/// and checks windows, the tree and its canonical mapping, properties, events and settle, actions with
/// read-back, refusals and staleness against <see cref="FixtureSpec"/>. Only core interfaces are used,
/// so the three OS mains differ only in how they create the backend and start the fixture.
/// </summary>
/// <param name="hiddenDesktop">
/// The fixture is on a desktop that is never shown (a Windows desktop unit): there is no screen to capture, so the
/// display check expects the honest refusal instead.
/// </param>
public sealed class SmokeRunner(SmokeOs os, IAccessibilityBackend backend, int fixtureProcessId, IInputBackend? input = null, ICaptureBackend? capture = null,
    bool hiddenDesktop = false, IWindowSystem? windows = null, Func<IWindowSystem?>? anotherApp = null,
    Func<string>? menuWatch = null, Func<Rect, System.Diagnostics.Process>? cover = null)
{
    private readonly List<string> _failures = [];
    private ObservedTree _tree = null!;

    private void Check(bool ok, string what, string? detail = null)
    {
        Console.WriteLine($"{(ok ? "  ok  " : "  FAIL")} {what}{(detail is null ? "" : "  [" + detail + "]")}");
        if (!ok) _failures.Add(what);
    }

    /// <summary>
    /// A point another program's window lies over: the pointer is refused there. A click that goes to the control itself
    /// (posted to it, not through the screen) still lands in it.
    /// </summary>
    private async Task CoveredAsync(WindowInfo window, IInputBackend pointer, ICaptureBackend screen, Func<Rect, System.Diagnostics.Process> start)
    {
        const string What = "a covered point is not clicked through the screen (background_occluded)";
        var d = Deadline.After(TimeSpan.FromSeconds(45));
        async Task<ObservedNode?> BoxAsync() => (await backend.ReadTreeAsync(window.Id, new TreeQuery(), d)).Nodes.FirstOrDefault(n => n.Name.Value == "Fixture checkbox" && n.Role.Role == Role.Checkbox);
        var box = await BoxAsync();
        var shot = await screen.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.Zero, d);
        if (box is not { Bounds.IsKnown: true } || !shot.Ok) { Check(false, What, $"box {box?.Bounds}, capture {shot}"); return; }
        var b = box.Bounds.Value;
        var (u, v) = CaptureLedger.ToImage(shot.Image!, b.X + Math.Min(8, b.Width / 2), b.Y + b.Height / 2);
        var point = new ScreenPoint(Math.Floor(u), Math.Floor(v), shot.Image!.CaptureId);
        using var other = start(new Rect(b.X - 20, b.Y - 20, 200, b.Height + 40));
        try
        {
            // A hover does no harm where the other window has not come up yet.
            Outcome over;
            do over = await pointer.SendAsync(new HoverInput(point), window.Id, InputRouteCatalog.Allowed("headed"), d);
            while (over.Refusal != RefusalCode.BackgroundOccluded && !d.Expired && !other.HasExited && await Task.Delay(250).ContinueWith(_ => true));
            var click = over.Refusal != RefusalCode.BackgroundOccluded ? over : await pointer.SendAsync(new ClickInput(point), window.Id, InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(10)));
            await Task.Delay(400);
            d = Deadline.After(TimeSpan.FromSeconds(10));
            var same = (await BoxAsync())?.States.Present.Contains(State.Checked) == box.States.Present.Contains(State.Checked);
            var direct = click.Route == InputRouteIds.WinPostmessage;
            Check(over.Refusal == RefusalCode.BackgroundOccluded && (direct ? !same : click.Refusal == RefusalCode.BackgroundOccluded && same), What, $"hover {Token(over)}: {over.Hint}; click {Token(click)} via {click.Route}: {click.Hint}; checkbox unchanged {same}; other program running {!other.HasExited}");
        }
        finally { if (!other.HasExited) other.Kill(); await other.WaitForExitAsync(); }
        if (await BoxAsync() is { } after && after.States.Present.Contains(State.Checked) != box.States.Present.Contains(State.Checked)
            && await backend.ResolveAsync(after.Identity, d) is { IsKnown: true } again)
            await backend.PerformAsync(again.Value!, new AccessibleActionRequest(AccessibleAction.Toggle), d);
        await Task.Delay(300);
    }

    private bool Here(SmokeOs[] on) => on.Contains(os);

    private ObservedNode? Find(string name) => _tree.Nodes.FirstOrDefault(n => n.Name.Value == name);

    public async Task<int> RunAsync(string? record)
    {
        // ---- the fixture window, by process
        WindowInfo? window = null;
        for (var attempt = 0; attempt < 60 && window is null; attempt++)
        {
            var inv = await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)));
            window = inv.Windows.FirstOrDefault(w => w.ProcessId == fixtureProcessId);
            if (window is null) await Task.Delay(250);
        }
        Check(window is not null, "fixture window listed by process id");
        if (window is null) return Finish();
        Check(window.Title.Value == FixtureSpec.WindowTitle, "window title", window.Title.ToString());

        // ---- the tree (a window can be listed before its toolkit has created its controls)
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var sw = Stopwatch.StartNew();
            _tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
            Console.WriteLine($"observed {_tree.Nodes.Count} nodes in {sw.ElapsedMilliseconds} ms, complete={_tree.Complete} {_tree.IncompleteReason}");
            if (_tree.Nodes.Count > 1 || waited.Elapsed > TimeSpan.FromSeconds(10)) break;
            await Task.Delay(500);
        }
        Check(_tree.Nodes.Count > 1, "window has children", $"{_tree.Nodes.Count} node(s) after {waited.ElapsedMilliseconds} ms");
        if (record is not null) await Record(_tree, record);
        Check(_tree.Complete, "tree complete", _tree.IncompleteReason);
        Check(_tree.Nodes.All(n => n.Role.Matched), "every node matched a vocabulary rule",
            string.Join(",", _tree.Nodes.Where(n => !n.Role.Matched).Select(n => n.NativeRole).Distinct()));

        // ---- canonical mapping and states
        foreach (var c in FixtureSpec.Controls.Where(c => Here(c.On)))
        {
            // A control can be several elements with one name (WinForms LinkLabel: a Text with a Hyperlink child).
            var named = _tree.Nodes.Where(n => n.Name.Value == c.Name).ToList();
            var match = named.FirstOrDefault(n => n.Role.Role == c.Role && (c.Variant is null || n.Role.Variant == c.Variant));
            Check(match is not null, $"{c.Name} is {RoleInfo.Token(c.Role)}{(c.Variant is null ? "" : "/" + c.Variant)}",
                named.Count == 0 ? "not found" : string.Join(", ", named.Select(n => $"{n.NativeRole}{(n.NativeSubrole is null ? "" : "+" + n.NativeSubrole)} -> {RoleInfo.Token(n.Role.Role)}{(n.Role.Variant is null ? "" : "/" + n.Role.Variant)}")));
            foreach (var s in c.States ?? [])
                Check(match?.States.Present.Contains(s) == true, $"{c.Name} is {StateInfo.Token(s)}");
        }

        // ---- properties through the generated sources (before any action changes them)
        foreach (var p in FixtureSpec.Properties.Where(p => Here(p.On)))
        {
            var e = await Prop(p.Control, p.Property);
            var what = $"{p.Control} {PropertyInfo.Token(p.Property)}{(p.Why is null ? "" : " (" + p.Why + ")")}";
            if (p.Value is null) Check(e.IsAbsent && !(e.Reason ?? "").Contains("s3cret", StringComparison.Ordinal), what, e.ToString());
            else Check(e.IsKnown && e.Value == (p.Value == "$pid" ? fixtureProcessId.ToString(CultureInfo.InvariantCulture) : p.Value), what, e.ToString());
        }
        // ---- tables through the generated steps
        foreach (var t in FixtureSpec.Tables.Where(t => Here(t.On)))
        {
            var e = await Table("Fixture table", t.Operation, new TableCellAddress(t.Row, t.Column));
            var what = $"table {TableOperationInfo.Token(t.Operation)}{(TableOperationInfo.Returns(t.Operation) == TableResult.Text ? $"({t.Row},{t.Column})" : "")}{(t.Why is null ? "" : " (" + t.Why + ")")}";
            var shown = e.IsKnown ? "[" + string.Join(", ", e.Value!) + "]" : e.ToString();
            if (t.Value is null) Check(e.IsAbsent, what, shown);
            else if (t.Value is ["*"]) Check(e.IsKnown, what, shown);
            else Check(e.IsKnown && e.Value!.SequenceEqual(t.Value), what, shown);
            if (t.Operation == TableOperation.CellAt) await CheckCellElement(t);
        }
        // ---- text through the generated steps and the shared executors
        foreach (var t in FixtureSpec.Texts.Where(t => Here(t.On)))
        {
            var live = await Live(t.Control);
            if (!live.IsKnown) { Check(false, t.What, live.ToString()); continue; }
            var d = Deadline.After(TimeSpan.FromSeconds(10));
            switch (t.Check)
            {
                case TextCheck.Read:
                {
                    var page = await TextOperations.ReadAsync(backend, live.Value!, 0, TextOperations.PageSize, d);
                    var shown = page.IsKnown ? $"\"{page.Value!.Text}\" of {page.Value.Total}" : page.ToString();
                    if (t.Expect is null) Check(page.IsAbsent && page.Reason == TextOperations.SecureReason && !shown.Contains("s3cret", StringComparison.Ordinal), t.What, shown);
                    else Check(page.IsKnown && page.Value!.Text == t.Expect && page.Value.Next is null, t.What, shown);
                    break;
                }
                case TextCheck.Visible:
                {
                    var v = await TextOperations.VisibleAsync(backend, live.Value!, d);
                    var got = v.IsKnown ? $"{v.Value!.Start}+{v.Value.Length}" : v.ToString();
                    Check(got == t.Expect, t.What, got);
                    break;
                }
                case TextCheck.Bounds:
                case TextCheck.OffsetAt:
                {
                    var b = await TextOperations.BoundsAsync(backend, live.Value!, t.Arg, d);
                    if (!b.IsKnown || b.Value!.Bounds is not { } r) { Check(false, t.What, b.ToString()); break; }
                    if (t.Check == TextCheck.Bounds)
                    {
                        var field = _tree.Nodes.FirstOrDefault(n => n.Name.Value == t.Control && n.Bounds.IsKnown)?.Bounds;
                        var inside = r.Width > 0 && r.Height > 0 && field is { IsKnown: true } fb
                            && r.X >= fb.Value.X - 2 && r.Y >= fb.Value.Y - 2 && r.X + r.Width <= fb.Value.X + fb.Value.Width + 2 && r.Y + r.Height <= fb.Value.Y + fb.Value.Height + 2;
                        Check((inside ? "inside" : "outside") == t.Expect, t.What, $"{r} in {field}");
                        break;
                    }
                    var at = await TextOperations.OffsetAtAsync(backend, live.Value!, r.X + r.Width / 2, r.Y + r.Height / 2, d);
                    var got = at.IsKnown ? at.Value!.Start.ToString(CultureInfo.InvariantCulture) : at.ToString();
                    Check(got == t.Expect, t.What, $"{got} at the centre of {r}");
                    break;
                }
                default:
                {
                    var o = t.Check == TextCheck.Scroll ? await TextOperations.ScrollIntoViewAsync(backend, live.Value!, t.Arg, d)
                        : t.Check == TextCheck.Select
                        ? await TextOperations.SelectAsync(backend, live.Value!, t.Arg, d)
                        : await TextOperations.SetCaretAsync(backend, live.Value!, int.Parse(t.Arg, CultureInfo.InvariantCulture), d);
                    var got = o.Effect == ActionEffect.Confirmed ? "confirmed" : o.Refusal is { } rc ? RefusalInfo.Token(rc) : o.Effect.ToString();
                    Check(got == t.Expect, t.What, $"{o.Effect}/{o.Delivery} via {o.Route}: {string.Join("; ", o.Evidence.Select(e => e.Detail))} {o.Hint}");
                    break;
                }
            }
        }
        var withProps = await backend.ReadTreeAsync(window.Id, new TreeQuery(Properties: new HashSet<Property> { Property.NativeId, Property.Level }), Deadline.After(TimeSpan.FromSeconds(30)));
        // Toolkits add or drop transient elements between walks (AppKit), so compare the reads, not the counts.
        Check(withProps.Nodes.Count > 1 && withProps.Nodes.All(n => n.Properties.Count == 2), "tree walk reads requested properties for every node", $"{withProps.Nodes.Count} nodes");

        await LowerLayerAsync(window);

        // ---- events: dirty bits from the generated event table, and the settle wait
        IChangeSubscription? changes = null;
        if (backend is IAccessibilityEvents events)
        {
            changes = await events.SubscribeAsync(window.Id, new HashSet<EventKind> { EventKind.PropertyChanged, EventKind.StructureChanged, EventKind.FocusChanged }, Deadline.After(TimeSpan.FromSeconds(5)));
            Check(changes.Listening.Contains(EventKind.PropertyChanged), "subscribed to property changes", string.Join(",", changes.Listening));
            // A window manager still mapping and focusing the new window emits events of its own: let the desktop go
            // quiet first, then measure a second with no input.
            await changes.Feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromSeconds(2)));
            var idle = await changes.Feed.SettleAsync(DateTimeOffset.UtcNow, Deadline.After(TimeSpan.FromSeconds(1)));
            Check(idle == SettleResult.NoChange, "no input: no change", $"{idle}, {changes.Feed.Count} signal(s)");
            changes.Feed.Drain(out _);
        }
        else Check(false, "backend offers change events");

        // ---- actions, in order, with read-back
        var first = true;
        foreach (var a in FixtureSpec.Actions.Where(a => Here(a.On)))
        {
            var since = DateTimeOffset.UtcNow;
            var o = await Do(a.Control, a.Action, a.Value);
            var detail = $"{o.Effect}/{o.Delivery} via {o.Route}{(o.Evidence.Count > 0 ? ": " + o.Evidence[0].Detail : "")}{(o.Hint is null ? "" : " | " + o.Hint)}";
            var ok = a.Result switch
            {
                Expected.Confirmed => o.Effect == ActionEffect.Confirmed && o.Delivery == Delivery.DeliveredVerified,
                Expected.AlreadyDone => o.Effect == ActionEffect.Confirmed && o.Delivery == Delivery.NotDelivered,
                Expected.Holds => o.Effect == ActionEffect.Confirmed && o.Evidence.Count > 0
                    // A desktop that is never shown has no keyboard focus to give (lessons ledger O57): when the
                    // field did not already have it, the honest answer is that nothing changed.
                    || (hiddenDesktop && a.Action == AccessibleAction.Focus && o.Effect == ActionEffect.SuspectedNoop),
                Expected.Unverifiable => o.Effect == ActionEffect.Unverifiable && o.Delivery == Delivery.DeliveredUnverified,
                Expected.SecureUnverifiable => o.Effect == ActionEffect.Unverifiable && !detail.Contains(a.Value ?? "\0", StringComparison.Ordinal),
                Expected.Refused => o.Refusal == RefusalCode.ActionUnsupported && o.Delivery == Delivery.NotDelivered,
                _ => false,
            };
            Check(ok, a.What, detail);
            if (first && changes is not null)
            {
                var settled = await changes.Feed.SettleAsync(since, Deadline.After(TimeSpan.FromSeconds(5)));
                var heard = changes.Feed.Drain(out var overflowed);
                Check(settled == SettleResult.Settled && heard.Any(h => h.Kind == EventKind.PropertyChanged) && !overflowed, "the first action is heard and then settles",
                    $"{settled}; {string.Join(", ", heard.Select(h => h.Native).Distinct())}");
                first = false;
            }
        }
        if (changes is not null) await changes.DisposeAsync();

        // The window actions reshape the tree (AppKit full screen moves its elements): let the window settle and observe again, as a caller would.
        window = await SettledWindowAsync() ?? window;
        _tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));

        // ---- capture: the fixture window and the display, mapped back through the ledger
        if (capture is null) Check(false, "a capture backend is available");
        else
        {
            var shot = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.FromSeconds(2), Deadline.After(TimeSpan.FromSeconds(15)));
            var shown = shot.Ok ? $"{shot.Image!.Route}: {shot.Image!.MediaType} {shot.Image!.Width}x{shot.Image!.Height} {shot.Image!.Bytes.Length} bytes, native {shot.Image!.NativeBounds}, quiet {shot.Image!.Quiescent}" : shot.ToString();
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            Check(shot.Ok && (shot.Image!.MediaType == "image/png" ? shot.Image!.Bytes.Span[..8].SequenceEqual(png) : shot.Image!.Bytes.Span[..2].SequenceEqual(new byte[] { 0xFF, 0xD8 }))
                && shot.Image!.Width <= 1366 && shot.Image!.Height <= 768 && shot.Image!.Route is not null, "capture the fixture window (PNG, or JPEG over budget)", shown);
            if (shot.Ok)
            {
                var c = shot.Image!;
                var mid = capture.Ledger.Map(new ScreenPoint(c.Width / 2.0, c.Height / 2.0, c.CaptureId));
                var nb = c.NativeBounds;
                Check(mid.IsKnown && mid.Value.X >= nb.X && mid.Value.X < nb.X + nb.Width && mid.Value.Y >= nb.Y && mid.Value.Y < nb.Y + nb.Height,
                    "the image centre maps inside the window", mid.ToString());
                var outside = capture.Ledger.Map(new ScreenPoint(c.Width + 5, 0, c.CaptureId));
                Check(outside.IsAbsent, "a point outside the image is refused, never clamped", outside.ToString());
                // The window has moved and been resized by the actions: compare with its bounds now.
                var now = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.FirstOrDefault(w => w.Id == window.Id);
                if (now?.Bounds is { IsKnown: true } wb)
                    // Windows.Graphics.Capture covers the visible frame: the window rect less its invisible resize borders (up to ~8 px a side).
                    Check(nb.X >= wb.Value.X - 1 && nb.Y >= wb.Value.Y - 1 && nb.X + nb.Width <= wb.Value.X + wb.Value.Width + 1 && nb.Y + nb.Height <= wb.Value.Y + wb.Value.Height + 1
                        && nb.Width >= wb.Value.Width - 20 && nb.Height >= wb.Value.Height - 20,
                        "the capture covers the window's bounds", $"{nb} vs {wb.Value}");
            }
            var desk = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Display), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(15)));
            if (hiddenDesktop)
                Check(!desk.Ok, "a desktop that is never shown has no screen to capture (refused, not faked)", desk.ToString());
            else
                Check(desk.Ok, "capture the display", desk.Ok ? $"{desk.Image!.Width}x{desk.Image!.Height}, native {desk.Image!.NativeBounds}" : desk.ToString());
        }

        // ---- physical input through the generated ladders
        if (input is null) Check(false, "an input backend is available");
        else
        {
            var entryLive = await Live("Fixture entry");
            Check(entryLive.IsKnown, "entry resolves for input", entryLive.ToString());
            if (entryLive.IsKnown)
            {
                await backend.PerformAsync(entryLive.Value!, new AccessibleActionRequest(AccessibleAction.Focus), Deadline.After(TimeSpan.FromSeconds(5)));
                // Typing goes in at the caret, and backspace removes what is before it: put the caret at the end
                // through the accessibility text API, which needs no keyboard focus (a desktop that is never shown
                // has none, so whether the field already had it was luck; one CI run typed at the start).
                if ((await backend.ReadPropertiesAsync(entryLive.Value!, [Property.Value], Deadline.After(TimeSpan.FromSeconds(5))))[Property.Value] is { IsKnown: true } current)
                    await TextOperations.SetCaretAsync(backend, entryLive.Value!, current.Value!.Length, Deadline.After(TimeSpan.FromSeconds(5)));
                foreach (var i in FixtureSpec.Inputs.Where(i => Here(i.On)))
                {
                    var d = Deadline.After(TimeSpan.FromSeconds(20));
                    var headed = InputRouteCatalog.Allowed(i.Policy);
                    Outcome o;
                    string got;
                    switch (i.Check)
                    {
                        case InputCheck.Type:
                            o = await TextTyping.TypeAsync(input, backend, entryLive.Value!, window.Id, i.Arg, headed, d);
                            got = o.Effect == ActionEffect.Confirmed ? "confirmed" : Token(o);
                            break;
                        case InputCheck.Key:
                        {
                            var before = (await backend.ReadPropertiesAsync(entryLive.Value!, [Property.Value], d))[Property.Value];
                            o = await input.SendAsync(Chord(i.Arg) with { Field = entryLive.Value!.Identity }, window.Id, headed, d);
                            await Task.Delay(300);
                            var after = (await backend.ReadPropertiesAsync(entryLive.Value!, [Property.Value], d))[Property.Value];
                            got = o.Delivery == Delivery.NotDelivered ? Token(o)
                                : before.IsKnown && after.IsKnown && before.Value!.Length > 0 && after.Value == before.Value[..^1] ? "removes_last" : $"{Token(o)}: {before} -> {after}";
                            break;
                        }
                        default:
                            o = await input.SendAsync(Chord(i.Arg) with { Field = entryLive.Value!.Identity }, window.Id, headed, d);
                            got = Token(o);
                            break;
                    }
                    Check(got == i.Expect, i.What, $"{got}; {o.Effect}/{o.Delivery} via {o.Route}: {string.Join("; ", o.Evidence.Select(e => e.Detail))} {o.Hint}");
                }
            }
        }

        // ---- which field a window's keyboard is in, as the input system says it (what typing into a window behind others rests on)
        if (input is not null && await Live("Fixture entry") is { IsKnown: true } typed && await Live("Fixture password") is { IsKnown: true } secret)
        {
            var d = Deadline.After(TimeSpan.FromSeconds(10));
            await backend.PerformAsync(typed.Value!, new AccessibleActionRequest(AccessibleAction.Focus), d);
            // A desktop that is never shown gives no field the keyboard: input is posted to the field itself.
            var held = (await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxNodes: 1, Root: typed.Value!.Identity), d)).Nodes is [var node, ..] && node.States.Present.Contains(State.Focused);
            var (here, there) = (await input.ReachesAsync(typed.Value!.Identity, d), await input.ReachesAsync(secret.Value!.Identity, d));
            Check(os == SmokeOs.Linux ? !here.IsKnown && !there.IsKnown : here is { IsKnown: true, Value: true } && (!held || there is { IsKnown: true, Value: false }),
                "typed text reaches the field with the keyboard, not the other", $"entry {here}, password {there}, entry focused {held}");
        }

        // ---- pointer: capture, plan a click on the checkbox from its bounds, click, read the state back
        if (input is not null && capture is not null)
        {
            var d0 = Deadline.After(TimeSpan.FromSeconds(30));
            var stale = await input.SendAsync(new ClickInput(new ScreenPoint(1, 1, "cap-0")), window.Id, InputRouteCatalog.Allowed("headed"), d0);
            Check(stale.Refusal == RefusalCode.CaptureExpired, "a click on an unknown capture is refused (capture_expired)", $"{Token(stale)}: {stale.Hint}");
            foreach (var ps in FixtureSpec.Pointers.Where(p => Here(p.On)))
            {
                var d = Deadline.After(TimeSpan.FromSeconds(30));
                _tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), d);
                var box = _tree.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture checkbox" && n.Role.Role == Role.Checkbox);
                var shot = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.FromSeconds(1), d);
                if (box is null || !box.Bounds.IsKnown || !shot.Ok) { Check(false, ps.What, $"box {box?.Bounds}, capture {shot}"); continue; }
                var was = box.States.Present.Contains(State.Checked);
                var b = box.Bounds.Value;
                // A checkbox toggles from its box or its label: aim a little inside the left edge, at mid height.
                var (u, v) = CaptureLedger.ToImage(shot.Image!, b.X + Math.Min(8, b.Width / 2), b.Y + b.Height / 2);
                var click = await input.SendAsync(new ClickInput(new ScreenPoint(Math.Floor(u), Math.Floor(v), shot.Image!.CaptureId)), window.Id, InputRouteCatalog.Allowed(ps.Policy), d);
                await Task.Delay(400);
                _tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(), d);
                var now = _tree.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture checkbox" && n.Role.Role == Role.Checkbox)?.States.Present.Contains(State.Checked);
                var got = click.Delivery == Delivery.NotDelivered ? Token(click) : now == !was ? "flips" : $"no flip ({was} -> {now})";
                Check(got == ps.Expect, ps.What, $"{got}; {click.Effect} via {click.Route}: {click.Hint}");
            }

            if (cover is not null) await CoveredAsync(window, input, capture, cover);

            // A hover moves the pointer and leaves it there; what it opened is observed, never proven by the move.
            var hd = Deadline.After(TimeSpan.FromSeconds(15));
            var hshot = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, window.Id), TimeSpan.Zero, hd);
            if (hshot.Ok)
            {
                var hover = await input.SendAsync(new HoverInput(new ScreenPoint(hshot.Image!.Width / 2.0, hshot.Image!.Height / 2.0, hshot.Image!.CaptureId)), window.Id, InputRouteCatalog.Allowed("headed"), hd);
                Check(hover.Delivery == Delivery.DeliveredUnverified || (hiddenDesktop && hover.Delivery == Delivery.NotDelivered && hover.Refusal is not null),
                    "hover moves the pointer (delivered, unverified)", $"{hover.Delivery}/{Token(hover)} via {hover.Route}: {hover.Hint}");
            }
            else Check(false, "hover moves the pointer (delivered, unverified)", $"capture {hshot}");
        }

        // ---- a changed name is stale
        if (Find("Fixture button")?.Identity is { } button)
        {
            var forged = button with { Fields = new Dictionary<string, string>(button.Fields) { ["name"] = "Something else" } };
            var stale = await backend.ResolveAsync(forged, Deadline.After(TimeSpan.FromSeconds(5)));
            Check(stale.IsAbsent && (stale.Reason ?? "").StartsWith("stale", StringComparison.Ordinal), "changed name resolves as stale", stale.ToString());
        }
        else Check(false, "changed name resolves as stale", "button not observed");
        // Before and after the Act checks: a click that lands only before them points at what they leave behind (an open menu).
        if (capture is not null) await CaptureFunctionAsync(window, "before act");
        await ActAsync(window);
        if (capture is not null) await CaptureFunctionAsync(window, "after act");
        await WindowLayerAsync(window);
        return Finish();
    }

    /// <summary>
    /// The Capture function over the live desktop: a window, an element cut to its live bounds, and a zoom into the
    /// window's capture, each with its own id; the element and the zoom cover the native rectangles they name.
    /// </summary>
    private async Task CaptureFunctionAsync(WindowInfo window, string when)
    {
        var desk = new ComputerDesk(backend, input, windows, TimeSpan.FromSeconds(15), capture: capture);
        await desk.ObserveAsync(new ObserveWindows());
        var w = desk.WindowRef(window.Id);
        var whole = await desk.CaptureAsync(new CaptureRequest(Window: w, SettleMs: 300));
        Check(whole.Ok && whole.Capture!.Of.Window == w && whole.Image.Length > 0, $"capture ({when}): the window, with an id and its window ref",
            whole.Ok ? $"{whole.Capture!.Id} {whole.Capture.Width}x{whole.Capture.Height} {whole.Capture.Route}" : $"{whole.Error!.Code}: {whole.Error.Message}");
        if (!whole.Ok) return;
        var button = (await desk.ObserveAsync(new ObserveFind(w, Role: "button", Name: "Fixture button"))).Matches?.FirstOrDefault();
        if (button?.Bounds is { } b)
        {
            var element = await desk.CaptureAsync(new CaptureRequest(Element: button.Ref, SettleMs: 0));
            var nb = element.Capture?.Native.Bounds;
            Check(element.Ok && element.Capture!.Of.Element == button.Ref && nb is not null
                    && Math.Abs(nb.X - b.X) <= 2 && Math.Abs(nb.Y - b.Y) <= 2 && Math.Abs(nb.Width - b.Width) <= 3 && Math.Abs(nb.Height - b.Height) <= 3,
                $"capture ({when}): an element is its window cut to the element's bounds",
                element.Ok ? $"{nb} vs {b}" : $"{element.Error!.Code}: {element.Error.Message}");
        }
        else Check(false, $"capture ({when}): the fixture button has bounds", button is null ? "not found" : "no bounds");
        var c = whole.Capture!;
        var (x0, y0) = (c.Width / 4.0, c.Height / 4.0);
        var zoom = await desk.CaptureAsync(new CaptureRequest(Zoom: new CaptureZoom(c.Id, x0, y0, x0 + c.Width / 4.0, y0 + c.Height / 4.0), SettleMs: 0));
        var zb = zoom.Capture?.Native.Bounds;
        var want = (X: c.Native.Bounds.X + x0 * c.Native.ScaleX, Y: c.Native.Bounds.Y + y0 * c.Native.ScaleY);
        Check(zoom.Ok && zoom.Capture!.Parent == c.Id && zoom.Capture.Id != c.Id && zb is not null
                && Math.Abs(zb.X - want.X) <= 2 && Math.Abs(zb.Y - want.Y) <= 2 && zoom.Capture.Native.ScaleX <= c.Native.ScaleX,
            $"capture ({when}): a zoom is its own capture over the parent's box, at no less detail",
            zoom.Ok ? $"{zb} from ({want.X:0.#},{want.Y:0.#}); scale {zoom.Capture!.Native.ScaleX:0.###} vs {c.Native.ScaleX:0.###}" : $"{zoom.Error!.Code}: {zoom.Error.Message}");

        // Act's pointer step through the capture: the checkbox's centre planned in image pixels, clicked, read back by Observe;
        // a second click from the same capture flips it back (a capture serves more than one step).
        if (input is null) return;
        async Task<bool?> Checked() => (await desk.ObserveAsync(new ObserveFind(w, Role: "checkbox", Name: "Fixture checkbox"))).Matches?.FirstOrDefault()?.States?.Contains("checked");
        var box = (await desk.ObserveAsync(new ObserveFind(w, Role: "checkbox", Name: "Fixture checkbox"))).Matches?.FirstOrDefault()?.Bounds;
        if (box is null) { Check(false, $"capture ({when}): the checkbox has bounds"); return; }
        var fresh = (await desk.CaptureAsync(new CaptureRequest(Window: w, SettleMs: 300))).Capture!;
        var point = new ActPoint
        {
            Capture = fresh.Id,
            X = (box.X + box.Width / 2 - fresh.Native.Bounds.X) / fresh.Native.ScaleX,
            Y = (box.Y + box.Height / 2 - fresh.Native.Bounds.Y) / fresh.Native.ScaleY,
        };
        var before = await Checked();
        async Task<bool?> After(bool? not) // the toolkit flips the state asynchronously: poll briefly for it
        {
            for (var i = 0; i < 10; i++) { var v = await Checked(); if (v != not) return v; await Task.Delay(100); }
            return await Checked();
        }
        var first = await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActClick { At = point }] });
        var flipped = await After(before);
        var second = await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActClick { At = point }] });
        var back = await After(flipped);
        if (flipped == before)
        {
            // What is in the way: the same click a little inside the left edge, and the windows listed now.
            var edge = point with { X = (box.X + Math.Min(8, box.Width / 2) - fresh.Native.Bounds.X) / fresh.Native.ScaleX };
            await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActClick { At = edge }] });
            var listed = await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)));
            Console.WriteLine($"  info capture ({when}) no flip at the centre of {box}; at the left edge: {await After(before)}; windows: "
                + string.Join("; ", listed.Windows.Select(x => $"{x.App} {x.Title} {x.Bounds} focused {x.Focused}")));
            await ClickMissedAsync(desk, w, window, point, when, Checked);
        }
        Check(first.Steps.FirstOrDefault()?.Delivery is "delivered_unverified" or "delivered_verified" && before is not null && flipped == !before && back == before,
            $"act ({when}): a click planned on a capture lands, and the capture serves a second click",
            $"{before} -> {flipped} -> {back}; {first.Steps.FirstOrDefault()?.Route} {first.Steps.FirstOrDefault()?.Error?.Code} {second.Steps.FirstOrDefault()?.Error?.Code}");
    }

    /// <summary>
    /// Why a click did not land, read only once it has missed (a read between the steps can change their timing): the
    /// screen as an image, the menu bar items that say they are selected (open), and whether Escape lets clicks through again.
    /// </summary>
    private async Task ClickMissedAsync(ComputerDesk desk, string w, WindowInfo window, ActPoint point, string when, Func<Task<bool?>> isChecked)
    {
        async Task Menus(string at)
        {
            var d = Deadline.After(TimeSpan.FromSeconds(10));
            var bar = await backend.MenuBarAsync(window.Id, d);
            var nodes = bar.IsKnown ? (await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxDepth: 1, Root: bar.Value!.Identity), d)).Nodes : [];
            Console.WriteLine($"  info missed click ({when}), {at}: menu bar {string.Join(", ", nodes.Select(n => $"{n.Name.ValueOr("-")}{(n.States.Present.Contains(State.Selected) ? " [selected]" : "")}"))}; checkbox {await isChecked()}");
        }

        if (capture is not null && System.Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } temp)
        {
            var screen = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Display), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(15)));
            if (screen.Ok) await File.WriteAllBytesAsync(Path.Combine(temp, $"missed-click-{when.Replace(' ', '-')}-{System.Environment.ProcessId}.img"), screen.Image!.Bytes.ToArray());
            else Console.WriteLine($"  info missed click ({when}): no screen image: {screen}");
        }
        await Menus("as found");
        KeyInfo.Parse("escape", out var escape, out _, out _);
        for (var i = 1; i <= 2; i++)
        {
            await input!.SendAsync(new KeyChordInput([], escape), window.Id, InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(5)));
            await Task.Delay(500);
            await Menus($"after escape {i}");
            await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActClick { At = point }] });
            await Task.Delay(700);
            await Menus($"after escape {i} and a click");
        }
    }

    /// <summary>
    /// Act over the live desktop: a batch with query targets, typing read back, a wait and changes; the stop rule on a
    /// target that is not there (nothing sent); ambiguity refused with candidates; keys aimed at an element.
    /// </summary>
    private async Task ActAsync(WindowInfo window)
    {
        // The smoke's desktop is its own: it allows reading the clipboard on top of the default policy.
        var desk = new ComputerDesk(backend, input, windows, TimeSpan.FromSeconds(15), InputRouteCatalog.Allowed(InputRouteCatalog.DefaultPolicy) | Effect.ClipboardRead);
        var listed = await desk.ObserveAsync(new ObserveWindows());
        var w = desk.WindowRef(window.Id);
        var tree = await desk.ObserveAsync(new ObserveTree(w));
        Check(listed.Ok && tree.Ok, "act: observe issues the refs", tree.Error?.Message);

        ActResult Show(string what, ActResult r)
        {
            Console.WriteLine($"  info act {what}: ok={r.Ok} completed={r.Completed}/{r.Total} emitted={r.InputEmitted} {r.Error?.Code}");
            foreach (var s in r.Steps)
                Console.WriteLine($"         {s.Index} {s.Step} {s.Target} {s.Delivery}/{s.Effect} via {s.Route}{(s.Typing is { } t ? $" typing {t.Outcome} {t.Arrived}/{t.Of}" : "")}{(s.Error is { } e ? $" [{e.Code}: {e.Message}]" : "")}{(s.Warning is { } wn ? $" (warning: {wn})" : "")}");
            return r;
        }

        var steps = new List<ActStep>
        {
            new ActCheck { Find = new ActQuery { Role = "checkbox", Name = "Fixture checkbox" } },
            new ActSetValue { Find = new ActQuery { Role = "slider", Name = "Fixture slider" }, Value = "60" },
            new ActWait { Until = new WaitCondition { Element = new WaitElement { Find = new ActQuery { Role = "checkbox", Name = "Fixture checkbox", State = "checked" } } } },
        };
        if (input is not null)
            steps.AddRange([
                new ActType { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Text = "act text", Mode = "replace" },
                new ActKeys { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Keys = "end" },
            ]);
        // Select all, then type over it: the field holds the text once only if the shortcut arrived as one (read back below).
        // Not on macOS, whose fixture has no Edit menu to answer the shortcut, nor on a hidden Windows desktop, where a posted key has no modifiers.
        if (input is not null && os != SmokeOs.MacOS && !(hiddenDesktop && os == SmokeOs.Windows))
            steps.AddRange([
                new ActKeys { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Keys = "primary+a" },
                new ActType { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Text = "act text" },
            ]);
        var batch = Show("batch", await desk.ActAsync(new ActRequest { Window = w, Steps = steps }, "smoke-1"));
        Check(batch.Ok && batch.Completed == steps.Count, "act: a batch of query targets runs to the end", batch.Steps.LastOrDefault(s => s.Error is not null)?.Error?.Message);
        Check(batch.Steps[0].Effect == "confirmed" && batch.Steps[1].Effect == "confirmed", "act: check and setValue are read back", $"{batch.Steps[0].Effect}, {batch.Steps.ElementAtOrDefault(1)?.Effect}");
        Check(batch.Steps[2].Matched is { Length: > 0 }, "act: a satisfied wait names what matched", batch.Steps[2].Matched);
        if (input is not null)
        {
            var typed = batch.Steps.ElementAtOrDefault(3);
            Check(typed?.Typing?.Outcome == "confirmed" && typed.Typing.Arrived == 8, "act: replace typing is confirmed by the field", $"{typed?.Typing}");
            var value = await desk.ObserveAsync(new ObserveRead(typed?.Target ?? "", ["value"]));
            Check(value.Properties?.FirstOrDefault()?.Value == "act text", "act: the field holds only the typed text", value.Properties?.FirstOrDefault()?.Value);
        }
        Check(batch.Changes is { Count: > 0 } && batch.Changes[0].Changes.Changed.Count > 0, "act: changes against the tree last read",
            batch.Changes is { Count: > 0 } c ? $"{c[0].Changes.Changed.Count} changed, {c[0].Changes.Added.Count} added" : "none");

        var replay = await desk.ActAsync(new ActRequest { Window = w, Steps = steps }, "smoke-1");
        Check(replay.Replayed == true, "act: the same call again is replayed, not re-run");

        var stopped = Show("stop", await desk.ActAsync(new ActRequest
        {
            Window = w,
            Steps = [new ActPress { Find = new ActQuery { Role = "button", Name = "No such control" } }, new ActPress { Find = new ActQuery { Name = "Fixture button" } }],
        }));
        Check(!stopped.Ok && stopped.StoppedAt == 0 && stopped.NotAttempted == 1 && !stopped.InputEmitted && stopped.Steps[0].Error?.Code == "stale_element",
            "act: a target that is not there stops the batch and nothing is sent", stopped.Steps.FirstOrDefault()?.Error?.Code);
        Check(stopped.Next is not null, "act: a stopped batch says what to read next");

        var ambiguous = Show("ambiguous", await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActSelect { Find = new ActQuery { Role = "radio" } }] }));
        Check(ambiguous.Steps.FirstOrDefault()?.Error is { Code: "ambiguous_target" } amb && amb.Message.Contains("Fixture radio", StringComparison.Ordinal),
            "act: several matches are refused with the candidates", ambiguous.Steps.FirstOrDefault()?.Error?.Message);

        // set_value ends the edit with the field's own gesture and proves the app kept the value.
        var commit = Show("commit", await desk.ActAsync(new ActRequest
        {
            Window = w,
            Steps = [new ActSetValue { Find = new ActQuery { Role = "textbox", Name = "Fixture entry" }, Value = "commit text" }],
        }));
        Check(commit.Steps.FirstOrDefault()?.Committed == "committed", "act: setValue ends the edit and the field keeps the value (committed)",
            $"{commit.Steps.FirstOrDefault()?.Committed} via {commit.Steps.FirstOrDefault()?.Route}: {string.Join("; ", commit.Steps.FirstOrDefault()?.Evidence?.Select(e => e.Detail) ?? [])}");

        // The clipboard: Act's setClipboard, read back through Observe clipboard (a hidden Windows desktop shares the user's: refused).
        if (windows is not null)
        {
            var text = "hpd act clipboard é✓ " + Guid.NewGuid().ToString("N")[..8];
            var put = Show("clipboard", await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActSetClipboard { Text = text }] }));
            var got = await desk.ObserveAsync(new ObserveClipboard());
            if (hiddenDesktop)
                Check(put.Steps.FirstOrDefault()?.Error?.Code == "clipboard_shared" && got.Error?.Code == "clipboard_shared",
                    "act: the clipboard of a desktop that shares the user's is refused both ways", $"{put.Steps.FirstOrDefault()?.Error?.Code}, {got.Error?.Code}");
            else
                Check(put.Ok && got.Text?.Text == text, "act: setClipboard, then Observe clipboard reads the same text",
                    $"{put.Steps.FirstOrDefault()?.Effect} {put.Steps.FirstOrDefault()?.Error?.Message}; read {got.Text?.Text ?? got.Error?.Message}");
        }

        // The menu walk: two paths that run (proven by the status line they change), a disabled item, a missing label.
        var menu = Show("menu", await desk.ActAsync(new ActRequest
        {
            Window = w,
            Steps =
            [
                new ActMenu { Path = ["File", "Open"] },
                new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "Fixture status: opened" } } },
                new ActMenu { Path = ["File", "Recent", "Report.txt"] },
                new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "opened Report.txt" } } },
            ],
        }));
        Check(menu.Ok, "act: menu paths run, one level and two levels deep, proven by what they changed",
            menu.Steps.FirstOrDefault(s => s.Error is not null)?.Error?.Message);
        if (!menu.Ok)
        {
            // What the menu looks like when File is open: its subtree and any new windows, for the next fix.
            var bar = await backend.MenuBarAsync(window.Id, Deadline.After(TimeSpan.FromSeconds(10)));
            var file = bar.IsKnown ? (await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxDepth: 1, Root: bar.Value!.Identity), Deadline.After(TimeSpan.FromSeconds(10)))).Nodes.FirstOrDefault(n => n.Name.Value == "File") : null;
            if (file is not null && (await backend.ResolveAsync(file.Identity, Deadline.After(TimeSpan.FromSeconds(5)))).Value is { } live)
            {
                var known = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Select(x => x.Id).ToHashSet();
                await backend.PerformAsync(live, new AccessibleActionRequest(os == SmokeOs.Windows ? AccessibleAction.Expand : AccessibleAction.Press), Deadline.After(TimeSpan.FromSeconds(5)));
                await Task.Delay(800);
                foreach (var n in (await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxDepth: 3, Root: file.Identity), Deadline.After(TimeSpan.FromSeconds(10)))).Nodes)
                    Console.WriteLine($"  info menu tree: {new string(' ', 2 * n.Depth)}{RoleInfo.Token(n.Role.Role)} \"{n.Name.ValueOr("")}\" ({n.NativeRole})");
                foreach (var nw in (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Where(x => !known.Contains(x.Id)))
                    foreach (var n in (await backend.ReadTreeAsync(nw.Id, new TreeQuery(MaxDepth: 3), Deadline.After(TimeSpan.FromSeconds(10)))).Nodes)
                        Console.WriteLine($"  info menu window {nw.Title.ValueOr("")}: {new string(' ', 2 * n.Depth)}{RoleInfo.Token(n.Role.Role)} \"{n.Name.ValueOr("")}\" ({n.NativeRole})");
                if (input is not null) { KeyInfo.Parse("escape", out var esc, out _, out _); await input.SendAsync(new KeyChordInput([], esc), window.Id, InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(5))); }
            }
        }
        var disabled = Show("menu disabled", await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActMenu { Path = ["File", "Disabled item"] }] }));
        Check(disabled.Steps.FirstOrDefault()?.Error is { Code: "menu_item_disabled" } off && !off.Message.Contains("may still be open", StringComparison.Ordinal), "act: a disabled menu item is refused and the menu closes", disabled.Steps.FirstOrDefault()?.Error?.Message);
        var missing = Show("menu missing", await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActMenu { Path = ["File", "No such item"] }] }));
        Check(missing.Steps.FirstOrDefault()?.Error is { Code: "menu_item_not_found" } nf && nf.Message.Contains("\"Open\"", StringComparison.Ordinal) && !nf.Message.Contains("may still be open", StringComparison.Ordinal),
            "act: a missing label lists the items there and closes the menu", missing.Steps.FirstOrDefault()?.Error?.Message);
        if (os == SmokeOs.MacOS && capture is not null) await ClickAfterMenuAsync(window);

        var settle = Show("settle", await desk.ActAsync(new ActRequest
        {
            Window = w,
            Steps = [new ActSetValue { Find = new ActQuery { Role = "slider", Name = "Fixture slider" }, Value = "20" }, new ActWait { Until = new WaitCondition { Settle = true }, TimeoutMs = 3000 }],
        }));
        Console.WriteLine($"  info act settle after setValue: {(settle.Ok ? "settled" : settle.Steps.LastOrDefault()?.Error?.Code)}");
        await LookAlikesAsync(desk, w);
    }

    /// <summary>
    /// Three Remove buttons that look the same: after the first is used and gone, the second's ref still means the second
    /// (not the third, which now stands at its place), and the first's ref means nothing.
    /// </summary>
    private async Task LookAlikesAsync(ComputerDesk desk, string w)
    {
        async Task<string?> StatusAsync()
        {
            await Task.Delay(400);
            return (await desk.ObserveAsync(new ObserveTree(w))).Tree?.Elements.Select(e => e.Name).FirstOrDefault(n => n?.StartsWith("Fixture status: removed", StringComparison.Ordinal) == true);
        }
        var refs = (await desk.ObserveAsync(new ObserveTree(w))).Tree?.Elements.Where(e => e.Name == "Remove").Select(e => e.Ref).ToList() ?? [];
        Check(refs.Count == 3, "look-alikes: three Remove buttons have three refs", string.Join(", ", refs));
        if (refs.Count != 3) return;
        async Task<ActStepResult?> Press(string r) => (await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActPress { Target = r }] })).Steps.FirstOrDefault();
        await Press(refs[0]);
        var first = await StatusAsync();
        var gone = await Press(refs[0]);
        var still = await StatusAsync();
        Check(first == "Fixture status: removed Item one" && still == first && gone?.Error?.Code == "stale_element",
            "look-alikes: the ref of a removed button is refused, though another stands at its place", $"{first}; then {still}; {gone?.Error?.Code}: {gone?.Error?.Message}");
        var second = await Press(refs[1]);
        var after = await StatusAsync();
        Check(after == "Fixture status: removed Item two", "look-alikes: the second button's ref still means the second after the first is gone", $"{after}; {second?.Effect} {second?.Error?.Message}");
    }

    /// <summary>
    /// macOS: a click after a menu step lands, however the step ended.
    /// </summary>
    private async Task ClickAfterMenuAsync(WindowInfo window)
    {
        var desk = new ComputerDesk(backend, input, windows, TimeSpan.FromSeconds(15), InputRouteCatalog.Allowed("headed"), capture);
        var w = desk.WindowRef(window.Id);
        async Task<CheckState> BoxAsync()
        {
            var m = (await desk.ObserveAsync(new ObserveFind(w, Role: "checkbox", Name: "Fixture checkbox"))).Matches?.FirstOrDefault();
            return new(m?.States?.Contains("checked"), m?.Bounds);
        }
        var said = "";
        async Task<bool> LandsAsync()
        {
            var before = await BoxAsync();
            var shot = (await desk.CaptureAsync(new CaptureRequest(Window: w, SettleMs: 0))).Capture;
            if (before.Bounds is not { } b || shot is null) return false;
            var at = new ActPoint { Capture = shot.Id, X = (b.X + b.Width / 2 - shot.Native.Bounds.X) / shot.Native.ScaleX, Y = (b.Y + b.Height / 2 - shot.Native.Bounds.Y) / shot.Native.ScaleY };
            var r = await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActClick { At = at }] });
            var step = r.Steps.FirstOrDefault();
            said = $"box {before.Checked} at {b}; {step?.Effect}/{step?.Delivery} {step?.Error?.Code}{r.Error?.Code} {step?.Error?.Message}{r.Error?.Message}";
            for (var i = 0; i < 10; i++, await Task.Delay(100)) if ((await BoxAsync()).Checked != before.Checked) return true;
            return false;
        }

        // What the system shows of the menus meanwhile, beside what the fixture says of their tracking.
        using var stop = new CancellationTokenSource();
        var watching = menuWatch is null ? Task.CompletedTask : Task.Run(async () =>
        {
            for (string? last = null; !stop.IsCancellationRequested; await Task.Delay(10))
                if (menuWatch() is var now && now != last) Console.WriteLine($"  watch: {last = now}");
        });

        await using var heard = menuWatch is not null && backend is IAccessibilityEvents listen
            ? await listen.SubscribeAsync(window.Id, new HashSet<EventKind> { EventKind.MenuOpened, EventKind.MenuClosed }, Deadline.After(TimeSpan.FromSeconds(5))) : null;
        var hearing = heard is null ? Task.CompletedTask : Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var signal in heard.Feed.Drain(out _)) Console.WriteLine($"  watch: heard {signal.Kind}");
                await heard.Feed.NextAsync(TimeSpan.FromMilliseconds(100));
            }
        });

        // Each way of leaving a menu, then a click that must reach the window: a menu left open takes it (macOS).
        async Task TryAsync(string after, bool pause, params string[][] paths)
        {
            var menus = new List<string>();
            foreach (var path in paths)
            {
                Console.WriteLine($"  watch: step {string.Join(" > ", path)}");
                var step = (await desk.ActAsync(new ActRequest { Window = w, Steps = [new ActMenu { Path = path }] })).Steps.FirstOrDefault();
                menus.Add(string.Join("; ", step?.Evidence?.Select(e => e.Detail) ?? []) + step?.Error?.Code);
            }
            if (pause)
            {
                Console.WriteLine("  watch: a pause without input");
                await Task.Delay(1500);
            }
            Console.WriteLine("  watch: click");
            Check(await LandsAsync(), $"act: a click after {after} lands", $"{string.Join(" | ", menus)}; {said}");
        }
        await TryAsync("the menus above", false);
        await TryAsync("a menu item ran", false, ["File", "Open"]);
        await TryAsync("an item two levels deep ran", false, ["File", "Recent", "Report.txt"]);
        await TryAsync("a missing item and a pause", true, ["File", "No such item"]);
        await TryAsync("a missing item", false, ["File", "No such item"]);
        await TryAsync("a disabled item", false, ["File", "Disabled item"]);
        await TryAsync("two items ran and two failed", false, ["File", "Open"], ["File", "Recent", "Report.txt"], ["File", "Disabled item"], ["File", "No such item"]);
        stop.Cancel();
        await Task.WhenAll(watching, hearing);
    }

    private readonly record struct CheckState(bool? Checked, RectView? Bounds);

    /// <summary>
    /// The window layer through the shared executor: minimize, restore, maximize, restore, place, activate, and last close
    /// (the fixture's end). What each answers depends on the window system: X11 without a window manager has no minimized
    /// or maximized state and refuses them.
    /// </summary>
    private async Task WindowLayerAsync(WindowInfo window)
    {
        if (windows is null) { Console.WriteLine("  info no window system backend: window layer not checked"); return; }
        var system = windows.System;
        var stateless = system == WindowSystem.LinuxX11 && !windows.Requirements.Contains("ewmh_window_manager");
        Console.WriteLine($"  info window system {system} [{string.Join(", ", windows.Requirements)}]");
        async Task<Outcome> Op(WindowSubject s, Rect? at = null) =>
            await WindowOperations.RunAsync(system, windows, backend, window.Id, new WindowRequest(s, at), InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(20)));
        string Show(Outcome o) => $"{o.Effect}/{o.Delivery} via {o.Route}{(o.Refusal is { } r ? " " + RefusalInfo.Token(r) : "")}: {string.Join("; ", o.Evidence.Select(e => e.Detail))} {o.Hint}";
        void Expect(Outcome o, string what, bool refusedWithoutWm = false)
        {
            if (stateless && refusedWithoutWm) Check(o.Refusal == RefusalCode.NoWindowManager, $"{what}: refused without a window manager", Show(o));
            else Check(o.Effect == ActionEffect.Confirmed, what, Show(o));
        }

        Expect(await Op(WindowSubject.Minimize), "window layer: minimize, read back", refusedWithoutWm: true);
        Expect(await Op(WindowSubject.Restore), "window layer: restore a minimized window");
        if (os != SmokeOs.MacOS) // macOS has no maximize; the zoom route is unproven (spec verify)
        {
            Expect(await Op(WindowSubject.Maximize), "window layer: maximize, read back", refusedWithoutWm: true);
            Expect(await Op(WindowSubject.Restore), "window layer: restore a maximized window");
        }
        // Larger than the fixture's natural size: toolkits enforce a minimum from their content (GTK keeps 780x660).
        // AppKit keeps this fixture's height (it fits its content), so macOS changes the position and the width only.
        var current = (await windows.ReadAsync(window.Id, Deadline.After(TimeSpan.FromSeconds(5)))).Frame;
        var place = os == SmokeOs.MacOS && current.IsKnown ? new Rect(120, 60, current.Value.Width + 40, current.Value.Height) : new Rect(120, 90, 840, 700);
        Expect(await Op(WindowSubject.MoveResize, place), "window layer: place the frame, read back");
        // Minimized first, so the activation has something to do: it must bring the window back to the front.
        if (!stateless && os != SmokeOs.MacOS) Expect(await Op(WindowSubject.Minimize), "window layer: minimize again before activating");
        var activate = await Op(WindowSubject.Activate);
        // A desktop that is never shown may decline the foreground: that is foreground_denied, never a false success.
        Check(activate.Effect == ActionEffect.Confirmed || (hiddenDesktop && activate.Refusal == RefusalCode.ForegroundDenied), "window layer: activate, read back", Show(activate));
        await ClipboardAsync(system);
        Expect(await Op(WindowSubject.Close), "window layer: close asks the window to close; it is gone");
    }

    /// <summary>
    /// The clipboard: a write read back, then a read. A Windows desktop unit that shares the user's window station refuses
    /// both (clipboard_shared) rather than touch the user's clipboard.
    /// </summary>
    private async Task ClipboardAsync(WindowSystem system)
    {
        var text = $"hpd clipboard é✓ {Guid.NewGuid():N}";
        var allowed = InputRouteCatalog.Allowed("headed") | Effect.ClipboardRead | Effect.ClipboardWrite;
        var wrote = await ClipboardOperations.WriteAsync(system, windows, text, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
        var shared = windows is not null && !windows.Requirements.Contains(WindowRequirements.WindowStationPrivate) && system == WindowSystem.Windows;
        // A Windows desktop unit shares the user's window station, and with it the clipboard: only WinSta0 is interactive,
        // and on any other window station the desktop is never visible, so UI Automation sees no windows there. The unit
        // refuses the clipboard instead of touching the user's.
        if (hiddenDesktop && system == WindowSystem.Windows)
            Check(shared, "the Windows desktop unit refuses the clipboard: it shares the user's window station", string.Join(", ", windows?.Requirements ?? new HashSet<string>()));
        var show = $"{wrote.Effect}/{wrote.Delivery} via {wrote.Route}{(wrote.Refusal is { } r ? " " + RefusalInfo.Token(r) : "")}: {string.Join("; ", wrote.Evidence.Select(e => e.Detail))} {wrote.Hint}";
        if (shared) { Check(wrote.Refusal == RefusalCode.ClipboardShared, "clipboard: refused where the window station is the user's (clipboard_shared)", show); return; }
        Check(wrote.Effect == ActionEffect.Confirmed, "clipboard: write text, read back", show);
        var read = await ClipboardOperations.ReadAsync(system, windows, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
        Check(read.Text.IsKnown && read.Text.Value == text, "clipboard: read the text", $"{read.Text} via {read.Route}");
        // Another client reads what the helper owns: the owner's answer path (X11 SelectionRequest, Wayland send).
        if (anotherApp?.Invoke() is { } other)
            await using (other)
            {
                var theirs = await ClipboardOperations.ReadAsync(system, other, allowed, Deadline.After(TimeSpan.FromSeconds(10)));
                Check(theirs.Text.IsKnown && theirs.Text.Value == text, "clipboard: another client reads the text the helper put there", $"{theirs.Text} via {theirs.Route}");
            }
    }

    /// <summary>The lower layer's newer calls: app name, search, subtree walks, the focused element and the menu bar.</summary>
    private async Task LowerLayerAsync(WindowInfo window)
    {
        var d = Deadline.After(TimeSpan.FromSeconds(30));
        Check(window.App is { IsKnown: true, Value.Length: > 0 }, "the window names its app", window.App.ToString());

        var button = Find("Fixture button");
        var found = await backend.FindAsync(window.Id, new ElementSearch(Roles: new HashSet<Role> { Role.Button }, Name: "Fixture button", NameExact: true, Limit: 5), d);
        var hit = found.Matches.FirstOrDefault();
        Check(hit is not null && button is not null && hit.Identity.NativeId == button.Identity.NativeId && hit.Role.Role == Role.Button && hit.Name.Value == "Fixture button" && found.Total == 1,
            $"find the button by role and exact name ({(os == SmokeOs.Windows ? "native" : "walk")} search)",
            $"{found.Total} via {found.Route}, complete {found.Complete} {found.IncompleteReason}: {string.Join(", ", found.Matches.Select(m => $"{m.Name.Value}#{m.Identity.NativeId}"))}");
        Check(found.Route == (os == SmokeOs.Windows ? "native" : "walk"), "search runs where the spec says", found.Route);
        if (hit is not null)
        {
            var live = await backend.ResolveAsync(hit.Identity, d);
            Check(live.IsKnown, "a search result resolves again", live.ToString());
        }
        var contains = await backend.FindAsync(window.Id, new ElementSearch(Name: "fixture", Limit: 3), d);
        Check(contains.Matches.Count == 3 && contains.Total > 3, "a contains search is capped and counts every match", $"{contains.Matches.Count} of {contains.Total}");

        if (button?.Parent is { } parentIndex)
        {
            // The button's container, or the button itself where the toolkit puts it straight in the window (AppKit).
            var parent = _tree.Nodes[parentIndex].Depth > 0 ? _tree.Nodes[parentIndex] : button;
            var sub = await backend.ReadTreeAsync(window.Id, new TreeQuery(Root: parent.Identity), d);
            Check(sub.Nodes.Count >= 1 && sub.Nodes.Count < _tree.Nodes.Count && sub.Nodes[0].Role.Role == parent.Role.Role
                  && sub.Nodes.Any(n => n.Name.Value == "Fixture button" && n.Role.Role == Role.Button),
                "a subtree walk starts at its root and holds the button", $"{sub.Nodes.Count} of {_tree.Nodes.Count} nodes, root {sub.Nodes.FirstOrDefault()?.Role.Role}");
            var inner = sub.Nodes.FirstOrDefault(n => n.Name.Value == "Fixture button" && n.Role.Role == Role.Button);
            if (inner is not null)
            {
                var again = await backend.ResolveAsync(inner.Identity, d);
                Check(again.IsKnown, "an element from a subtree walk resolves again", again.ToString());
            }
        }
        else Check(false, "a subtree walk starts at its root and holds the button", "the button has no parent in the tree");
        var gone = new ElementIdentity(window.Id, os == SmokeOs.Linux ? ":1.99999|/org/a11y/atspi/accessible/99999999" : "",
            new Dictionary<string, string> { ["index_path"] = "0.999" });
        var staleTree = await backend.ReadTreeAsync(window.Id, new TreeQuery(Root: gone), d);
        Check(staleTree.Nodes.Count == 0 && !staleTree.Complete && staleTree.IncompleteReason == TreeQuery.StaleRoot,
            "a subtree whose root is gone is unknown, not empty", $"{staleTree.Nodes.Count} nodes, {staleTree.IncompleteReason}");

        var bar = await backend.MenuBarAsync(window.Id, d);
        Check(bar.IsKnown, "the menu bar is found", bar.IsKnown ? $"{bar.Value!.NativeRole} -> {RoleInfo.Token(bar.Value.Role.Role)}" : bar.ToString());
        if (bar.IsKnown)
        {
            var menus = await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxDepth: 2, Root: bar.Value!.Identity), d);
            Check(menus.Nodes.Any(n => n.Name.Value == "File"), "the menu bar holds the File menu",
                string.Join(", ", menus.Nodes.Take(8).Select(n => $"{RoleInfo.Token(n.Role.Role)} {n.Name}")));
        }

        // Focus is the desktop's: report it, and when it is known it must resolve.
        var focused = await backend.FocusedAsync(d);
        Console.WriteLine($"  info focused element: {(focused.IsKnown ? $"{RoleInfo.Token(focused.Value!.Role.Role)} \"{focused.Value.Name.Value}\" in {focused.Value.Identity.Window.Value}" : focused.ToString())}");
        if (focused.IsKnown)
        {
            var live = await backend.ResolveAsync(focused.Value!.Identity, d);
            Check(live.IsKnown, "the focused element resolves", live.ToString());
        }
    }

    private async Task<Outcome> Do(string name, AccessibleAction action, string? value)
    {
        var node = Find(name);
        if (node is null) return Outcome.Refused(RefusalCode.StaleElement, "find", $"{name} not observed");
        var live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
        if (!live.IsKnown && (live.Reason ?? "").StartsWith("stale", StringComparison.Ordinal))
        {
            // What the stale hint asks of a caller: observe again (the window list too), then act on the fresh identity.
            var again = await SettledWindowAsync();
            _tree = await backend.ReadTreeAsync(again?.Id ?? _tree.Window, new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(30)));
            // A window-level action acts on the tree's root, the window itself, whatever its title reads now.
            node = Find(name) ?? (name == FixtureSpec.WindowTitle && _tree.Nodes.Count > 0 ? _tree.Nodes[0] : null);
            if (node is null)
            {
                var all = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows.Where(w => w.ProcessId == fixtureProcessId);
                Console.WriteLine($"         (observed again: windows {string.Join("; ", all.Select(w => $"{w.Id.Value} title {w.Title} bounds {w.Bounds}"))}; " +
                    $"tree of {again?.Id.Value}: {_tree.Nodes.Count} nodes, root {(_tree.Nodes.Count > 0 ? $"{_tree.Nodes[0].NativeRole} {_tree.Nodes[0].Name}" : _tree.IncompleteReason)})");
            }
            if (node is null) return Outcome.Refused(RefusalCode.StaleElement, "find", $"{name} not observed after observing again");
            live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
        }
        if (!live.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, "resolve", live.ToString());
        return await backend.PerformAsync(live.Value!, new AccessibleActionRequest(action, value), Deadline.After(TimeSpan.FromSeconds(5)));
    }

    private async Task<Evidence<string>> Prop(string name, Property property)
    {
        // A property belongs to the element that carries it: try every element with the name.
        foreach (var node in _tree.Nodes.Where(n => n.Name.Value == name))
        {
            var live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
            if (!live.IsKnown) continue;
            var e = (await backend.ReadPropertiesAsync(live.Value!, [property], Deadline.After(TimeSpan.FromSeconds(5))))[property];
            if (e.IsKnown) return e;
            if (node == _tree.Nodes.Last(n => n.Name.Value == name)) return e;
        }
        return Evidence<string>.Unknown("not observed");
    }

    /// <summary>
    /// The fixture's window once it lists with its title again, bounded (6 s): a window in transition (AppKit's
    /// full-screen enter and exit list an untitled stand-in for a while) settles before it is observed.
    /// </summary>
    private async Task<WindowInfo?> SettledWindowAsync()
    {
        WindowInfo? found = null;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            found = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)))).Windows
                .Where(w => w.ProcessId == fixtureProcessId).OrderByDescending(w => w.Title.Value == FixtureSpec.WindowTitle).FirstOrDefault();
            if (found?.Title.Value == FixtureSpec.WindowTitle) break;
            await Task.Delay(500);
        }
        return found;
    }

    private static string Token(Outcome o) => o.Refusal is { } r ? RefusalInfo.Token(r) : o.Effect.ToString();

    /// <summary>"alt+f4" as a chord: every token but the last is a modifier.</summary>
    private static KeyChordInput Chord(string combo)
    {
        var parts = combo.Split('+');
        var mods = new List<Modifier>();
        foreach (var p in parts[..^1])
            if (KeyInfo.Parse(p, out _, out var m, out _) == KeyParseResult.Modifier) mods.Add(m);
        KeyInfo.Parse(parts[^1], out var key, out _, out _);
        return new KeyChordInput(mods, key);
    }

    /// <summary>The first element with the name that resolves and answers a text length (the field, not its label).</summary>
    private async Task<Evidence<LiveElement>> Live(string name)
    {
        Evidence<LiveElement> last = Evidence<LiveElement>.Unknown("not observed");
        foreach (var node in _tree.Nodes.Where(n => n.Name.Value == name))
        {
            last = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
            if (!last.IsKnown) continue;
            var len = await backend.TextAsync(last.Value!, TextOperation.Length, default, Deadline.After(TimeSpan.FromSeconds(5)));
            if (len.IsKnown || len.Reason == TextOperations.SecureReason) return last;
        }
        return last;
    }

    /// <summary>A cell as an element: found by its place, resolved again by its identity, and holding the text the table reads there.</summary>
    private async Task CheckCellElement(TableSpec spec)
    {
        var d = Deadline.After(TimeSpan.FromSeconds(10));
        var cell = Evidence<ObservedNode>.Unknown("not observed");
        foreach (var node in _tree.Nodes.Where(n => n.Name.Value == "Fixture table"))
        {
            var table = await backend.ResolveAsync(node.Identity, d);
            if (!table.IsKnown) continue;
            cell = await backend.CellAsync(table.Value!, new TableCellAddress(spec.Row, spec.Column), d);
            if (cell.IsKnown) break;
        }
        var at = $"cell element {spec.Row},{spec.Column}";
        if (spec.Value is not [var text])
        {
            Check(cell.IsAbsent, $"{at} is absent", cell.IsKnown ? cell.Value!.Name.ToString() : cell.ToString());
            return;
        }
        Check(cell.IsKnown, $"{at} is found", cell.IsKnown ? $"{cell.Value!.NativeRole} -> {RoleInfo.Token(cell.Value.Role.Role)}" : cell.ToString());
        if (!cell.IsKnown) return;
        var again = await backend.ResolveAsync(cell.Value!.Identity, d);
        Check(again.IsKnown, $"{at} resolves again", again.ToString());
        // The text is the cell's own or, where a cell is a container, that of what it holds.
        var inside = await backend.ReadTreeAsync(cell.Value.Identity.Window, new TreeQuery(Root: cell.Value.Identity, Properties: new HashSet<Property> { Property.Value }), d);
        var shown = inside.Nodes.SelectMany(n => new[] { n.Name.Value, n.Properties.TryGetValue(Property.Value, out var v) ? v.Value : null }).Where(t => !string.IsNullOrEmpty(t)).ToList();
        Check(shown.Contains(text), $"{at} holds \"{text}\"", $"[{string.Join(", ", shown)}] {inside.IncompleteReason}");
    }

    private async Task<Evidence<IReadOnlyList<string>>> Table(string name, TableOperation operation, TableCellAddress cell)
    {
        Evidence<IReadOnlyList<string>> last = Evidence<IReadOnlyList<string>>.Unknown("not observed");
        foreach (var node in _tree.Nodes.Where(n => n.Name.Value == name))
        {
            var live = await backend.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)));
            if (!live.IsKnown) continue;
            last = await backend.ReadTableAsync(live.Value!, operation, cell, Deadline.After(TimeSpan.FromSeconds(10)));
            if (last.IsKnown) return last;
        }
        return last;
    }

    private int Finish()
    {
        Console.WriteLine(_failures.Count == 0 ? "LIVE SMOKE OK" : $"LIVE SMOKE FAILED: {string.Join("; ", _failures)}");
        return _failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Raw native facts of the tree (each NativeDetail key as an array), for unit-test fixtures. Secure values are never read.</summary>
    /// <summary>The fixture's walk, saved as a tree capture (the GTK replay tests load it).</summary>
    private async Task Record(ObservedTree tree, string path)
    {
        var toolkit = os switch { SmokeOs.Windows => "winforms", SmokeOs.MacOS => "appkit", _ => "gtk3" };
        await TreeCapture.SaveAsync(path, new TreeCapture.Header("fixture", toolkit, backend.Platform, tree.Nodes.FirstOrDefault()?.Name.ValueOr(null), "live smoke --record", 0), tree);
        Console.WriteLine($"recorded {tree.Nodes.Count} nodes to {path}");
    }
}
