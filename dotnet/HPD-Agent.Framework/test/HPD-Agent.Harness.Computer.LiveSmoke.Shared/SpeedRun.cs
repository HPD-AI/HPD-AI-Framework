using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// Times what the harness does with an app and prints it as a table. Slow is never a failure: runners differ too much. One
/// run warms up, up to seven are counted, and a row, a run and the whole table each have a limit.
/// </summary>
internal sealed class SpeedRun(TimeSpan limit)
{
    private const int Repeats = 7;
    private static readonly TimeSpan PerRow = TimeSpan.FromSeconds(4), PerRun = TimeSpan.FromSeconds(20);
    private readonly Stopwatch _whole = Stopwatch.StartNew();

    public static Deadline Soon => Deadline.After(PerRun);

    public static void Head(string app) =>
        Console.WriteLine($"\n{app}\n{"",-58}{"runs",5}{"min",9}{"median",9}{"max",9}{"cpu",8}{"KB",9}  (ms; our own cpu and allocations per run)");

    /// <summary>One row. <paramref name="run"/> says what it did: how many elements, how many calls.</summary>
    public async Task RowAsync(string what, Func<Task<string>> run)
    {
        if (_whole.Elapsed > limit) { Console.WriteLine($"  {what,-56}skipped: no time left"); return; }
        try
        {
            var said = await run().WaitAsync(PerRun);
            var times = new List<double>();
            var cpu = System.Environment.CpuUsage.TotalTime;
            var bytes = GC.GetTotalAllocatedBytes();
            for (var row = Stopwatch.StartNew(); times.Count < Repeats && (times.Count == 0 || row.Elapsed < PerRow);)
            {
                var one = Stopwatch.GetTimestamp();
                said = await run().WaitAsync(PerRun);
                times.Add(Stopwatch.GetElapsedTime(one).TotalMilliseconds);
            }
            var (n, spent, made) = (times.Count, (System.Environment.CpuUsage.TotalTime - cpu).TotalMilliseconds, GC.GetTotalAllocatedBytes() - bytes);
            times.Sort();
            Console.WriteLine($"  {what,-56}{n,5}{times[0],9:F1}{times[n / 2],9:F1}{times[^1],9:F1}{spent / n,8:F1}{made / 1024.0 / n,9:F0}  {said}");
        }
        catch (Exception e) // of the app or the system: told, never a failure
        {
            Console.WriteLine($"  {what,-56}no result: {e.Message}");
        }
    }

    public Task RowAsync(string what, Func<string> run) => RowAsync(what, () => Task.Run(run));

    /// <summary>What an agent waits for in any app: the windows, a tree, a search, one element, a key press. Returns the tree.</summary>
    public async Task<ObservedTree> AppAsync(string app, IAccessibilityBackend a11y, IInputBackend input, WindowInfo window, Key key)
    {
        Head(app);
        await RowAsync("list the windows", async () => $"{(await a11y.ListWindowsAsync(Soon)).Windows.Count} windows");
        var tree = new ObservedTree(window.Id, [], false, "not read");
        await RowAsync("read the tree", async () =>
        {
            tree = await a11y.ReadTreeAsync(window.Id, new TreeQuery(), Soon);
            return $"{tree.Nodes.Count} elements {tree.IncompleteReason}";
        });
        await RowAsync("find the buttons", async () =>
        {
            var found = await a11y.FindAsync(window.Id, new ElementSearch(Roles: new HashSet<Role> { Role.Button }), Soon);
            return $"{found.Matches.Count} of {found.Total} ({found.Route})";
        });
        if (tree.Nodes.Where(n => n.Role.Role == Role.Button).MaxBy(n => n.Depth) is { } button)
        {
            LiveElement? live = null;
            await RowAsync("resolve the deepest button", async () =>
            {
                var found = await a11y.ResolveAsync(button.Identity, Soon);
                live = found.Value;
                return found.IsKnown ? "" : found.ToString();
            });
            if (live is not null) await RowAsync("read its name again", async () => (await a11y.ReadPropertiesAsync(live, [Property.Name], Soon))[Property.Name].ToString());
        }
        if (a11y is IAccessibilityEvents events)
            foreach (var of in new WindowId?[] { null, window.Id })
                await KeyAsync(events, input, window.Id, key, of);
        return tree;
    }

    /// <summary>A key, and what is heard of it by a listener on every app and by one on the window alone: how soon, and whether it goes quiet.</summary>
    private async Task KeyAsync(IAccessibilityEvents events, IInputBackend input, WindowId window, Key key, WindowId? listenTo)
    {
        await using var heard = await events.SubscribeAsync(listenTo, new HashSet<EventKind>(EventInfo.All), Soon);
        await RowAsync($"press {key}, listening to {(listenTo is null ? "every app" : "the window")}", async () =>
        {
            heard.Feed.Drain(out _);
            var at = DateTimeOffset.UtcNow;
            var sent = await input.SendAsync(new KeyChordInput([], key), window, InputRouteCatalog.Allowed("headed"), Soon);
            var gone = DateTimeOffset.UtcNow;
            // As a step waits: for a first change, then for quiet.
            var end = await heard.Feed.SettleAsync(at, Deadline.After(TimeSpan.FromMilliseconds(150)), TimeSpan.FromMilliseconds(100));
            if (end == SettleResult.StillChanging) end = await heard.Feed.SettleAsync(at, Deadline.After(TimeSpan.FromMilliseconds(600)), TimeSpan.FromMilliseconds(100));
            var signals = heard.Feed.Drain(out _).Where(s => s.At >= at).ToList();
            return $"sent in {(gone - at).TotalMilliseconds:F0} ({sent.Delivery}), {(signals.Count == 0 ? "nothing heard" : $"first {signals[0].Native} after {(signals[0].At - at).TotalMilliseconds:F0}, {signals.Count} in all")}, {end}";
        });
    }

    /// <summary>A page of 150 rows with a link and a button in each, in a browser with a profile of its own.</summary>
    public static Process StartBrowser(string browser, string place)
    {
        var page = Path.Combine(place, "orders.html");
        var rows = string.Concat(Enumerable.Range(0, 150).Select(i => $"<tr><td><a href=\"#{i}\">Order {i}</a></td><td>{i * 3} EUR</td><td><button>Edit {i}</button></td></tr>"));
        File.WriteAllText(page, $"<title>Speed orders</title><h1>Orders</h1><form><label>Search <input name=q></label><label><input type=checkbox> Paid only</label><select><option>Any<option>Open</select></form><table>{rows}</table>");
        return Process.Start(new ProcessStartInfo(browser, [$"--user-data-dir={Path.Combine(place, "profile")}", "--no-first-run", "--no-default-browser-check",
            "--password-store=basic", "--use-mock-keychain", "--force-renderer-accessibility", new Uri(page).AbsoluteUri]))!;
    }

    public static async Task<WindowInfo?> WindowAsync(IAccessibilityBackend a11y, string title)
    {
        for (var until = Deadline.After(TimeSpan.FromSeconds(30)); !until.Expired; await Task.Delay(250))
            if ((await a11y.ListWindowsAsync(Soon)).Windows.FirstOrDefault(w => w.Title.Value?.Contains(title, StringComparison.Ordinal) == true) is { } window)
            {
                await Task.Delay(2500); // what it opens with is built
                return window;
            }
        Console.WriteLine($"  (no window \"{title}\" appeared)");
        return null;
    }

    public static void Stop(Process process)
    {
        try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } catch (InvalidOperationException) { }
    }
}
