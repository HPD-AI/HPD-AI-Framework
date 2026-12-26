using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// How fast text may be sent: the same text into one app after another, through the backend and in groups of events with no
/// pause between them, with how long the sending took, when it was all there, and whether anything was lost or out of place.
/// A table; it fails only when what the backend sends does not arrive whole.
/// <code>--pace hpd-uia-fixture.exe chrome.exe [editors that save a file, by their path]</code>
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class PaceCheck
{
    /// <summary>Capitals, signs, characters no layout has together, and one of two UTF-16 units.</summary>
    private const string Line = "The Quick \u201cbrown\u201d fox \u2013 \u0142\u014d\u00df \u0416\u0438 \u4e2d\u6587 \ud83d\ude00 (12%) jumps\u2026 ";

    /// <summary>One app's field: how its text is read, whole, when it may be there.</summary>
    private sealed record Field(string Name, WindowId Window, string Text, Func<Task<string?>> ReadAsync, Func<Task> ClearAsync);

    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, IWindowSystem windows, ICaptureBackend capture, string fixture, string browser, string[] editors)
    {
        var place = Directory.CreateTempSubdirectory("hpd-pace-").FullName;
        var lost = new List<string>();
        var started = new List<Process>();
        try
        {
            await TimerAsync();
            Start(fixture, "--acts");
            await FieldsAsync("Acts fixture", "Notes", "Rich");
            Stop();

            var page = Path.Combine(place, "pace.html");
            await File.WriteAllTextAsync(page, "<title>Pace page</title><label>City <input></label><p><label>Story <textarea></textarea></label><p><div contenteditable role=textbox aria-label=Free>x</div>");
            Start(browser, $"--user-data-dir={Path.Combine(place, "profile")}", "--no-first-run", "--no-default-browser-check", "--force-renderer-accessibility", new Uri(page).AbsoluteUri);
            await FieldsAsync("Pace page", "City", "Story", "Free");
            Stop();

            var script = Path.Combine(place, "wpf.ps1");
            await File.WriteAllTextAsync(script, """
                Add-Type -AssemblyName PresentationFramework
                $w = New-Object Windows.Window -Property @{ Title = 'Pace WPF'; Width = 500; Height = 300 }
                $b = New-Object Windows.Controls.TextBox -Property @{ TextWrapping = 'Wrap'; AcceptsReturn = $true }
                [Windows.Automation.AutomationProperties]::SetName($b, 'Wpf')
                $w.Content = $b
                [void]$w.ShowDialog()
                """);
            Start("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", script);
            await FieldsAsync("Pace WPF", "Wpf");
            Stop();

            foreach (var editor in editors) await EditorAsync(editor);
            return lost.Count == 0 ? null : string.Join("; ", lost);
        }
        finally
        {
            Stop();
            try { Directory.Delete(place, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        void Start(string program, params string[] arguments) => started.Add(Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false })!);

        void Stop()
        {
            foreach (var process in started) using (process) SpeedRun.Stop(process);
            started.Clear();
        }

        // What the pause that is asked for comes to.
        async Task TimerAsync()
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 100; i++) await Task.Delay(4);
            Console.WriteLine($"100 pauses of 4 ms took {clock.ElapsedMilliseconds} ms");
        }

        async Task<AppCheck?> OpenAsync(string title)
        {
            var app = await AppCheck.OpenAsync("pace", a11y, input, windows, capture, title);
            if (app is null) return null;
            await Task.Delay(2500);
            Console.WriteLine($"{title}: {AppCheck.Show(await app.Act(new ActActivate()))}");
            return app;
        }

        // Fields that say what they hold.
        async Task FieldsAsync(string title, params string[] names)
        {
            if (await OpenAsync(title) is not { } app) { lost.Add($"{title} did not open"); return; }
            foreach (var name in names)
            {
                var focus = await app.Act(new ActClick { Find = new ActQuery { Name = name, Role = "textbox" } });
                if (await FindAsync(title, name) is not { } field) { Console.WriteLine($"  no field {name}: {AppCheck.Show(focus)}"); continue; }
                await PaceAsync(new Field($"{title}, {name}", field.Window, name is "City" ? Line[..^1] : Line, async () =>
                    await a11y.ResolveAsync(field, Soon()) is { IsKnown: true } live
                        ? (await a11y.ReadPropertiesAsync(live.Value!, [Property.Value], Soon()))[Property.Value].Value : null,
                    async () => { Press(0x41, control: true); Press(0x2e); await Task.Delay(150); }));
            }
        }

        async Task<ElementIdentity?> FindAsync(string title, string name)
        {
            foreach (var window in (await a11y.ListWindowsAsync(Soon())).Windows.Where(w => w.Title.Value?.Contains(title, StringComparison.Ordinal) == true))
                if ((await a11y.ReadTreeAsync(window.Id, new TreeQuery(), Soon())).Nodes.FirstOrDefault(n => n.Name.ValueOr("") == name && n.Role.Role == Role.TextBox) is { } node) return node.Identity;
            return null;
        }

        // An editor that says nothing of its text: it is saved, and the file is read. The keys that save it wait behind the text.
        async Task EditorAsync(string editor)
        {
            var file = Path.Combine(place, $"pace-{Path.GetFileNameWithoutExtension(editor)}.txt");
            await File.WriteAllTextAsync(file, "x");
            Start(editor, file);
            if (await OpenAsync(Path.GetFileNameWithoutExtension(file)) is not { } app) { lost.Add($"{editor} did not open"); return; }
            var window = (await a11y.ListWindowsAsync(Soon())).Windows.First(w => w.Title.Value?.Contains(Path.GetFileNameWithoutExtension(file), StringComparison.Ordinal) == true).Id;
            var outline = await app.OutlineAsync();
            Console.WriteLine(outline.Length > 900 ? outline[..900] : outline);
            Console.WriteLine($"  the window with the keyboard is a {FocusClass()}");
            await PaceAsync(new Field(Path.GetFileName(editor), window, Line, async () =>
            {
                Press(0x53, control: true);
                await Task.Delay(100);
                try { return await File.ReadAllTextAsync(file); } catch (IOException) { return null; }
            }, async () => { Press(0x41, control: true); Press(0x2e); Press(0x53, control: true); await Task.Delay(400); }));
            Stop();
        }

        async Task PaceAsync(Field field)
        {
            Console.WriteLine($"  {field.Name}");
            var text = string.Concat(Enumerable.Repeat(field.Text, 1 + 6000 / field.Text.Length)).TrimEnd();
            foreach (var (way, times, characters, send) in new (string, int, int, Func<string, Task>)[]
            {
                ("the backend", 1, 500, async t => { var sent = await input.SendAsync(new TextInput(t), field.Window, InputRouteCatalog.Allowed("headed"), Deadline.After(TimeSpan.FromSeconds(60))); if (sent.Refusal is not null) Console.WriteLine($"    {sent.Refusal} {sent.Hint}"); }),
                ("each event alone, no pause", 3, 1500, t => { foreach (var e in Events(t)) SendInput(1, [e], InputSize); return Task.CompletedTask; }),
                ("16 characters at once, no pause", 3, 1500, t => { foreach (var c in Events(t).Chunk(32)) SendInput((uint)c.Length, c, InputSize); return Task.CompletedTask; }),
                ("all at once", 3, 1500, t => { var all = Events(t).ToArray(); SendInput((uint)all.Length, all, InputSize); return Task.CompletedTask; }),
                ("each event alone, no pause", 1, 6000, t => { foreach (var e in Events(t)) SendInput(1, [e], InputSize); return Task.CompletedTask; }),
                ("16 characters at once, no pause", 1, 6000, t => { foreach (var c in Events(t).Chunk(32)) SendInput((uint)c.Length, c, InputSize); return Task.CompletedTask; }),
                ("all at once", 1, 6000, t => { var all = Events(t).ToArray(); SendInput((uint)all.Length, all, InputSize); return Task.CompletedTask; }),
            })
                for (var i = 0; i < times; i++)
                {
                    await field.ClearAsync();
                    var part = text[..Math.Min(characters, text.Length)];
                    if (char.IsHighSurrogate(part[^1])) part = part[..^1];
                    var clock = Stopwatch.StartNew();
                    await send(part);
                    var gone = clock.ElapsedMilliseconds;
                    string? held = null;
                    var (seen, changed) = ("", clock.ElapsedMilliseconds);
                    while (clock.ElapsedMilliseconds - changed < 2500 && clock.ElapsedMilliseconds < 60_000)
                    {
                        held = await field.ReadAsync();
                        if (Same(held, part)) break;
                        if (held is not null && held != seen) (seen, changed) = (held, clock.ElapsedMilliseconds);
                        await Task.Delay(20);
                    }
                    var whole = Same(held, part);
                    Console.WriteLine($"    {(whole ? "whole" : "LOST ")} {part.Length,5} units {way}: sent in {gone} ms, {(whole ? $"there after {clock.ElapsedMilliseconds} ms" : Difference(part, held ?? ""))}");
                    if (!whole && way == "the backend") lost.Add($"{field.Name}: {Difference(part, held ?? "")}");
                }
        }
    }

    private const int InputSize = 40;

    private static Deadline Soon() => Deadline.After(TimeSpan.FromSeconds(10));

    /// <summary>A page writes a space at the end of its text as one that does not break, and may end it with a line break.</summary>
    private static bool Same(string? held, string sent) => held?.Replace('\u00a0', ' ').TrimEnd('\r', '\n') == sent;

    private static string Difference(string sent, string held)
    {
        var at = 0;
        while (at < Math.Min(sent.Length, held.Length) && sent[at] == held[at]) at++;
        string Around(string t) => t[Math.Max(0, Math.Min(at, t.Length) - 10)..Math.Min(t.Length, at + 30)].ReplaceLineEndings("|");
        return $"{held.Length} units held, other from {at}: \"{Around(held)}\", not \"{Around(sent)}\"";
    }

    private static IEnumerable<Input> Events(string text)
    {
        foreach (var unit in text)
        {
            yield return new() { Type = 1, Scan = unit, Flags = 4 };
            yield return new() { Type = 1, Scan = unit, Flags = 4 | 2 };
        }
    }

    private static void Press(ushort key, bool control = false)
    {
        var events = new List<Input> { new() { Type = 1, Key = key }, new() { Type = 1, Key = key, Flags = 2 } };
        if (control) { events.Insert(0, new() { Type = 1, Key = 0x11 }); events.Add(new() { Type = 1, Key = 0x11, Flags = 2 }); }
        SendInput((uint)events.Count, [.. events], InputSize);
    }

    private static unsafe string FocusClass()
    {
        var info = new GuiThreadInfo { Size = (uint)sizeof(GuiThreadInfo) };
        if (GetGUIThreadInfo(0, &info) == 0) return "?";
        var name = stackalloc char[256];
        return new string(name, 0, GetClassNameW(info.Focus, name, 256));
    }

    /// <summary>INPUT with a KEYBDINPUT in it, as 64-bit Windows lays it out.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, [In] Input[] inputs, int size);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetGUIThreadInfo(uint thread, GuiThreadInfo* info);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetClassNameW(nint window, char* name, int size);
}
