using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// Census mode (TreeDistillation.Proposal.md section 6): starts a real app in the accessible session, waits for its window
/// to settle, walks it whole and saves the walk as a tree capture for replay tests. Prints the size the model would see
/// today, so a change to the presentation can be measured against the same trees.
///   hpd-computer-linux-smoke --census &lt;app&gt; &lt;toolkit&gt; &lt;out-dir&gt; -- &lt;command...&gt;
/// </summary>
internal static class Census
{
    public const int WalkMaxNodes = 20_000;

    public static async Task<int> RunAsync(string app, string toolkit, string outDir, IReadOnlyList<string> command, bool openbox)
    {
        using var wm = openbox ? Process.Start(new ProcessStartInfo("openbox", ["--sm-disable"]) { UseShellExecute = false }) : null;
        if (wm is not null) await Task.Delay(1500);
        await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
        var before = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)))).Windows.Select(w => w.Id).ToHashSet();
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in command.Skip(1)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            WindowInfo? window = null;
            var waited = Stopwatch.StartNew();
            while (window is null && waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(500);
                window = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)))).Windows.FirstOrDefault(w => !before.Contains(w.Id));
            }
            if (window is null) { Console.WriteLine($"CENSUS FAILED: {app} showed no window within 60 s"); return 1; }

            // Settled: two walks a few seconds apart with the same node count (apps fill their trees in after showing).
            ObservedTree tree;
            var last = -1;
            var timer = Stopwatch.StartNew();
            while (true)
            {
                await Task.Delay(2500);
                timer.Restart();
                tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxNodes: WalkMaxNodes, MaxDepth: 80, Properties: new HashSet<Property> { Property.Value }),
                    Deadline.After(TimeSpan.FromSeconds(120)));
                timer.Stop();
                if (tree.Nodes.Count == last || waited.Elapsed > TimeSpan.FromSeconds(90)) break;
                last = tree.Nodes.Count;
            }
            Directory.CreateDirectory(outDir);
            var header = new TreeCapture.Header(app, toolkit, AccessibilityPlatform.Atspi, window.Title.ValueOr(null), "linux census, Xvfb" + (openbox ? " + openbox" : ""), timer.ElapsedMilliseconds);
            var path = Path.Combine(outDir, TreeCapture.FileName(header));
            await TreeCapture.SaveAsync(path, header, tree);

            // What the model is shown of it today: the default tree read, through the same code as Observe.
            var state = new ObserveState();
            var replay = new CaptureBackend(tree);
            await ComputerObserver.RunAsync(replay, state, new ObserveWindows(), new ObserveOptions(TimeSpan.FromSeconds(30)), default);
            var view = await ComputerObserver.RunAsync(replay, state, new ObserveTree(state.Refs.Window(tree.Window)), new ObserveOptions(TimeSpan.FromSeconds(30)), default);
            Console.WriteLine($"census {app} ({toolkit}): {tree.Nodes.Count} nodes, depth {tree.Nodes.Max(n => n.Depth)}, complete {tree.Complete} {tree.IncompleteReason}, " +
                $"walk {timer.ElapsedMilliseconds} ms; default tree read: {view.Tree?.Shown} lines, {view.Tree?.Outline.Length} chars, {view.Tree?.Folded} folded, {view.Tree?.Omitted} omitted -> {path}");
            return 0;
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { wm?.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
