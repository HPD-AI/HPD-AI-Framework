using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// An app that stops answering keeps its windows, under the ids they had and marked, and after the first silence costs little
/// time. When it answers again it is read as before. Null when it all holds.
/// </summary>
internal static class SilentCheck
{
    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, string python, string fixture)
    {
        using var app = Process.Start(new ProcessStartInfo(python, [fixture]))!;
        static Deadline D() => Deadline.After(TimeSpan.FromSeconds(15));
        async Task<List<WindowInfo>> OwnAsync() => (await a11y.ListWindowsAsync(D())).Windows.Where(w => w.ProcessId == app.Id).ToList();
        try
        {
            var before = new List<WindowInfo>();
            for (var i = 0; i < 40 && before.Count < 4; i++, await Task.Delay(250)) before = await OwnAsync();
            await Task.Delay(500);
            before = await OwnAsync();
            if (before.Count != 4 || before.Any(w => w.Silent)) return $"silent: {before.Count} windows before it, {before.Count(w => w.Silent)} of them silent";
            var notes = before.First(w => w.Title.ValueOr("") == "Notes").Id;

            await SignalAsync("STOP");
            await OwnAsync(); // this one finds out
            var clock = Stopwatch.StartNew();
            var during = await OwnAsync();
            var tree = await a11y.ReadTreeAsync(notes, new TreeQuery(), D());
            await a11y.FocusedAsync(D());
            var took = clock.ElapsedMilliseconds;
            if (!during.Select(w => w.Id).ToHashSet().SetEquals(before.Select(w => w.Id)) || during.Any(w => !w.Silent))
                return $"silent: while stopped, {string.Join(", ", during.Select(w => $"{w.Title} silent={w.Silent}"))}";
            if (tree.Nodes.Count > 0 || tree.IncompleteReason?.Contains("stopped answering") != true) return $"silent: the tree of a stopped app has {tree.Nodes.Count} nodes ({tree.IncompleteReason})";
            if (took > 2500) return $"silent: listing, reading and asking for the focus took {took} ms";

            await SignalAsync("CONT");
            await Task.Delay(1500);
            var after = await OwnAsync();
            if (!after.Select(w => w.Id).ToHashSet().SetEquals(before.Select(w => w.Id)) || after.Any(w => w.Silent)) return $"silent: afterwards {after.Count} windows, {after.Count(w => w.Silent)} silent";
            if (!(await a11y.ReadTreeAsync(notes, new TreeQuery(), D())).Nodes.Any(n => n.Name.ValueOr("") == "Body button")) return "silent: the window cannot be read afterwards";
            Console.WriteLine($"  ok   silent: a stopped app keeps its {during.Count} windows, marked ({took} ms to list, read and ask for the focus), and is read again when it goes on");
            return null;
        }
        finally { await SignalAsync("CONT"); app.Kill(); }

        async Task SignalAsync(string signal) { using var kill = Process.Start("kill", ["-" + signal, app.Id.ToString()]); await kill.WaitForExitAsync(); }
    }
}
