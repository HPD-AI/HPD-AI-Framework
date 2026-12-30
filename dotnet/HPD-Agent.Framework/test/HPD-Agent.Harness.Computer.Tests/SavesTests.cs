using System.Text.Json;
using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>A save proven by the file the title names (physical-vocabulary.yaml act.saves): the file finder, and Act's report.</summary>
public sealed class SavesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-saves-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly Deadline Soon = Deadline.After(TimeSpan.FromMinutes(1));

    private string Write(string path, TimeSpan? ago = null)
    {
        var full = Path.GetFullPath(Path.Combine(_root, path)); // with the system's own separators
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "x");
        if (ago is { } a) File.SetLastWriteTimeUtc(full, DateTime.UtcNow - a);
        return full;
    }

    private DocumentFiles Files(params string[] opened) => new(Scope, () => new([_root], new HashSet<string> { Path.Combine(_root, "readonly") }), _ => opened);

    private DocumentScope Scope => new([_root]);

    private static async Task<string[]> Found(DocumentFiles files, string title, double seconds = 5) =>
        [.. (await files.WrittenAsync(1, [title], TimeSpan.FromSeconds(seconds), Soon)).Files.Select(f => f.Path)];

    [Theory]
    [InlineData("budget.fods — LibreOffice Calc", "budget.fods")]
    [InlineData("*/home/me/work/server.conf - Mousepad", "server.conf")]
    [InlineData("notes.txt (~/work) - Text Editor", "notes.txt")]
    [InlineData("probe-notes.txt *", "probe-notes.txt")]
    [InlineData("● my long name.md - work", "my long name.md")]
    [InlineData("C:\\work\\a.txt - Editor", "a.txt")]
    [InlineData("[draft (2).txt] Viewer", "draft (2).txt")]
    public void The_file_name_is_among_what_a_title_can_name(string title, string name) => DocumentFiles.Names(title).Should().Contain(name);

    [Fact]
    public void A_part_of_a_word_is_not_a_name() => DocumentFiles.Names("mybudget.fods - Calc").Should().NotContain("budget.fods");

    [Fact]
    public async Task Only_the_file_that_was_written_is_found_among_those_of_one_name()
    {
        Write("a/notes.txt", TimeSpan.FromMinutes(5));
        var b = Write("b/.deep/notes.txt");
        Write("b/other.txt");
        Write("readonly/notes.txt"); // not walked: no app can save there
        (await Found(Files(), "notes.txt - Editor")).Should().Equal(b);
    }

    [Fact]
    public async Task A_file_written_before_is_not_a_save_and_is_found_once_it_is_written()
    {
        var path = Write("notes.txt", TimeSpan.FromMinutes(5));
        var files = Files();
        (await Found(files, "notes.txt - Editor")).Should().BeEmpty();
        Write("notes.txt");
        (await Found(files, "notes.txt - Editor")).Should().Equal(path);
    }

    [Fact]
    public async Task A_new_file_of_a_known_name_in_another_place_is_found()
    {
        Write("a/notes.txt", TimeSpan.FromMinutes(5));
        var files = Files();
        await Found(files, "notes.txt - Editor");
        var b = Write("b/notes.txt");
        (await Found(files, "notes.txt - Editor")).Should().BeEmpty("walks take turns with a rest");
        await Task.Delay(SaveRules.SearchMs + 50);
        (await Found(files, "notes.txt - Editor")).Should().Equal(b);
    }

    [Fact]
    public async Task The_longest_name_comes_first()
    {
        Write("Editor");
        var report = Write("my report");
        Write("report");
        (await Found(Files(), "my report - Editor")).First().Should().Be(report);
    }

    [Fact]
    public async Task A_file_the_app_was_started_with_is_found_outside_the_roots()
    {
        var elsewhere = Write("in/notes.txt");
        var files = new DocumentFiles(Scope, () => new([], new HashSet<string>()), _ => [elsewhere]);
        (await Found(files, "notes.txt - Editor")).Should().Equal(elsewhere);
    }

    [Fact]
    public async Task A_document_opened_through_a_link_is_the_file_it_points_to()
    {
        if (OperatingSystem.IsWindows()) return; // links need a privilege there
        var real = Write("store/data", TimeSpan.FromMinutes(5));
        File.CreateSymbolicLink(Path.Combine(_root, "notes.txt"), real);
        (await Found(Files(), "notes.txt - Editor")).Should().BeEmpty("the file is old, whenever the link was made");
        File.WriteAllText(real, "new");
        (await Found(Files(), "notes.txt - Editor")).Should().Equal(Path.Combine(_root, "notes.txt"));
    }

    [Theory]
    [InlineData("Name:\tx\nNSpid:\t42\n", true)]
    [InlineData("Name:\tx\nNSpid:\t42\t7\n", false)] // a sandbox that sees the /proc of its container
    [InlineData("Name:\tx\n", true)]
    public void ProcessesAreReadOnlyFromAProcThatCountsAsWeDo(string status, bool ours) => Assert.Equal(ours, ProcessFiles.IsOurs(status));

    [Fact]
    public void Only_what_is_on_a_writable_mount_is_looked_at()
    {
        const string mounts = """
            30 1 0:1 / / ro,relatime - ext4 /dev/vda ro
            31 30 0:2 / /tmp rw,nosuid - tmpfs tmpfs rw
            34 30 0:5 / /root/my\040work rw,relatime - ext4 /dev/vda rw
            35 34 0:6 / /root/my\040work/data ro - ext4 /dev/vdb rw
            """;
        var places = LinuxDocuments.Roots(mounts, ["/tmp/home", "/root", "/root/my work", "/root/my work/data"]);
        places.In.Should().Equal("/tmp/home", "/root/my work");
        places.Except.Should().Contain("/root/my work/data");
    }

    [Fact]
    public async Task A_file_outside_the_desktops_directories_is_not_looked_at_however_its_path_is_given()
    {
        var elsewhere = Directory.CreateTempSubdirectory("hpd-elsewhere-").FullName;
        try
        {
            var secret = Path.Combine(elsewhere, "secret.txt");
            File.WriteAllText(secret, "x");
            var files = new DocumentFiles(Scope, () => new([_root], new HashSet<string>()), _ => [secret]);
            (await Found(files, "secret.txt - Editor")).Should().BeEmpty("it is on the command line");
            (await Found(Files(), $"{secret} - Editor")).Should().BeEmpty("the title gives its path");
            (await Found(Files(), $"{_root}/../{Path.GetFileName(elsewhere)}/secret.txt - Editor")).Should().BeEmpty();
            if (OperatingSystem.IsWindows()) return; // links need a privilege there
            File.CreateSymbolicLink(Path.Combine(_root, "secret.txt"), secret);
            Directory.CreateSymbolicLink(Path.Combine(_root, "out"), elsewhere);
            (await Found(Files(), "secret.txt - Editor")).Should().BeEmpty("the file is a link out");
            (await Found(Files(), $"{_root}/out/secret.txt - Editor")).Should().BeEmpty("a directory on the way is a link out");
            var inside = Write("real/notes.txt");
            Directory.CreateSymbolicLink(Path.Combine(_root, "in"), Path.Combine(_root, "real"));
            (await Found(Files(), $"{_root}/in/notes.txt - Editor")).Should().NotBeEmpty("a link that stays inside is followed").And.OnlyContain(p => p == inside || p == $"{_root}/in/notes.txt");
            File.CreateSymbolicLink(Path.Combine(_root, "loop"), Path.Combine(_root, "loop"));
            Scope.Contains(Path.Combine(_root, "loop")).Should().BeFalse();
        }
        finally { Directory.Delete(elsewhere, recursive: true); }
    }

    [Fact]
    public void The_directories_are_given_and_read_whatever_is_in_their_names()
    {
        if (OperatingSystem.IsWindows()) return;
        var (home, folder) = (Directory.CreateDirectory(Path.Combine(_root, "home")).FullName, Directory.CreateDirectory(Path.Combine(_root, "a:b;c\n\"d")).FullName);
        var before = System.Environment.GetEnvironmentVariable(DocumentScope.Variable);
        try
        {
            System.Environment.SetEnvironmentVariable(DocumentScope.Variable, DocumentScope.Write([home, folder]));
            var scope = DocumentScope.FromEnvironment();
            scope.Directories.Should().Equal(home, folder);
            scope.Contains(folder + "/x").Should().BeTrue();
            scope.Contains(home + "2/x").Should().BeFalse("it only begins like one");
            foreach (var wrong in new[] { null, "", "[broken", "{}", "\"/root\"", "null", "[1]", JsonSerializer.Serialize(new[] { home, null }) })
            {
                System.Environment.SetEnvironmentVariable(DocumentScope.Variable, wrong);
                scope = DocumentScope.FromEnvironment();
                scope.Directories.Should().BeEmpty($"{wrong ?? "nothing"} names no directory");
                scope.Contains(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile) + "/x").Should().BeFalse();
            }
        }
        finally { System.Environment.SetEnvironmentVariable(DocumentScope.Variable, before); }
    }

    [Fact]
    public void A_click_on_the_save_button_saves_like_a_press_of_it()
    {
        Saves.IsSave("linux", new ActClick { Target = "e1" }, null, "Save").Should().BeTrue();
        Saves.IsSave("linux", new ActClick { Target = "e1" }, null, "Cancel").Should().BeFalse();
    }

    [Theory]
    [InlineData("*Untitled 1 - Mousepad", true)]
    [InlineData("probe-notes.txt *", true)]
    [InlineData("server.conf* - Editor", true)]
    [InlineData("● a.ts - work", true)]
    [InlineData("a.ts • work", false)]
    [InlineData("a.ts - work", false)]
    public void An_unsaved_mark_is_told_from_a_separator(string title, bool marked) => Saves.IsMarked(title).Should().Be(marked);

    [Fact]
    public async Task A_title_without_the_extension_names_the_file_where_the_system_hides_them()
    {
        var report = Write("work/report.docx");
        Write(".app/report.log"); // the app's own
        DocumentFiles Bare(bool hidden) => new(Scope, () => new([_root], new HashSet<string>()), null, () => hidden);
        (await Found(Bare(true), "report - Editor")).Should().Equal(report);
        (await Found(Bare(false), "report - Editor")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_full_path_in_the_title_is_looked_at_directly()
    {
        var path = Write("my work/notes.txt");
        (await Found(new DocumentFiles(Scope, () => new([], new HashSet<string>())), $"*{path} - Editor")).Should().Equal(path);
    }

    [Theory]
    [InlineData("\\\\server\\share\\a.txt")]
    [InlineData("\\\\?\\C:\\a.txt")]
    [InlineData("//server/share/a.txt")]
    [InlineData("a.txt")]
    public void A_network_or_relative_path_is_never_asked_for(string path)
    {
        DocumentFiles.IsLocal(path).Should().BeFalse();
        DocumentFiles.Paths($"*{path} - Editor").Should().NotContain(path);
    }

    [Theory]
    [InlineData("file:///Users/me/my%20work/a.txt", "/Users/me/my work/a.txt")]
    [InlineData("file://localhost/Users/me/a.txt", "/Users/me/a.txt")]
    [InlineData("file://server/a.txt", null)]
    [InlineData("https://example.com/a.txt", null)]
    [InlineData("", null)]
    public void A_window_names_its_document_by_a_file_address(string url, string? path) => HPD.Agent.ToolHarness.Computer.MacOS.MacDocuments.FilePath(url).Should().Be(path);

    // ------------------------------------------------------------------ Act

    /// <summary>An app whose save question is a part of its window: no window opens, and the files' side says that one asks.</summary>
    private sealed class Sheet : IDocumentFiles
    {
        public bool Asking;
        public DateTime? Written;

        public ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken ct = default) =>
            new(new DocumentWrites(Written is { } at && DateTime.UtcNow - at <= since ? [new("/letter.txt", DateTime.UtcNow - at)] : [], true, null, Asking));
    }

    [Fact]
    public async Task A_question_inside_the_window_is_followed_through_its_answer()
    {
        var files = new Sheet();
        var (desk, host) = await StartAsync(files, "Untitled");
        desk.OnKey = _ => files.Asking = true;
        (await Run(host, new ActKeys { Keys = "ctrl+s" })).Steps[0].Warning.Should().Contain("asks something");
        host.State.SaveAsked!.Within.Should().NotBeNull();
        desk.OnKey = _ => Task.Delay(400).ContinueWith(_ => { files.Asking = false; files.Written = DateTime.UtcNow; }, TaskScheduler.Default);
        var answer = (await Run(host, new ActKeys { Keys = "enter" })).Steps[0];
        (answer.Effect, answer.Evidence!.Single().Kind).Should().Be(("confirmed", Saves.FileWritten));
        host.State.SaveAsked.Should().BeNull();
    }

    [Fact]
    public async Task A_save_button_in_a_question_already_open_is_not_taken_for_a_new_question()
    {
        var files = new Sheet { Asking = true };
        var (desk, host) = await StartAsync(files, "Untitled");
        desk.OnPerform = () => Task.Delay(400).ContinueWith(_ => { files.Asking = false; files.Written = DateTime.UtcNow; }, TaskScheduler.Default);
        (await Run(host, new ActPress { Find = new ActQuery { Role = "button", Name = "Save" } })).Steps[0].Effect.Should().Be("confirmed");
    }

    private static async Task<(ActRunnerTests.Desk Desk, ActHost Host)> StartAsync(IDocumentFiles files, string title)
    {
        var desk = new ActRunnerTests.Desk { MainTitle = title };
        desk.Focus = desk.Nodes[2];
        var observed = new ObserveState();
        observed.Picture.ListenTo(desk.Subscribe);
        var options = new ObserveOptions(TimeSpan.FromSeconds(5), 400);
        var host = new ActHost(desk, desk, null, observed, new ActState(), new ActSettings(ActSettings.DefaultAllowed, [], null, options), Documents: files);
        await ComputerObserver.RunAsync(desk, observed, new ObserveWindows(), options, default);
        await ComputerObserver.RunAsync(desk, observed, new ObserveTree("w1"), options, default);
        return (desk, host);
    }

    private static Task<ActResult> Run(ActHost host, params ActStep[] steps) => RunIn(host, "w1", steps);

    private static Task<ActResult> RunIn(ActHost host, string window, params ActStep[] steps) => ActRunner.RunAsync(host, new ActRequest { Window = window, Steps = steps }, null, default);

    [Theory]
    [InlineData("ctrl+s")]
    [InlineData("primary+s")]
    [InlineData("control+shift+s")]
    public async Task A_save_shortcut_is_confirmed_by_the_written_file(string keys)
    {
        var path = Write("notes.txt", TimeSpan.FromMinutes(5));
        var (desk, host) = await StartAsync(Files(), "notes.txt - Editor");
        desk.OnKey = _ => Task.Delay(300).ContinueWith(_ => Write("notes.txt"), TaskScheduler.Default); // the app takes its time
        var r = await Run(host, new ActKeys { Keys = keys });
        (r.Ok, r.Steps[0].Effect, r.Steps[0].Delivery).Should().Be((true, "confirmed", "delivered_verified"));
        r.Steps[0].Evidence.Should().ContainSingle(e => e.Kind == Saves.FileWritten && e.Detail.StartsWith($"{path} was written "));
    }

    [Fact]
    public async Task A_save_button_is_confirmed_by_the_written_file()
    {
        Write("notes.txt", TimeSpan.FromMinutes(5));
        var (desk, host) = await StartAsync(Files(), "notes.txt - Editor");
        desk.OnPerform = () => Write("notes.txt");
        foreach (var press in new[] { new ActPress { Find = new ActQuery { Role = "button", Name = "Save" } } })
            (await Run(host, press)).Steps[0].Evidence.Should().Contain(e => e.Kind == Saves.FileWritten);
    }

    [Fact]
    public async Task A_mark_that_goes_away_proves_a_save_whose_file_is_not_found()
    {
        var (desk, host) = await StartAsync(Files(), "*Untitled - Editor");
        desk.OnKey = _ => desk.MainTitle = "Untitled - Editor";
        var step = (await Run(host, new ActKeys { Keys = "ctrl+s" })).Steps[0];
        step.Effect.Should().Be("confirmed");
        step.Evidence.Should().ContainSingle(e => e.Kind == Saves.MarkGone);
    }

    [Theory]
    [InlineData("*notes.txt - Editor", "still marks unsaved changes")]
    [InlineData("notes.txt - Editor", "nothing new to save")]
    public async Task A_save_that_shows_nothing_stays_unverifiable_and_says_so(string title, string says)
    {
        Write("notes.txt", TimeSpan.FromMinutes(5));
        var (_, host) = await StartAsync(Files(), title);
        var r = await Run(host, new ActKeys { Keys = "ctrl+s" });
        (r.Ok, r.Steps[0].Effect).Should().Be((true, "unverifiable"));
        r.Steps[0].Warning.Should().Contain(says);
    }

    [Fact]
    public async Task A_question_ends_the_wait_and_its_answer_reports_the_file()
    {
        var (desk, host) = await StartAsync(Files(), "Untitled - Editor");
        desk.OnKey = _ => desk.OpenOther();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (await Run(host, new ActKeys { Keys = "ctrl+s" })).Steps[0].Warning.Should().Contain("until it is answered");
        clock.ElapsedMilliseconds.Should().BeLessThan(SaveRules.WaitMs);
        host.State.SaveAsked.Should().NotBeNull();
        // The dialog closes and the file comes a good while after the press.
        desk.OnPerform = () => Task.Delay(1000).ContinueWith(_ => { desk.CloseOther(); desk.MainTitle = "letter.txt - Editor"; Write("letter.txt"); }, TaskScheduler.Default);
        var answer = (await RunIn(host, "w2", new ActPress { Find = new ActQuery { Name = "Format: PDF" } })).Steps[0];
        answer.Effect.Should().Be("confirmed");
        answer.Evidence.Should().Contain(e => e.Detail.Contains("letter.txt was written"));
        host.State.SaveAsked.Should().BeNull();
    }

    [Fact]
    public async Task A_question_closed_without_a_write_is_no_save()
    {
        var (desk, host) = await StartAsync(Files(), "Untitled - Editor");
        desk.OnKey = _ => desk.OpenOther();
        await Run(host, new ActKeys { Keys = "ctrl+s" });
        desk.OnPerform = desk.CloseOther;
        var step = (await RunIn(host, "w2", new ActPress { Find = new ActQuery { Name = "Format: PDF" } })).Steps[0];
        (step.Evidence ?? []).Should().NotContain(e => e.Kind == Saves.FileWritten);
        step.Warning.Should().BeNull();
        host.State.SaveAsked.Should().BeNull();
    }

    [Fact]
    public async Task Other_steps_do_not_look()
    {
        Write("notes.txt");
        var (_, host) = await StartAsync(Files(), "notes.txt - Editor");
        (await Run(host, new ActKeys { Keys = "ctrl+a" })).Steps[0].Evidence.Should().BeNull();
    }
}
