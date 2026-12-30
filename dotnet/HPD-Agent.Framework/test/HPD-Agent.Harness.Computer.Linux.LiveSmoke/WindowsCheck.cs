using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// Several windows of one process: text, a click and a capture meant for one window reach that window and no other, also
/// when another is larger, in front, or has the same title. Null when it all holds.
/// </summary>
internal static class WindowsCheck
{
    private static readonly (string Title, string Field)[] All = [("Notes", "Body"), ("Find", "Find what"), ("Untitled", "First"), ("Untitled", "Second")];

    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, ICaptureBackend capture, string python, string fixture, bool placed = true)
    {
        using var app = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        try
        {
            static Deadline D() => Deadline.After(TimeSpan.FromSeconds(15));
            var windows = new Dictionary<string, WindowInfo>();
            for (var i = 0; i < 40 && windows.Count < All.Length; i++, await Task.Delay(250))
                foreach (var w in (await a11y.ListWindowsAsync(D())).Windows.Where(w => w.ProcessId == app.Id))
                    if (await FieldAsync(w.Id) is { } f) windows[f.Name.Value!] = w;
            if (windows.Count < All.Length) return $"windows: only {string.Join(", ", windows.Keys)} appeared";

            async Task<ObservedNode?> FieldAsync(WindowId id) =>
                (await a11y.ReadTreeAsync(id, new TreeQuery(), D())).Nodes.FirstOrDefault(n => All.Any(a => a.Field == n.Name.ValueOr("")));
            async Task<string> ValueAsync(string field) =>
                (await a11y.ResolveAsync((await FieldAsync(windows[field].Id))!.Identity, D())) is { IsKnown: true } live
                    ? (await a11y.ReadPropertiesAsync(live.Value!, [Property.Value], D()))[Property.Value].ValueOr("") ?? "" : "?";
            async Task<string> ValuesAsync() => string.Join(", ", await Task.WhenAll(All.Select(async a => $"{a.Field}=\"{await ValueAsync(a.Field)}\"")));

            var allowed = InputRouteCatalog.Allowed("headed");
            // On Wayland no one tells an application where its window is, so two windows with one title may stay
            // indistinguishable. Then a refusal that says so is right, and anything arriving anywhere is not.
            var refused = new HashSet<string>();
            bool MayRefuse(string field, RefusalCode? code) => !placed && field is "First" or "Second" && code == RefusalCode.AmbiguousTarget && refused.Add(field) | true;
            foreach (var (_, field) in All)
            {
                var sent = await input.SendAsync(new TextInput($"for {field}"), windows[field].Id, allowed, D());
                await Task.Delay(300);
                if (MayRefuse(field, sent.Refusal) && await ValueAsync(field) == "") continue;
                if (await ValueAsync(field) != $"for {field}") return $"windows: text for \"{field}\" ({sent.Effect} {sent.Refusal} {sent.Hint}) arrived as {await ValuesAsync()}";
            }
            foreach (var (_, field) in All)
                if (await ValueAsync(field) != (refused.Contains(field) ? "" : $"for {field}")) return $"windows: text went to another window too: {await ValuesAsync()}";
            Console.WriteLine($"  ok   windows: text reaches the window it names, not the largest{(refused.Count > 0 ? $" (refused as ambiguous: {string.Join(", ", refused)})" : "")}");

            // A window behind, and no leave to bring it forward: nothing is typed anywhere, and nothing is cleared.
            var quiet = new ComputerDesk(a11y, input, null, TimeSpan.FromSeconds(15), InputRouteCatalog.Allowed("headless"), capture);
            var front = (await a11y.ListWindowsAsync(D())).Windows.Where(w => w.Focused.IsTrue()).Select(w => w.Id).ToHashSet();
            var back = All.First(a => a.Title != "Untitled" && !front.Contains(windows[a.Field].Id));
            var (had, listed) = (await ValuesAsync(), (await quiet.ObserveAsync(new ObserveWindows())).Windows!.Where(w => w.Title == back.Title).ToList());
            if (listed.Count != 1) return $"windows: {listed.Count} windows titled {back.Title}";
            var typed = (await quiet.ActAsync(new ActRequest { Window = listed[0].Ref, Steps = [new ActType { Text = "lost", Mode = "replace", Find = new ActQuery { Name = back.Field } }] })).Steps[0];
            await Task.Delay(300);
            if (typed.Error is null || typed.Delivery != "not_delivered" || await ValuesAsync() != had) return $"windows: typing into {back.Title} behind another window: {typed.Effect} {typed.Error?.Code} {typed.Error?.Message}; {await ValuesAsync()}";
            Console.WriteLine($"  ok   windows: a window behind that may not come forward is not typed into ({typed.Error.Message})");

            foreach (var (title, field) in All)
            {
                if (!placed) break; // geometry checks need positions
                var bounds = (await a11y.ListWindowsAsync(D())).Windows.First(w => w.Id == windows[field].Id).Bounds;
                var shot = await capture.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, windows[field].Id), TimeSpan.Zero, D());
                if (!shot.Ok || shot.Image!.NativeBounds != bounds.Value) return $"windows: the capture of \"{title}\" ({field}) at {bounds} shows {shot.Image?.NativeBounds} {shot.Refusal} {shot.Detail}";
                var button = (await a11y.ReadTreeAsync(windows[field].Id, new TreeQuery(), D())).Nodes.First(n => n.Name.ValueOr("") == $"{field} button").Bounds.Value;
                var (u, v) = CaptureLedger.ToImage(shot.Image, button.X + button.Width / 2, button.Y + button.Height / 2);
                var click = await input.SendAsync(new ClickInput(new ScreenPoint(u, v, shot.Image.CaptureId)), windows[field].Id, allowed, D());
                await Task.Delay(400);
                if (!(await a11y.ReadTreeAsync(windows[field].Id, new TreeQuery(), D())).Nodes.Any(n => n.Name.ValueOr("") == $"{field} clicked"))
                    return $"windows: the click for \"{field}\" missed: {click.Effect} {click.Refusal} {click.Hint}";
            }
            if (placed) Console.WriteLine("  ok   windows: a capture shows the window it names, and a click on it lands there");
            return null;
        }
        finally
        {
            try { app.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
