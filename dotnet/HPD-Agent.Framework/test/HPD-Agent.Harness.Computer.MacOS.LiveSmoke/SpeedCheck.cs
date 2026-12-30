using System.Diagnostics;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.MacOS;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// What the AX calls cost, and whether a batch says what the same reads say one at a time: that is the one thing that fails.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class SpeedCheck
{
    private const int MostElements = 300;

    public static async Task<string?> RunAsync(AxBackend a11y, IInputBackend input, string fixture, string browser)
    {
        var place = Directory.CreateTempSubdirectory("hpd-speed-").FullName;
        var run = new SpeedRun(TimeSpan.FromSeconds(100));
        var differences = new List<string>();
        using var app = Process.Start(new ProcessStartInfo(fixture))!;
        Process? web = null;
        try
        {
            web = SpeedRun.StartBrowser(browser, place);
            var small = await SpeedRun.WindowAsync(a11y, FixtureSpec.WindowTitle);
            if (small is not null) await AppAsync(run, a11y, input, "The fixture", small, Key.Tab, differences);
            if (await SpeedRun.WindowAsync(a11y, "Speed orders") is { } page) await AppAsync(run, a11y, input, "150 rows in a browser", page, Key.Down, differences);

            SpeedRun.Head("Every app");
            await run.RowAsync("windows, one app after another", async () =>
            {
                var pids = AxBackend.WindowOwners();
                var n = 0;
                foreach (var pid in pids) n += (await AxBackend.WindowsOfAsync(pid, SpeedRun.Soon, default)).Windows.Count;
                return $"{n} windows of {pids.Count} apps";
            });
            await run.RowAsync("windows, several apps at once", async () => $"{(await a11y.ListWindowsAsync(SpeedRun.Soon)).Windows.Count} windows");
            if (small is not null) await HungAsync(a11y, app, small);
            return small is null ? "the fixture did not appear" : differences.Count == 0 ? null : $"a batch and single reads disagree: {string.Join("; ", differences.Take(10))}";
        }
        finally
        {
            SpeedRun.Stop(app);
            if (web is not null) using (web) SpeedRun.Stop(web);
            try { Directory.Delete(place, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task AppAsync(SpeedRun run, AxBackend a11y, IInputBackend input, string name, WindowInfo window, Key key, List<string> differences)
    {
        var tree = await run.AppAsync(name, a11y, input, window, key);
        var elements = tree.Nodes.Take(MostElements).Select(n => AxElements.Find(n.Identity.NativeId)).OfType<CFRef>().ToList();
        var names = AxNodeFacts.NamesAndChildren.All;
        Task Each(string what, int calls, Action<nint> read) => run.RowAsync(what, () =>
        {
            foreach (var e in elements) read(e.Ptr);
            return $"{elements.Count} elements, {elements.Count * calls} calls";
        });
        await Each($"{names.Length} attributes, one at a time", names.Length, e => { foreach (var n in names) AxCall.Copy(e, n).Value?.Dispose(); });
        await Each($"{names.Length} attributes in a batch", 1, e => AxNodeFacts.Ask(e, AxNodeFacts.NamesAndChildren));
        await Each("the names of the actions", 1, e => Actions(e));
        await Each($"{AxNodeFacts.SettableChecks.Length} settable checks", AxNodeFacts.SettableChecks.Length, e => { foreach (var n in AxNodeFacts.SettableChecks) AxCall.Settable(e, n); });
        await run.RowAsync("all of an element, as the walk reads it", () =>
        {
            foreach (var e in elements) AxNodeFacts.ReadWithChildren(e, null);
            return $"{elements.Count} elements";
        });

        var answers = new int[4];
        foreach (var e in elements)
        {
            Count(e.Ptr, answers);
            differences.AddRange(Differences(e.Ptr));
        }
        Console.WriteLine($"  a batch answered {answers[0]} values, {answers[1]} errors, {answers[2]} empty places (read again alone); {answers[3]} elements refused it");
        foreach (var d in differences.Take(10)) Console.WriteLine($"  FAIL {d}");
        foreach (var e in elements) e.Dispose();
    }

    private static unsafe void Actions(nint element)
    {
        nint names;
        if (AX.AXUIElementCopyActionNames(element, &names) == AXError.Success) CF.CFRelease(names);
    }

    private static unsafe void Count(nint element, int[] answers)
    {
        nint values = 0;
        var e = AX.AXUIElementCopyMultipleAttributeValues(element, AxNodeFacts.NamesAndChildren.Array, 0, &values);
        using var owned = CFRef.Own(values);
        if (e != AXError.Success || values == 0) { answers[3]++; return; }
        for (nint i = 0; i < CF.CFArrayGetCount(values); i++)
            answers[CF.CFArrayGetValueAtIndex(values, i) is var v && v == CF.Null ? 2 : AxCall.ErrorIn(v) is null ? 0 : 1]++;
    }

    /// <summary>Attributes a batch and a single read answer differently, kind and reason included, three times in a row: an app changes in between.</summary>
    private static List<string> Differences(nint element)
    {
        var found = new List<string>();
        for (var tries = 0; tries < 3; tries++)
        {
            found.Clear();
            var (batch, bounds, children) = AxNodeFacts.Ask(element, AxNodeFacts.NamesAndChildren);
            void Same(string name, string together, string alone) { if (together != alone) found.Add($"{name}: {together} in the batch, {alone} alone"); }
            foreach (var (name, value) in batch) Same(name, value.ToString(), AxCall.CopyText(element, name).ToString());
            var (at, size) = (AxCall.Point(element, "AXPosition"), AxCall.Size(element, "AXSize"));
            if (at.IsKnown && size.IsKnown && size.Value is { Width: > 0, Height: > 0 }) Same("the frame", bounds.ToString(), Evidence<Rect>.Known(new Rect(at.Value.X, at.Value.Y, size.Value.Width, size.Value.Height)).ToString());
            else if (bounds.IsKnown) found.Add($"the frame: {bounds} in the batch, {at} and {size} alone");
            Same("AXChildren", children.Map(c => c.Count).ToString(), AxNodeFacts.Children(element).Map(c => c.Count).ToString());
            if (found.Count == 0) break;
        }
        return found;
    }

    /// <summary>How long a child of an app that does not answer holds a read: with the timeout on the app's reference, and on the whole process.</summary>
    private static async Task HungAsync(AxBackend a11y, Process app, WindowInfo window)
    {
        var tree = await a11y.ReadTreeAsync(window.Id, new TreeQuery(MaxNodes: 3), SpeedRun.Soon);
        if (tree.Nodes.Count < 2 || AxElements.Find(tree.Nodes[1].Identity.NativeId) is not { } child) return;
        using var root = AxBackend.App(app.Id);
        void Signal(string name) { using var kill = Process.Start("/bin/kill", [name, app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]); kill.WaitForExit(); }
        Signal("-STOP");
        try
        {
            foreach (var everywhere in new[] { false, true })
            {
                AX.AXUIElementSetMessagingTimeout(AxCall.SystemWide, everywhere ? 1f : 0f); // 0: the system's own
                AX.AXUIElementSetMessagingTimeout(root.Ptr, 1f);
                var clock = Stopwatch.StartNew();
                var read = AxCall.CopyText(child.Ptr, "AXRole");
                Console.WriteLine($"  an app that hangs, 1 s set on {(everywhere ? "the whole process" : "the app alone")}: a child's read ends after {clock.ElapsedMilliseconds} ms, {read}");
            }
        }
        finally
        {
            Signal("-CONT");
            AX.AXUIElementSetMessagingTimeout(AxCall.SystemWide, AxCall.MessagingTimeoutSeconds);
            child.Dispose();
        }
    }
}
