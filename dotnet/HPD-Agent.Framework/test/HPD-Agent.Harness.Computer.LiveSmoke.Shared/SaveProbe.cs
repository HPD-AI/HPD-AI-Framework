using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// What a real editor shows and writes around a save: a change left alone, a save, a save with nothing to write, two files
/// of one name, and a file that had no name yet. It prints what it sees, and compares what Act said of each save with what
/// was written on the disk.
/// <code>--save-probe app [arguments, {} is the file]</code>
/// </summary>
internal static class SaveProbe
{
    private const string Name = "probe-notes.txt";

    /// <param name="facts">What else the system says about a process's windows, e.g. the document a window names.</param>
    /// <param name="idle">How long a change is left unsaved.</param>
    /// <returns>How many saves Act reported otherwise than the disk has them.</returns>
    public static async Task<int> RunAsync(IAccessibilityBackend a11y, IInputBackend? input, IWindowSystem? windows, ICaptureBackend? capture, string[] command, IDocumentFiles documents, Func<int, string>? facts = null, int idle = 40)
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var root = Path.Combine(home, "hpd-save-probe-" + Guid.NewGuid().ToString("N")[..6]);
        string[] files = [Path.Combine(root, "a", Name), Path.Combine(root, "b", Name)];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "first line\nsecond line\n");
        }
        Console.WriteLine($"== {string.Join(' ', command)}");
        var clock = Stopwatch.StartNew();
        using var watch = new Watch(home, root);
        Console.WriteLine($"  (watching the home directory took {clock.ElapsedMilliseconds} ms to start)");
        var desk = new ComputerDesk(a11y, input, windows, TimeSpan.FromSeconds(10), InputRouteCatalog.Allowed("headed"), capture, documents);
        int wrong = 0, proven = 0;
        var before = (await WindowsAsync()).Select(w => w.Ref).ToHashSet();
        var started = new List<Process>();
        var letters = new List<string>();
        try
        {
            Start(files[0]);
            if (await WaitAsync(1) is not [var first, ..]) { Console.WriteLine("  FAIL no window appeared: nothing was checked"); return 1; }
            await Task.Delay(4000);
            await ShowAsync("opened");
            // Started from here an app is not always brought to the front, and keys go only to a window that has the keyboard.
            await StepAsync("brought to the front", 1000, new ActActivate());
            await PutAwayAsync();
            await StepAsync("a change", 3000, new ActKeys { Keys = "primary+end" }, new ActType { Text = "x" });
            await SaveAsync("saved");
            await SaveAsync("saved again, nothing new");
            await StepAsync($"a change left alone for {idle} s", idle * 1000, new ActType { Text = "y" });
            await SaveAsync("saved");
            Start(files[1]);
            await Task.Delay(6000);
            await ShowAsync("a second file of the same name");
            await PutAwayAsync();
            await StepAsync("a change in it", 1500, new ActKeys { Keys = "primary+end" }, new ActType { Text = "z" });
            await SaveAsync("saved");
            await StepAsync("a new document", 2500, new ActKeys { Keys = "primary+n" });
            await StepAsync("text in it", 1500, new ActType { Text = "hello" });
            await StepAsync("saved without a name", 3000, new ActKeys { Keys = "primary+s" });
            await StepAsync("a name typed", 1000, new ActKeys { Keys = "primary+a" }, new ActType { Text = "probe-letter" });
            await StepAsync("the dialog answered", 4000, new ActKeys { Keys = "enter" });
            foreach (var file in files)
                Console.WriteLine($"  {Path.GetRelativePath(root, file)}: {(await ReadAsync(file)).ReplaceLineEndings("|")}");
            if (proven == 0) { wrong++; Console.WriteLine("  FAIL no save reached the disk: nothing was checked"); }
        }
        finally
        {
            foreach (var id in (await WindowsAsync()).Where(w => !before.Contains(w.Ref)).Select(w => w.ProcessId).Distinct())
                try { using var p = Process.GetProcessById(id); p.Kill(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            foreach (var p in started) { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } p.Dispose(); }
            await Task.Delay(1000);
            foreach (var left in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) Console.WriteLine($"  left: {Path.GetRelativePath(root, left)}");
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            foreach (var letter in letters.Distinct().Where(f => !f.StartsWith(root, StringComparison.Ordinal))) File.Delete(letter);
        }
        return wrong;

        void Start(string file)
        {
            var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, WorkingDirectory = root };
            foreach (var a in command[1..]) start.ArgumentList.Add(a.Replace("{}", file));
            started.Add(Process.Start(start)!);
        }

        async Task<IReadOnlyList<WindowView>> WindowsAsync() => (await desk.ObserveAsync(new ObserveWindows())).Windows ?? [];

        async Task<IReadOnlyList<WindowView>> MineAsync() => [.. (await WindowsAsync()).Where(w => !before.Contains(w.Ref))];

        async Task<IReadOnlyList<WindowView>> WaitAsync(int count)
        {
            for (var i = 0; i < 180; i++, await Task.Delay(500))
                if (await MineAsync() is var m && m.Count(w => w.Title?.Contains("probe-notes", StringComparison.Ordinal) == true) >= count) return m;
            var seen = await desk.ObserveAsync(new ObserveWindows());
            Console.WriteLine($"  windows: {string.Join(" | ", (seen.Windows ?? []).Select(w => $"{(before.Contains(w.Ref) ? "(old) " : "")}\"{w.Title}\" of {w.ProcessId}"))}; not read: {string.Join(" | ", seen.Issues ?? [])}");
            Console.WriteLine($"  the program: {string.Join(", ", started.Select(p => p.HasExited ? $"{p.Id} ended with {p.ExitCode}" : $"{p.Id} runs"))}");
            return [];
        }

        // The window an agent would go on in: the one with the focus, else the one that opened last.
        async Task<WindowView?> CurrentAsync() => await MineAsync() is var m ? m.FirstOrDefault(w => w.Focused == true) ?? m.MaxBy(w => int.Parse(w.Ref.AsSpan(1))) : null;

        // A start greets with a window or a tip, which has the keyboard.
        async Task PutAwayAsync()
        {
            for (var i = 0; i < 4 && await CurrentAsync() is { } w && w.Title?.Contains("probe-notes", StringComparison.Ordinal) != true; i++)
                await StepAsync($"\"{w.Title}\" put away", 1500, new ActKeys { Keys = "escape" });
        }

        // A save, and the answer to what the app asks about it (LibreOffice: whether to keep a text file's format).
        async Task SaveAsync(string what)
        {
            if (!await StepAsync(what, 2500, new ActKeys { Keys = "primary+s" }) || await CurrentAsync() is not { } question) return;
            // Answered by its button: Enter goes to what has the keyboard, which can be a "do not show again" checkbox.
            var buttons = (await desk.ObserveAsync(new ObserveFind(question.Ref, Role: "button"))).Matches ?? [];
            var keep = buttons.FirstOrDefault(b => b.Name is { } n && Regex.IsMatch(n, "^Keep|Text Format", RegexOptions.IgnoreCase));
            await StepAsync("its question answered", 2500, keep is null ? new ActKeys { Keys = "enter" } : new ActPress { Target = keep.Ref });
            if (question.Title?.Contains("probe-notes", StringComparison.Ordinal) == true || (await MineAsync()).All(w => w.Ref != question.Ref)) return;
            wrong++;
            Console.WriteLine($"  FAIL the question was not answered, which shows:\n{(await desk.ObserveAsync(new ObserveTree(question.Ref))).Tree?.Outline}");
        }

        // Whether the app asked something about a save.
        async Task<bool> StepAsync(string what, int wait, params ActStep[] steps)
        {
            watch.Take();
            var start = DateTime.UtcNow;
            var time = Stopwatch.StartNew();
            watch.Restart();
            var r = await desk.ActAsync(new ActRequest { Window = (await CurrentAsync())?.Ref, Steps = steps });
            var acted = time.ElapsedMilliseconds;
            await Task.Delay(wait);
            var written = watch.Files().Where(f => Path.GetFileName(f).StartsWith("probe-", StringComparison.Ordinal) && !f.Contains(".sb-", StringComparison.Ordinal) && File.Exists(f) && File.GetLastWriteTimeUtc(f) >= start.AddMilliseconds(-20)).Distinct().ToList();
            var last = r.Steps.LastOrDefault();
            await ShowAsync($"{what} (in {last?.Window}, {acted} ms, {(r.Ok ? "ok " : "")}{AppCheck.Show(r)})");
            var asked = last?.Warning?.Contains("asks something", StringComparison.Ordinal) == true;
            if (steps[^1] is not (ActKeys { Keys: "primary+s" or "enter" } or ActPress)) return asked;
            var said = last?.Evidence?.FirstOrDefault(e => e.Kind == "file_written")?.Detail;
            var right = said is null ? written.Count == 0 : written.Any(f => said.StartsWith(f + " was written", StringComparison.Ordinal));
            if (!right) wrong++;
            Console.WriteLine($"  {(right ? "ok  " : "FAIL")} Act: {last?.Effect} {said ?? last?.Warning ?? last?.Error?.Message ?? "(nothing)"}; on the disk: {(written.Count == 0 ? "nothing written" : string.Join(", ", written))}");
            if (right && said is not null) proven++;
            letters.AddRange(written.Where(f => Path.GetFileName(f).StartsWith("probe-letter", StringComparison.Ordinal)));
            return asked;
        }

        async Task ShowAsync(string what)
        {
            Console.WriteLine($"  -- {what}");
            var mine = await MineAsync();
            foreach (var w in mine)
            {
                Console.WriteLine($"     {w.Ref}{(w.Focused == true ? " [focused]" : "")} \"{w.Title}\"");
                var outline = (await desk.ObserveAsync(new ObserveTree(w.Ref))).Tree?.Outline ?? "";
                foreach (var line in outline.Split('\n').Where(l => Regex.IsMatch(l, "save|modif|edited|unsaved|•", RegexOptions.IgnoreCase)).Take(8)) Console.WriteLine($"        {line.Trim()[..Math.Min(line.Trim().Length, 140)]}");
            }
            if (facts is not null) foreach (var id in mine.Select(w => w.ProcessId).Distinct()) Console.WriteLine($"     {facts(id)}");
            foreach (var line in watch.Take()) Console.WriteLine($"     {line}");
        }
    }

    /// <summary>Writes under a directory: each one of the documents or with the probe's names, and how many there were besides.</summary>
    private sealed class Watch : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly ConcurrentQueue<(long At, string Kind, string Path)> _seen = new();
        private readonly string _home, _documents;
        private Stopwatch _clock = Stopwatch.StartNew();

        public Watch(string home, string documents)
        {
            (_home, _documents) = (home, documents);
            _watcher = new FileSystemWatcher(home) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime };
            void Add(string kind, string path) => _seen.Enqueue((_clock.ElapsedMilliseconds, kind, path));
            _watcher.Created += (_, e) => Add("created", e.FullPath);
            _watcher.Changed += (_, e) => Add("changed", e.FullPath);
            _watcher.Deleted += (_, e) => Add("deleted", e.FullPath);
            _watcher.Renamed += (_, e) => Add($"renamed from {Path.GetFileName(e.OldFullPath)}", e.FullPath);
            _watcher.Error += (_, e) => Add($"lost events: {e.GetException().Message}", documents);
            _watcher.EnableRaisingEvents = true;
        }

        /// <summary>Every file an event named since <see cref="Take"/>.</summary>
        public IReadOnlyList<string> Files() => [.. _seen.Select(e => e.Path).Distinct()];

        public void Restart() => _clock = Stopwatch.StartNew();

        public IReadOnlyList<string> Take()
        {
            var all = new List<(long At, string Kind, string Path)>();
            while (_seen.TryDequeue(out var e)) all.Add(e);
            bool Ours(string path) => path.StartsWith(_documents, StringComparison.Ordinal) || path.Contains("probe-letter", StringComparison.Ordinal) || path.Contains("probe-notes", StringComparison.Ordinal);
            var lines = all.Where(e => Ours(e.Path)).GroupBy(e => e.Path).Select(g => $"file {Path.GetRelativePath(_home, g.Key)}: {string.Join(", ", g.Take(6).Select(e => $"{e.Kind} at {e.At}"))}{(g.Count() > 6 ? $", +{g.Count() - 6}" : "")}").ToList();
            var others = all.Where(e => !Ours(e.Path)).ToList();
            if (others.Count > 0) lines.Add($"({others.Count} events in {others.Select(e => e.Path).Distinct().Count()} other files, e.g. {string.Join(", ", others.Select(e => Path.GetRelativePath(_home, e.Path)).Distinct().Take(4))})");
            return lines;
        }

        public void Dispose() => _watcher.Dispose();
    }

    /// <summary>A file an editor may still hold open.</summary>
    private static async Task<string> ReadAsync(string path)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return await reader.ReadToEndAsync();
        }
        catch (IOException e) { return $"(not readable: {e.Message})"; }
    }
}
