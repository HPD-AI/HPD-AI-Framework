using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// Census mode, the same on every OS (TreeDistillation.Proposal.md section 6): starts a real app, waits for a new window
/// to settle, walks it whole, saves the walk as a tree capture for the replay tests, and prints what a default read
/// shows. Each OS's smoke supplies its accessibility backend.
/// </summary>
internal static class CensusRun
{
    public const int WalkMaxNodes = 20_000;

    public static async Task<int> RunAsync(IAccessibilityBackend backend, string source, string app, string toolkit, string outDir, IReadOnlyList<string> command)
    {
        var before = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)))).Windows.Select(w => w.Id).ToHashSet();
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in command.Skip(1)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            // A new window (apps that hand off to a running instance, such as open -a or explorer, show one too).
            WindowInfo? window = null;
            var waited = Stopwatch.StartNew();
            while (window is null && waited.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(500);
                window = (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)))).Windows
                    .FirstOrDefault(w => !before.Contains(w.Id) && w.Title.IsKnown && !string.IsNullOrEmpty(w.Title.Value));
            }
            if (window is null)
            {
                Console.WriteLine($"CENSUS FAILED: {app} showed no window within 90 s; windows seen:");
                foreach (var w in (await backend.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(10)))).Windows)
                    Console.WriteLine($"  {(before.Contains(w.Id) ? "before" : "new   ")} pid {w.ProcessId} {w.Title}");
                return 1;
            }

            // Settled: two walks a few seconds apart with the same node count (apps fill their trees in after showing).
            ObservedTree tree;
            var last = -1;
            var timer = Stopwatch.StartNew();
            while (true)
            {
                await Task.Delay(3000);
                timer.Restart();
                tree = await backend.ReadTreeAsync(window.Id, new TreeQuery(MaxNodes: WalkMaxNodes, MaxDepth: 80, Properties: new HashSet<Property> { Property.Value }, NativeFacts: true),
                    Deadline.After(TimeSpan.FromSeconds(180)));
                timer.Stop();
                if (tree.Nodes.Count == last || waited.Elapsed > TimeSpan.FromSeconds(150)) break;
                last = tree.Nodes.Count;
            }
            Directory.CreateDirectory(outDir);
            var header = new TreeCapture.Header(app, toolkit, backend.Platform, window.Title.ValueOr(null), source, timer.ElapsedMilliseconds);
            var path = Path.Combine(outDir, TreeCapture.FileName(header));
            await TreeCapture.SaveAsync(path, header, tree);

            // What the model is shown of it: the default tree read, replayed from the capture through Observe.
            var desk = new ComputerDesk(new CaptureBackend(tree, backend.Platform));
            var listed = await desk.ObserveAsync(new ObserveWindows());
            var view = (await desk.ObserveAsync(new ObserveTree(listed.Windows![0].Ref))).Tree;
            Console.WriteLine($"census {app} ({toolkit}): {tree.Nodes.Count} nodes, depth {(tree.Nodes.Count == 0 ? 0 : tree.Nodes.Max(n => n.Depth))}, complete {tree.Complete} {tree.IncompleteReason}, " +
                $"walk {timer.ElapsedMilliseconds} ms; default read: {view?.Shown} lines, {view?.Outline.Length} chars, {view?.Folded} folded, {view?.Omitted} omitted -> {path}");
            return 0;
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
