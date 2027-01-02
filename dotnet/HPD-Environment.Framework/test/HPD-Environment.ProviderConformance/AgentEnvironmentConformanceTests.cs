namespace HPD.Environment.ProviderConformance;

using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using Xunit;

/// <summary>What every environment must do: enforce an agent's settings for files and for commands, or refuse them.</summary>
public abstract class AgentEnvironmentConformanceTests : IDisposable
{
    protected AgentEnvironmentConformanceTests()
    {
        // Not under /tmp: a confined process has a private one.
        Root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "environments", Guid.NewGuid().ToString("N"))).FullName;
        Project = Directory.CreateDirectory(Path.Combine(Root, "project")).FullName;
        Docs = Directory.CreateDirectory(Path.Combine(Root, "docs")).FullName;
        File.WriteAllText(Path.Combine(Project, "code.txt"), "project-content");
        File.WriteAllText(Path.Combine(Docs, "guide.txt"), "docs-content");
        // As root, where the tests' folders would be root's: the folders of an ordinary user, such as 1234:1234.
        if (System.Environment.GetEnvironmentVariable("HPD_TEST_PROJECT_OWNER") is { Length: > 0 } owner)
        {
            using var chown = System.Diagnostics.Process.Start("chown", ["-R", owner, Root]);
            chown.WaitForExit();
            if (chown.ExitCode != 0)
            {
                // Nobody disposes what could not be made.
                Directory.Delete(Root, recursive: true);
                Assert.Fail($"The tests' folders could not be given to {owner}.");
            }
        }
    }

    protected string Root { get; }
    protected string Project { get; }
    protected string Docs { get; }

    /// <summary>Skips the test where the provider cannot run.</summary>
    protected abstract void RequireProvider();

    /// <summary>What a test needs that uses no POSIX shell.</summary>
    protected virtual void RequireSandbox() => RequireProvider();

    protected abstract ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null);

    public void Dispose()
    {
        Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private ProvisionedEnvironment TwoFolders()
    {
        var environment = Create();
        environment.Folders["project"] = Project;
        environment.Folders["docs"] = Docs;
        return environment;
    }

    protected static ValueTask<IEnvironmentSession> OpenAsync(IAgentEnvironment environment) =>
        environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "conformance" });

    protected static async Task<(int Exit, string Output)> RunAsync(IAgentEnvironmentAccess access, string script)
    {
        var commands = access.Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = commands.Isolation,
        });
        return (result.ExitCode ?? -1,
            Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span) +
            Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span));
    }

    protected static string PathOf(IAgentEnvironmentAccess access, string folder, string file) =>
        access.Files!.Paths.ToExecutionPath(new EnvironmentPath(new EnvironmentFolderId(folder), file)).Value;

    private static async Task<string> RefusedAsync(ValueTask<IAgentEnvironmentAccess> access) =>
        (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await access)).Code;

    private static async Task<string> RefusedAsync(ValueTask change) =>
        (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await change)).Code;

    [SkippableFact]
    public async Task AnAgentThatSaysNothing_GetsFilesAndCommands()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var (exit, output) = await RunAsync(access, "cat code.txt && printf made > made.txt");

        Assert.True(exit == 0, output);
        Assert.Contains("project-content", output);
        Assert.Equal("made", File.ReadAllText(Path.Combine(Project, "made.txt")));
        var read = await access.Files!.Store.ReadTextAsync(
            new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), "made.txt"), new EnvironmentTextReadOptions());
        Assert.Contains("made", read!.Content);
        var found = await access.Files.Store.SearchTextAsync(new EnvironmentSearchRequest
        {
            Root = new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), ""),
            Query = "project-content",
        });
        Assert.Single(found.Results);
    }

    [SkippableFact]
    public async Task ASearch_NamesWhatItFindsFromTheFolder()
    {
        RequireProvider();
        Directory.CreateDirectory(Path.Combine(Project, "src", ".hidden"));
        File.WriteAllText(Path.Combine(Project, "src", ".hidden", "deep.txt"), "needle");
        await using var session = await OpenAsync(Create(Project));
        var files = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Files!;

        foreach (string start in (string[])["", "src", "src/.hidden", "src/.hidden/deep.txt"])
        {
            var found = await files.Store.SearchTextAsync(new EnvironmentSearchRequest
            {
                Root = new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), start),
                Query = "needle",
                IncludeHidden = true,
            });
            Assert.True(found.Results.Count == 1, $"From '{start}': {found.Status} {found.Message}");
            Assert.Equal("src/.hidden/deep.txt", found.Results[0].Path.RelativePath);
        }
    }

    /// <summary>A script, which runs whatever processor the sandboxes have.</summary>
    private string Script(string path, string text)
    {
        string file = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "#!/bin/sh\n" + text + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        return file;
    }

    [SkippableFact]
    public async Task AProgram_RunsByName_AndNobodyInASandboxCanChangeIt()
    {
        RequireProvider();
        string file = Script("tools/greet-1.2", "echo hello $1");
        Script("company/bin/company-start", "cat \"$(dirname \"$(readlink -f \"$0\")\")/../data.txt\"");
        File.WriteAllText(Path.Combine(Root, "company", "data.txt"), "company-data");
        // One of the machine's own names, which the environment's program goes before.
        string own = Script("tools/uname", "echo own-uname");
        var environment = Create(Project);
        environment.Programs["greet"] = file;
        environment.Programs["uname"] = own;
        environment.Programs["company"] = new ProgramDefinition(Path.Combine(Root, "company")) { Commands = ["bin/company-start"] };
        await using var session = await OpenAsync(environment);

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Equal((0, "hello you\ncompany-data"), await RunAsync(access, "greet you && company-start"));
        Assert.Superset(new HashSet<string> { "company-start", "greet", "uname" }, access.Commands!.Programs.ToHashSet());
        // A login shell, whose settings can start PATH over, still finds them.
        Assert.Equal((0, "hello you\n"), await RunAsync(access, "sh -lc 'greet you'"));
        Assert.Equal((0, "own-uname\n"), await RunAsync(access, "uname"));
        var (exit, output) = await RunAsync(access, "echo changed > \"$(readlink -f \"$(command -v greet)\")\"");
        Assert.True(exit != 0, output);
        (exit, output) = await RunAsync(access, "touch \"$(dirname \"$(readlink -f \"$(command -v company-start)\")\")/more\"");
        Assert.True(exit != 0, output);
        Assert.DoesNotContain("changed", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(Root, "company", "bin", "more")));
    }

    [SkippableFact]
    public async Task ASandboxThatNamesItsPrograms_HasNoOthers()
    {
        RequireProvider();
        var environment = Create(Project);
        environment.Programs["one"] = Script("tools/one", "echo first");
        environment.Programs["two"] = Script("tools/two", "echo second");
        environment.Sandboxes["narrow"] = new() { Programs = ["one"] };
        environment.Sandboxes["bare"] = new() { Programs = [] };
        await using var session = await OpenAsync(environment);

        var narrow = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "narrow" });
        var bare = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "bare" });

        Assert.Equal((0, "first\n"), await RunAsync(narrow, "one"));
        Assert.Equal(127, (await RunAsync(narrow, "two")).Exit);
        Assert.Equal(127, (await RunAsync(bare, "one")).Exit);
        if (environment is { Features: var features })
            Assert.Equal("one", features[EnvironmentFeatureIds.Commands]!.Parts.Single(part => part.Name == "narrow").Facts[EnvironmentFeatureFacts.Programs]);
        // Where a sandbox is not on this machine itself, the others are out of sight too.
        Assert.NotEqual(0, (await RunAsync(narrow, "cat /opt/hpd-programs/two/two")).Exit);
    }

    [SkippableFact]
    public async Task AProgramInAFolderOfTheAgents_CannotBeChangedThroughIt()
    {
        RequireProvider();
        string file = Script("project/tools/inside", "echo inside");
        var environment = Create(Project);
        environment.Programs["inside"] = file;
        environment.Sandboxes["bare"] = new() { Programs = [] };
        await using var session = await OpenAsync(environment);

        foreach (string sandbox in (string[])["default", "bare"])
        {
            var access = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = sandbox });
            var (exit, output) = await RunAsync(access, "echo changed > tools/inside");
            Assert.True(exit != 0, output);
            Assert.Equal((0, ""), await RunAsync(access, "echo free > tools/other"));
        }

        Assert.DoesNotContain("changed", File.ReadAllText(file));
    }

    [SkippableFact]
    public async Task ASearch_UsesTheProgramNamedRg_AndWorksWithoutOne()
    {
        RequireProvider();
        var environment = Create(Project);
        // It finds nothing, ever, so a search that does was made without it.
        environment.Programs["rg"] = Script("tools/rg", "exit 1");
        environment.Sandboxes["bare"] = new() { Programs = [] };
        await using var session = await OpenAsync(environment);

        Assert.Empty((await FindAsync("default")).Results);
        Assert.Single((await FindAsync("bare")).Results);

        async Task<EnvironmentSearchResultSet> FindAsync(string sandbox) =>
            await (await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = sandbox })).Files!.Store.SearchTextAsync(new EnvironmentSearchRequest
            {
                Root = new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), ""),
                Query = "project-content",
            });
    }

    [SkippableFact]
    public async Task Ripgrep_IsThereFromTheStart()
    {
        RequireProvider();
        var environment = Create(Project);
        Skip.If(environment.Features[EnvironmentFeatureIds.Programs] is null, "Run prepare-ripgrep-binaries.cs before this test.");
        await using var session = await OpenAsync(environment);

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Equal((0, "code.txt:project-content\n"), await RunAsync(access, "rg project-content ./code.txt --with-filename --no-line-number | sed s,^./,,"));
    }

    [SkippableFact]
    public async Task AReadOnlyAgent_CannotWriteWithAFileToolOrACommand()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));

        var access = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
        var (exit, output) = await RunAsync(access, "cat code.txt; echo changed > code.txt");
        try
        {
            var write = await access.Files!.Store.WriteTextAsync(
                new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), "code.txt"), "changed", new EnvironmentWriteCondition());
            Assert.NotEqual(EnvironmentMutationOutcome.Succeeded, write.Outcome);
        }
        catch (UnauthorizedAccessException) { }

        Assert.Contains("project-content", output);
        Assert.NotEqual(0, exit);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
    }

    /// <summary>An agent changes a script and starts it, or a file that nobody else may read.</summary>
    [SkippableTheory]
    [InlineData("run.sh", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute)]
    [InlineData("secret.txt", UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData("fixed.txt", UnixFileMode.UserRead)]
    public async Task AFileThatIsChanged_KeepsItsRightsAndItsOwner(string name, UnixFileMode rights)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has other rights.");
        RequireProvider();
        string file = Path.Combine(Project, name);
        File.WriteAllText(file, "before");
        File.SetUnixFileMode(file, rights);
        if (System.Environment.IsPrivilegedProcess)
            Assert.Equal("", Tool("chown", "1234:1235", file));
        string owner = Owner();
        await using var session = await OpenAsync(Create(Project));
        var files = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Files!;
        var path = new EnvironmentPath(new EnvironmentFolderId(EnvironmentPartNames.Default), name);
        var read = await files.Store.ReadTextAsync(path, new EnvironmentTextReadOptions());

        foreach (string text in (string[])["any", "checked"])
        {
            var written = await files.Store.WriteTextAsync(path, text, text == "any" ? new() : new() { ExpectedVersion = (await files.Store.GetInfoAsync(path))!.Version });

            Assert.True(written.Outcome == EnvironmentMutationOutcome.Succeeded, $"{written.Outcome} {written.Message}");
            Assert.Equal((rights, owner), (File.GetUnixFileMode(file), Owner()));
            Assert.Equal(text, File.ReadAllText(file));
        }

        Assert.Equal("before", read!.Content);
        Assert.Single(Directory.GetFiles(Project, name + "*"));

        string Owner() => OperatingSystem.IsMacOS() ? Tool("stat", "-f", "%u:%g", file) : Tool("stat", "-c", "%u:%g", file);

        static string Tool(string name, params string[] arguments)
        {
            using var tool = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(name, arguments) { RedirectStandardOutput = true })!;
            string said = tool.StandardOutput.ReadToEnd().Trim();
            tool.WaitForExit();
            Assert.Equal(0, tool.ExitCode);
            return said;
        }
    }

    /// <summary>More than a pipe holds, to a program that reads it, one that ends and one that does neither.</summary>
    [SkippableFact]
    public async Task ACommandGetsItsInput_AndNeedNotReadIt()
    {
        RequireSandbox();
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        bool windows = commands.Platform?.OperatingSystem == "windows";
        byte[] input = new byte[1_000_000];
        Array.Fill(input, (byte)'a');
        input[^1] = (byte)'\n';

        var reads = await StartAsync(windows ? ["cmd.exe", "/d", "/c", "find /c \"zzz\""] : ["/bin/sh", "-c", "wc -c"], null);
        var ends = await StartAsync(windows ? ["cmd.exe", "/d", "/c", "exit 0"] : ["/bin/sh", "-c", "exit 0"], null);
        var waits = await StartAsync(windows ? ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep 60"] : ["/bin/sh", "-c", "exec sleep 60"], TimeSpan.FromSeconds(2));

        if (!windows)
            Assert.Equal("1000000", Encoding.UTF8.GetString(reads.Output.Stdout.CapturedBytes.Span).Trim());
        Assert.Equal(ProcessCompletionKind.Completed, ends.CompletionKind);
        Assert.Equal(ProcessCompletionKind.TimedOut, waits.CompletionKind);

        async Task<ProcessInvocationResult> StartAsync(string[] command, TimeSpan? timeout) => await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Isolation = commands.Isolation,
            Command = new ProcessCommandSpec { FileName = command[0], Arguments = command[1..] },
            Io = new ProcessIoSpec { StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.InlineBytes, InlineBytes = input } },
            Policy = ProcessInvocationPolicy.Default with { Timeout = timeout },
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>Nobody has to know how each system says it, or to take the exit code 127 of a program for it.</summary>
    [SkippableFact]
    public async Task AProgramThatIsNotThere_DidNotStart()
    {
        RequireSandbox();
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        bool windows = commands.Platform?.OperatingSystem == "windows";

        var missing = await commands.Processes.RunAsync(Spec(["hpd-no-such-program", "a b"], stream: false));
        Assert.Equal((ProcessCompletionKind.FailedToStart, null), (missing.CompletionKind, missing.ExitCode));
        Assert.Contains("hpd-no-such-program", Assert.Single(missing.Diagnostics, static one => one.Severity == DiagnosticSeverity.Error).Message, StringComparison.Ordinal);
        Assert.Equal((0, 0), (missing.Output.Stdout.CapturedBytes.Length, missing.Output.Stderr.CapturedBytes.Length));

        // Also for one who talks with it, and keeps none of its output.
        await using (var talk = await commands.Processes.StartAsync(Spec(["hpd-no-such-program"], stream: true)))
        {
            Assert.Equal(ProcessCompletionKind.FailedToStart, (await talk.WaitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).CompletionKind);
            await talk.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill));
        }

        var ran = await commands.Processes.RunAsync(Spec(windows ? ["cmd.exe", "/d", "/c", "exit 127"] : ["/bin/sh", "-c", "echo no >&2; exit 127"], stream: false));
        Assert.Equal((ProcessCompletionKind.Exited, 127), (ran.CompletionKind, ran.ExitCode));

        ProcessInvocationSpec Spec(string[] command, bool stream) => new()
        {
            Target = commands.Target,
            Isolation = commands.Isolation,
            Command = new ProcessCommandSpec { FileName = command[0], Arguments = command[1..] },
            Io = !stream ? new ProcessIoSpec() : new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
            },
        };
    }

    /// <summary>What an author of a harness writes: a command in one line.</summary>
    [SkippableFact]
    public async Task ACommand_IsOneLine()
    {
        RequireProvider();
        var folders = Create();
        // The first by name is the one the agent works in.
        folders.Folders["code"] = Project;
        folders.Folders["docs"] = Docs;
        await using var session = await OpenAsync(folders);
        var environment = await session.ForAgentAsync(new AgentEnvironmentSettings());

        var read = await environment.RunAsync("cat", ["code.txt"]);
        Assert.True(read.Succeeded);
        Assert.Equal((ProcessCompletionKind.Completed, 0, "project-content", "", false, 0), (read.Ended, read.ExitCode, read.Output, read.Error, read.Truncated, read.Notes.Count));

        var fails = await environment.RunAsync("sh", ["-c", "echo no >&2; exit 3"]);
        Assert.Equal((false, 3, "no\n"), (fails.Succeeded, fails.ExitCode, fails.Error));
        var there = await environment.RunAsync("sh", ["-c", "cat; printf \"$HPD_TEST\"; cat guide.txt"], new()
        {
            WorkingDirectory = "@docs", Input = "in ", Variables = new Dictionary<string, string?> { ["HPD_TEST"] = "set " },
        });
        Assert.Equal("in set docs-content", there.Output);

        var much = await environment.RunAsync("sh", ["-c", "printf 'aaaa\\303\\244b'"], new() { MaxOutputBytes = 5 });
        Assert.Equal(("aaaa", true), (much.Output, much.Truncated));
        var slow = await environment.RunAsync("sleep", ["30"], new() { Timeout = TimeSpan.FromSeconds(1) });
        Assert.Equal((ProcessCompletionKind.TimedOut, null), (slow.Ended, slow.ExitCode));
        var missing = await environment.RunAsync("hpd-no-such-program", []);
        Assert.Equal(ProcessCompletionKind.FailedToStart, missing.Ended);
        Assert.Contains("hpd-no-such-program", Assert.Single(missing.Notes), StringComparison.Ordinal);

        using var tired = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await environment.RunAsync("sleep", ["30"], cancellationToken: tired.Token));
    }

    [SkippableFact]
    public async Task AFile_IsReadWrittenAndChangedInOneLine()
    {
        RequireSandbox();
        var folders = Create();
        // The first by name is the one the agent works in.
        folders.Folders["code"] = Project;
        folders.Folders["docs"] = Docs;
        await using var session = await OpenAsync(folders);
        var environment = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Equal("project-content", await environment.ReadTextAsync("code.txt"));
        Assert.Equal("docs-content", await environment.ReadTextAsync("@docs/guide.txt"));
        Assert.Equal("docs-content", await environment.ReadTextAsync(environment.ExecutionPath("@docs/guide.txt")));
        Assert.Null(await environment.ReadTextAsync("none.txt"));

        await environment.WriteTextAsync("new/deep/text.txt", "one\r\ntwo\n");
        Assert.Equal("one\r\ntwo\n", File.ReadAllText(Path.Combine(Project, "new", "deep", "text.txt")));
        await environment.EditTextAsync("new/deep/text.txt", text => text.Replace("two", "zwei"));
        Assert.Equal("one\r\nzwei\n", await environment.ReadTextAsync("new/deep/text.txt"));
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await environment.EditTextAsync("none.txt", static text => text + "x"));
        Assert.False(File.Exists(Path.Combine(Project, "none.txt")));

        // The mark stays, and who reads does not see it.
        File.WriteAllBytes(Path.Combine(Project, "marked.txt"), [0xEF, 0xBB, 0xBF, .. "a"u8]);
        Assert.Equal("a", await environment.ReadTextAsync("marked.txt"));
        Assert.True((await environment.Files!.Store.ReadTextAsync(environment.ResolvePath("marked.txt"), new()))!.HasByteOrderMark);
        Assert.False((await environment.Files.Store.ReadTextAsync(environment.ResolvePath("code.txt"), new()))!.HasByteOrderMark);
        await environment.EditTextAsync("marked.txt", static text => text + "b");
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "ab"u8], File.ReadAllBytes(Path.Combine(Project, "marked.txt")));
        File.WriteAllBytes(Path.Combine(Project, "picture.bin"), [0xFF, 0xD8, 0xFF]);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await environment.ReadTextAsync("picture.bin"));

        // Larger than what comes out of a container at once.
        string large = new('x', 5_000_000);
        await File.WriteAllTextAsync(Path.Combine(Project, "large.txt"), large);
        Assert.True(large == await environment.ReadTextAsync("large.txt"));
        Assert.Equal(5_000_000, (await environment.Files!.Store.ReadBytesAsync(environment.ResolvePath("large.txt"), new() { MaxBytes = 6_000_000 }))!.Content.Length);
        Assert.Equal(1, (await environment.Files.Store.ReadTextAsync(environment.ResolvePath("large.txt"), new()))!.TotalLines);

        // Somebody else was faster.
        await Assert.ThrowsAsync<IOException>(async () => await environment.EditTextAsync("code.txt", text =>
        {
            File.WriteAllText(Path.Combine(Project, "code.txt"), "theirs, and longer");
            return text + "mine";
        }));
        Assert.Equal("theirs, and longer", File.ReadAllText(Path.Combine(Project, "code.txt")));

        var list = await environment.ListAsync("new");
        Assert.Equal("new/deep", Assert.Single(list.Entries).Path.RelativePath);
        var part = await environment.Files.Store.ReadBytesAsync(environment.ResolvePath("new/deep/text.txt"), new() { Offset = 5, MaxBytes = 4 });
        Assert.Equal(("zwei", true), (Encoding.UTF8.GetString(part!.Content.Span), part.Truncated));
        // Where it is root who makes a folder, the test could not delete it.
        foreach (string made in (string[])["new/deep/text.txt", "new/deep", "new"])
            Assert.Equal(EnvironmentMutationOutcome.Succeeded, (await environment.Files.Store.DeleteAsync(environment.ResolvePath(made), new())).Outcome);
        await environment.WriteTextAsync("find.txt", "a.b\naxb\n");
        Assert.Equal(1, Assert.Single((await environment.SearchAsync("a.b")).Results).Line);

        foreach (string path in (string[])["../code.txt", "@other/a", "//server/share", environment.ExecutionPath("code.txt") + "-not-mine/../../../x"])
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await environment.ReadTextAsync(path));
    }

    [SkippableFact]
    public async Task AProgramThatStays_IsTalkedWith_AndEndsWithItsOwner()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var environment = await session.ForAgentAsync(new AgentEnvironmentSettings());
        using var start = new CancellationTokenSource();

        await using var server = await environment.StartAsync(
            "sh", ["-c", "echo booting; echo 'ready on 1' >&2; while read -r line; do echo \"got $line\"; done; echo bye"], cancellationToken: start.Token);
        // The token was for the start.
        await start.CancelAsync();
        Assert.Equal("ready on 1", await server.WaitForOutputAsync("ready").WaitAsync(TimeSpan.FromSeconds(30)));
        // Asking took nothing away.
        Assert.Equal("booting", await server.WaitForOutputAsync("boot").WaitAsync(TimeSpan.FromSeconds(30)));
        await server.WriteAsync("one\n");
        Assert.Equal("got one", await server.WaitForOutputAsync("got one").WaitAsync(TimeSpan.FromSeconds(30)));
        await server.CloseInputAsync();
        var end = await server.WaitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((ProcessCompletionKind.Completed, "booting\ngot one\nbye\n", "ready on 1\n"), (end.Ended, end.Output, end.Error));
        var never = await Assert.ThrowsAsync<AgentEnvironmentException>(() => server.WaitForOutputAsync("never"));
        Assert.Equal(EnvironmentErrorCodes.CommandEnded, never.Code);
        Assert.Contains("exit code 0", never.Message, StringComparison.Ordinal);

        // It goes on without a reader, and its last words are kept.
        await using var loud = await environment.StartAsync("sh", ["-c", "i=0; while [ $i -lt 20000 ]; do echo \"line $i\"; i=$((i+1)); done; echo done; exec sleep 60"], new() { MaxOutputBytes = 1000 });
        Assert.Equal("done", await loud.WaitForOutputAsync("done").WaitAsync(TimeSpan.FromSeconds(60)));
        var stopped = await loud.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((ProcessCompletionKind.Stopped, null, true), (stopped.Ended, stopped.ExitCode, stopped.Truncated));
        Assert.EndsWith("line 19999\ndone\n", stopped.Output, StringComparison.Ordinal);
        Assert.Equal(1000, stopped.Output.Length);

        await using var missing = await environment.StartAsync("hpd-no-such-program", []);
        Assert.Equal(ProcessCompletionKind.FailedToStart, (await missing.WaitAsync().WaitAsync(TimeSpan.FromSeconds(30))).Ended);
        Assert.Contains("hpd-no-such-program", (await Assert.ThrowsAsync<AgentEnvironmentException>(() => missing.WaitForOutputAsync("ready"))).Message, StringComparison.Ordinal);
    }

    /// <summary>A command that is stopped, and one whose owner is done with it, leave nothing running.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndedCommand_LeavesNothingRunning(bool stop)
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        await using var command = await commands.Processes.StartAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Isolation = commands.Isolation,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "(trap '' HUP; sleep 4; echo late > late.txt) & echo up > up.txt; wait"] },
        });
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); !File.Exists(Path.Combine(Project, "up.txt")); await Task.Delay(50))
            Assert.True(wait.Elapsed < TimeSpan.FromSeconds(30));

        if (stop)
            await command.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill));
        else
            await command.DisposeAsync();

        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(Path.Combine(Project, "late.txt")));
    }

    [SkippableFact]
    public async Task AFolderThatWasNotGranted_CannotBeReachedWithAFileToolOrACommand()
    {
        RequireProvider();
        await using var session = await OpenAsync(TwoFolders());
        var both = await session.ForAgentAsync(new AgentEnvironmentSettings());
        string guide = PathOf(both, "docs", "guide.txt");
        Assert.Contains("docs-content", (await RunAsync(both, $"cat '{guide}'")).Output);

        var one = await session.ForAgentAsync(new AgentEnvironmentSettings
        {
            Files = AgentFileAccess.For([new("project", FolderAccess.ReadWrite)]),
        });

        Assert.DoesNotContain("docs-content", (await RunAsync(one, $"cat '{guide}'; cat '{Docs}/guide.txt'")).Output);
        await RunAsync(one, $"echo changed > '{Docs}/guide.txt'; echo changed > '{guide}'");
        Assert.Equal("docs-content", File.ReadAllText(Path.Combine(Docs, "guide.txt")));
        Assert.Equal("project", Assert.Single(one.Files!.Folders).Id.Value);
        await Assert.ThrowsAnyAsync<Exception>(async () => await one.Files.Store.ReadTextAsync(
            new EnvironmentPath(new EnvironmentFolderId("docs"), "guide.txt"), new EnvironmentTextReadOptions()));
    }

    [SkippableFact]
    public async Task AgentsWithDifferentRights_SeeEachOthersChanges()
    {
        RequireProvider();
        var environment = TwoFolders();
        environment.Sandboxes["second"] = new SandboxDefinition();
        await using var session = await OpenAsync(environment);
        var writer = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var reader = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "second", Files = AgentFileAccess.ReadOnly });

        await RunAsync(writer, $"printf shared > '{PathOf(writer, "project", "shared.txt")}'");

        Assert.Equal("second", reader.Sandbox);
        Assert.Contains("shared", (await RunAsync(reader, $"cat '{PathOf(reader, "project", "shared.txt")}'")).Output);
    }

    [SkippableFact]
    public async Task AgentsWithDifferentRights_DoNotShareTemporaryFiles()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var writer = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var reader = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
        const string path = "\"${TMPDIR:-/tmp}/note\"";

        // On macOS a sandbox cannot be given a /var/tmp of its own, so there only TMPDIR is.
        bool mac = await IsMacAsync(writer);
        string shared = mac ? "" : $"/var/tmp/note-{session.Id}";

        await RunAsync(writer, $"printf secret > {path}{(mac ? "" : $"; printf secret > {shared}")}");

        Assert.Contains("secret", (await RunAsync(writer, $"cat {path}")).Output);
        Assert.DoesNotContain("secret", (await RunAsync(reader, $"cat {path} {shared}")).Output);
    }

    [SkippableFact]
    public async Task ABlockedAgent_CannotConnect_WhenItsSandboxCan()
    {
        RequireProvider();
        var environment = Create(Project, SandboxInternet.All);
        await using var session = await OpenAsync(environment);
        if (!environment.Features[EnvironmentFeatureIds.Internet]!.Facts[EnvironmentFeatureFacts.Modes].Split(' ').Contains("none"))
        {
            Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, await RefusedAsync(session.ForAgentAsync(
                new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked })));
            return;
        }

        var open = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var blocked = await session.ForAgentAsync(new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked });

        if (await IsMacAsync(open))
        {
            using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            string knock = $"nc -z -w 5 127.0.0.1 {((System.Net.IPEndPoint)server.LocalEndpoint).Port} && echo connected";
            Assert.Contains("connected", (await RunAsync(open, knock)).Output);
            Assert.DoesNotContain("connected", (await RunAsync(blocked, knock)).Output);
            return;
        }

        // A route or an interface besides loopback is what a connection needs, so the test needs no server.
        const string interfaces = "tail -n +3 /proc/net/dev | grep -v ' lo:' | wc -l";
        Assert.NotEqual("0", (await RunAsync(open, interfaces)).Output.Trim());
        Assert.Equal("0", (await RunAsync(blocked, interfaces)).Output.Trim());
    }

    [SkippableFact]
    public async Task AProcessThatAsksForMore_IsRefused_UnlessEscapeIsOffered()
    {
        RequireProvider();
        var environment = Create(Project);
        await using var session = await OpenAsync(environment);
        var commands = (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!;
        Assert.Equal(environment.Features.Has(EnvironmentFeatureIds.Escape), commands.EscapeAllowed);
        if (commands.EscapeAllowed)
            return;

        var error = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await commands.Processes.RunAsync(new()
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "true"] },
            Isolation = commands.Isolation with { Network = new NetworkEgressPolicy { Mode = NetworkEgressMode.Unrestricted } },
        }));

        Assert.Equal(EnvironmentErrorCodes.EscapeNotAllowed, error.Code);
    }

    [SkippableFact]
    public async Task AgentsWithTheSameRights_ShareAUnit_AndClosingEndsIt()
    {
        RequireProvider();
        var environment = Create(Project);
        var session = await OpenAsync(environment);
        var first = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var same = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadWrite, Commands = true });
        var other = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
        Assert.Equal(first.Commands!.Target, same.Commands!.Target);
        Assert.NotSame(first.Files!.Store, other.Files!.Store);

        await session.DisposeAsync();

        Assert.Equal(EnvironmentHealthState.Closed, session.Health.State);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await session.ForAgentAsync(new AgentEnvironmentSettings()));
        await using var again = await OpenAsync(environment);
        Assert.NotEqual(session.Id, again.Id);
        Assert.Equal(0, (await RunAsync(await again.ForAgentAsync(new AgentEnvironmentSettings()), "true")).Exit);
    }

    // The rest starts nothing, so it runs everywhere.

    [Fact]
    public async Task SettingsTheEnvironmentCannotMeet_AreRefusedByName()
    {
        var environment = TwoFolders();
        environment.Folders["fixed"] = new FolderDefinition(Directory.CreateDirectory(Path.Combine(Root, "fixed")).FullName) { ReadOnly = true };
        await using var session = await OpenAsync(environment);

        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(session.ForAgentAsync(new() { Sandbox = "gpu" })));
        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(session.ForAgentAsync(
            new() { Files = AgentFileAccess.For([new("missing", FolderAccess.ReadOnly)]) })));
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, await RefusedAsync(session.ForAgentAsync(
            new() { Files = AgentFileAccess.For([new("fixed", FolderAccess.ReadWrite)]) })));
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, await RefusedAsync(session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Default })));
        Assert.Equal(EnvironmentErrorCodes.SettingsInvalid, await RefusedAsync(session.ForAgentAsync(
            new() { Files = AgentFileAccess.None, Commands = true })));
    }

    [Fact]
    public async Task AnAgentWithNeitherFilesNorCommands_StartsNothing()
    {
        await using var session = await OpenAsync(Create(Path.Combine(Root, "does-not-exist")));

        var access = await session.ForAgentAsync(new() { Files = AgentFileAccess.None });

        Assert.Null(access.Files);
        Assert.Null(access.Commands);
    }

    [Fact]
    public void ASingleFolderAndNamedFolders_CannotBeCombined() =>
        Assert.Throws<InvalidOperationException>(() => Create(Project).Folders["docs"] = Docs);

    [Fact]
    public async Task FoldersThatOverlap_AreRefused()
    {
        var environment = TwoFolders();
        environment.Folders["inner"] = Directory.CreateDirectory(Path.Combine(Project, "inner")).FullName;

        var error = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await OpenAsync(environment));

        Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, error.Code);
    }

    [Fact]
    public void WhatWasDeclared_IsKnownBeforeOpening_AndThenFixed()
    {
        var environment = TwoFolders();
        environment.Sandboxes["second"] = new SandboxDefinition();

        Assert.Equal(["docs", "project"], environment.Features[EnvironmentFeatureIds.Files]!.Parts.Select(part => part.Name).Order());
        Assert.Equal(["default", "second"], environment.Features[EnvironmentFeatureIds.Commands]!.Parts.Select(part => part.Name).Order());
        Assert.False(environment.Features.Has(EnvironmentFeatureIds.Desktop));
        Assert.Throws<InvalidOperationException>(() => environment.Sandboxes["late"] = new SandboxDefinition());
    }

    [SkippableFact]
    public async Task ASandbox_IsTheMostAnAgentInItCanHave()
    {
        RequireProvider();
        var environment = TwoFolders();
        environment.Sandboxes["review"] = new SandboxDefinition { Folders = ["project"], ReadOnly = true };
        await using var session = await OpenAsync(environment);

        // It asks for more than the sandbox has, and an application may have put it there.
        var reviewer = await session.ForAgentAsync(new AgentEnvironmentSettings
        {
            Sandbox = "review",
            Files = AgentFileAccess.For([new("project", FolderAccess.ReadWrite), new("docs", FolderAccess.ReadWrite)]),
        });

        Assert.Equal("project", Assert.Single(reviewer.Files!.Folders).Id.Value);
        Assert.Contains("project-content", (await RunAsync(reviewer, $"cat '{PathOf(reviewer, "project", "code.txt")}'")).Output);
        await RunAsync(reviewer, $"echo changed > '{PathOf(reviewer, "project", "code.txt")}'");
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
        var write = await reviewer.Files.Store.WriteTextAsync(
            new EnvironmentPath(new EnvironmentFolderId("project"), "code.txt"), "changed", new EnvironmentWriteCondition());
        Assert.NotEqual(EnvironmentMutationOutcome.Succeeded, write.Outcome);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
        var part = environment.Features[EnvironmentFeatureIds.Commands]!.Parts.Single(sandbox => sandbox.Name == "review");
        Assert.Equal(("project", "readOnly"), (part.Facts[EnvironmentFeatureFacts.Folders], part.Facts[EnvironmentFeatureFacts.Access]));
    }

    [Fact]
    public async Task ASandboxThatNamesAnUnknownFolder_IsRefused()
    {
        var environment = Create(Project);
        environment.Sandboxes["review"] = new SandboxDefinition { Folders = ["docs"] };

        var error = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await OpenAsync(environment));

        Assert.Equal(EnvironmentErrorCodes.PartMissing, error.Code);
    }

    [SkippableFact]
    public async Task ASandboxCreatedLater_WorksBesideTheOthers_UntilItIsDeleted()
    {
        RequireProvider();
        await using var session = await OpenAsync(TwoFolders());
        var manager = Assert.IsAssignableFrom<IEnvironmentManager>(session);
        var first = await session.ForAgentAsync(new AgentEnvironmentSettings());
        await RunAsync(first, "printf mine > \"${TMPDIR:-/tmp}/note\"");
        var inAnna = new AgentEnvironmentSettings { Sandbox = "anna" };
        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(session.ForAgentAsync(inAnna)));

        await manager.CreateAsync("anna", new SandboxDefinition { Folders = ["docs"] });

        Assert.Contains(manager.Features[EnvironmentFeatureIds.Commands]!.Parts, part => part.Name == "anna");
        var anna = await session.ForAgentAsync(inAnna);
        Assert.Equal("docs", Assert.Single(anna.Files!.Folders).Id.Value);
        Assert.DoesNotContain("project-content", (await RunAsync(anna, $"cat '{PathOf(first, "project", "code.txt")}'")).Output);
        Assert.Equal(EnvironmentErrorCodes.PartExists, await RefusedAsync(manager.CreateAsync("anna", new SandboxDefinition())));

        await manager.DeleteAsync(new(EnvironmentPartKinds.Sandbox, "anna"));

        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(session.ForAgentAsync(inAnna)));
        Assert.DoesNotContain(manager.Features[EnvironmentFeatureIds.Commands]!.Parts, part => part.Name == "anna");
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(anna, "true"));
        // The others went on.
        Assert.Equal(first.Commands!.Target, (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!.Target);
        Assert.Contains("mine", (await RunAsync(first, "cat \"${TMPDIR:-/tmp}/note\"")).Output);

        // One with the same name later has nothing of it, and its own rules.
        await manager.CreateAsync("anna", new SandboxDefinition { Folders = ["project"] });
        Assert.Equal("project", Assert.Single((await session.ForAgentAsync(inAnna)).Files!.Folders).Id.Value);
    }

    [SkippableFact]
    public async Task ARestartedSandbox_IsANewOne()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var before = await session.ForAgentAsync(new AgentEnvironmentSettings());
        await RunAsync(before, "printf leftover > \"${TMPDIR:-/tmp}/note\"");

        await ((IEnvironmentManager)session).RestartAsync(new(EnvironmentPartKinds.Sandbox, EnvironmentPartNames.Default));

        var after = await session.ForAgentAsync(new AgentEnvironmentSettings());
        Assert.NotEqual(before.Commands!.Target, after.Commands!.Target);
        Assert.DoesNotContain("leftover", (await RunAsync(after, "cat \"${TMPDIR:-/tmp}/note\"")).Output);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
    }

    [Fact]
    public async Task WhatCodeDeclared_CannotBeDeleted_AndAFolderCannotBeAdded()
    {
        var environment = TwoFolders();
        environment.Sandboxes["second"] = new SandboxDefinition();
        await using var session = await OpenAsync(environment);
        var manager = (IEnvironmentManager)session;

        Assert.Equal(EnvironmentErrorCodes.PartDeclared, await RefusedAsync(manager.DeleteAsync(new(EnvironmentPartKinds.Sandbox, "second"))));
        Assert.Equal(EnvironmentErrorCodes.PartDeclared, await RefusedAsync(manager.DeleteAsync(new(EnvironmentPartKinds.Sandbox, "default"))));
        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(manager.DeleteAsync(new(EnvironmentPartKinds.Sandbox, "other"))));
        Assert.Equal(EnvironmentErrorCodes.PartMissing, await RefusedAsync(
            manager.CreateAsync("anna", new SandboxDefinition { Folders = ["unknown"] })));
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, await RefusedAsync(
            manager.CreateAsync("more", new FolderDefinition(Directory.CreateDirectory(Path.Combine(Root, "more")).FullName))));
    }

    /// <summary>What a tool gets from <see cref="ClockDefinition"/>.</summary>
    private sealed class Clock(string saw, IAgentEnvironmentAccess? place = null) : IAsyncDisposable
    {
        public IAgentEnvironmentAccess Place => place!;
        public string Saw => saw;
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record ClockDefinition : ServiceDefinition<Clock>
    {
        public override string? Feature => "clock";
        public IReadOnlyList<SandboxProcessRequest> Processes { get; init; } = [];

        public override async ValueTask<Clock> StartAsync(IServiceStart start, CancellationToken cancellationToken = default)
        {
            if (Sandbox is null)
                return new Clock(start.Name);
            var access = await start.OpenSandboxAsync(new() { Processes = Processes }, cancellationToken);
            var (_, output) = await RunAsync(access,
                $"cat '{PathOf(access, "docs", "guide.txt")}'; echo changed > '{PathOf(access, "docs", "guide.txt")}'; echo folders {access.Files!.Folders.Count}");
            return new Clock(output, access);
        }
    }

    private static AgentEnvironmentSettings Uses(params string[] services) => new() { Files = AgentFileAccess.None, Services = [.. services] };

    [Fact]
    public async Task AServiceOfTheApplicationsOwn_IsStartedOnce_AndSharedByTheAgentsGivenIt()
    {
        var environment = Create(Project);
        environment.Services["wall"] = new ClockDefinition();
        environment.Services["wrist"] = new ClockDefinition();
        Assert.Equal(["wall", "wrist"], environment.Features[EnvironmentFeatureIds.Services]!.Parts.Select(part => part.Name));
        Assert.Equal(["wall", "wrist"], environment.Features["clock"]!.Parts.Select(part => part.Name));

        Clock clock;
        await using (var session = await OpenAsync(environment))
        {
            Assert.Empty((await session.ForAgentAsync(new() { Files = AgentFileAccess.None })).Services);
            var one = Assert.Single((await session.ForAgentAsync(Uses("wall"))).Services);
            var other = Assert.Single((await session.ForAgentAsync(Uses("wall"))).Services);
            Assert.Equal((typeof(Clock), false, false), (one.Type, one.Opened, await one.IsRunningAsync()));

            clock = Assert.IsType<Clock>(await one.OpenAsync());
            Assert.Same(clock, await other.OpenAsync());
            Assert.Equal(("wall", true, true), (clock.Saw, one.Opened, await one.IsRunningAsync()));
            Assert.Equal(EnvironmentErrorCodes.PartMissing,
                (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await session.ForAgentAsync(Uses("tower")))).Code);
            Assert.False(clock.Disposed);
        }

        Assert.True(clock.Disposed);
    }

    [SkippableFact]
    public async Task AService_WorksInASandboxOfItsOwn_AndHasEndedWhenThatHas()
    {
        RequireProvider();
        var environment = TwoFolders();
        environment.Services["wall"] = new ClockDefinition { Sandbox = new() { Folders = ["docs"], ReadOnly = true } };
        environment.Services["broken"] = new ClockDefinition
        {
            Sandbox = new() { Folders = ["docs"] },
            Processes = [new() { Name = "stops", Command = ["/bin/sh", "-c", "until [ -e \"$TMPDIR/end\" ]; do sleep 0.1; done; exit 1"], Restart = SandboxProcessRestart.Never }],
        };
        await using var session = await OpenAsync(environment);

        var part = Assert.Single((await session.ForAgentAsync(Uses("wall"))).Services);
        var clock = (Clock)await part.OpenAsync();
        Assert.Contains("docs-content", clock.Saw);
        Assert.Contains("folders 1", clock.Saw);
        Assert.Equal("docs-content", File.ReadAllText(Path.Combine(Docs, "guide.txt")));

        await ((IEnvironmentManager)session).RestartAsync(new(EnvironmentPartKinds.Service, "wall"));
        Assert.True(clock.Disposed);
        Assert.False(await part.IsRunningAsync());
        Assert.Equal(EnvironmentErrorCodes.Lost, (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await part.OpenAsync())).Code);
        Assert.NotSame(clock, await Assert.Single((await session.ForAgentAsync(Uses("wall"))).Services).OpenAsync());

        var broken = Assert.Single((await session.ForAgentAsync(Uses("broken"))).Services);
        await RunAsync(((Clock)await broken.OpenAsync()).Place, "touch \"$TMPDIR/end\"");
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); await broken.IsRunningAsync() && wait.Elapsed < TimeSpan.FromSeconds(20);)
            await Task.Delay(50);
        Assert.False(await broken.IsRunningAsync());
    }

    /// <summary>A connection to something elsewhere, which the environment cannot watch.</summary>
    private sealed class Line : IEndingService
    {
        private readonly TaskCompletionSource<string> _ended = new();
        public Task<string> Ended => _ended.Task;
        public void End(string why) => _ended.SetResult(why);
    }

    private sealed record LineDefinition : ServiceDefinition<Line>
    {
        public override ValueTask<Line> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) => new(new Line());
    }

    [Fact]
    public async Task AServiceThatSaysItHasEnded_IsLostToItsRun_AndTheNextGetsANewOne()
    {
        var environment = Create(Project);
        environment.Services["line"] = new LineDefinition();
        await using var session = await OpenAsync(environment);

        var part = Assert.Single((await session.ForAgentAsync(Uses("line"))).Services);
        var line = (Line)await part.OpenAsync();
        Assert.True(await part.IsRunningAsync());
        line.End("The other side hung up.");
        Assert.False(await part.IsRunningAsync());
        Assert.Equal(EnvironmentErrorCodes.Lost, (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await part.OpenAsync())).Code);
        Assert.NotSame(line, await Assert.Single((await session.ForAgentAsync(Uses("line"))).Services).OpenAsync());
    }

    /// <summary>A service whose processes listen at ports, and send back what they get. A file "end" in its temporary folder ends one.</summary>
    protected sealed record EchoDefinition : ServiceDefinition<IServiceSandbox>
    {
        public IReadOnlyList<SandboxProcessRequest> Processes { get; init; } = [];

        public bool UnixSockets { get; init; }
        public IReadOnlyList<string> OwnMachNames { get; init; } = [];

        public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
            start.OpenSandboxAsync(new() { Processes = Processes, UnixSockets = UnixSockets, OwnMachNames = OwnMachNames }, cancellationToken);

        public static SandboxProcessRequest Process(string name, int port, string before = "") => new()
        {
            Name = name,
            Command =
            [
                "/bin/sh", "-c", before +
                """
                (while [ ! -e "$TMPDIR/end" ]; do sleep 0.1; done; rm "$TMPDIR/end"; kill $$) &
                command -v perl > /dev/null || exec nc -lk -s 127.0.0.1 -p "$1" -e /bin/cat
                exec perl -e "$0" "$1"
                """,
                """
                use Socket;
                setpgrp(0, 0); $SIG{TERM} = sub { kill 'KILL', -$$ }; $SIG{CHLD} = 'IGNORE';
                socket(S, PF_INET, SOCK_STREAM, 0); setsockopt(S, SOL_SOCKET, SO_REUSEADDR, 1);
                bind(S, sockaddr_in($ARGV[0], INADDR_LOOPBACK)) or die $!; listen(S, 50);
                while (accept(C, S)) {
                    if (!fork) {
                        while (($n = sysread(C, $b, 65536)) > 0) {
                            for ($o = 0; $o < $n;) { $o += syswrite(C, $b, $n - $o, $o); }
                        }
                        exit;
                    }
                    close C;
                }
                """,
                port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ],
            Ports = [port],
            Restart = SandboxProcessRestart.Never,
        };
    }

    /// <summary>Whether the sandboxes are on Windows. Those in a container are not, wherever the tests run.</summary>
    protected virtual bool CommandsRunOnWindows => OperatingSystem.IsWindows();

    /// <summary>Whether a sandbox has a network of its own that can be reached, so that processes can offer ports.</summary>
    protected virtual bool OffersPorts => OperatingSystem.IsLinux();

    protected static SandboxDefinition EchoSandbox => new() { Folders = [], Internet = SandboxInternet.Blocked };

    protected static async Task<IServiceSandbox> OpenEchoAsync(IEnvironmentSession session, string name = "echo") =>
        (IServiceSandbox)await Assert.Single((await session.ForAgentAsync(Uses(name))).Services).OpenAsync();

    protected static async Task<string> EchoAsync(IServiceSandbox sandbox, int port, string text)
    {
        await using var connection = await sandbox.ConnectAsync(port).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        await connection.WriteAsync(Encoding.UTF8.GetBytes(text));
        byte[] back = new byte[Encoding.UTF8.GetByteCount(text)];
        await connection.ReadExactlyAsync(back).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        return Encoding.UTF8.GetString(back);
    }

    private void RequirePorts()
    {
        RequireProvider();
        Skip.IfNot(OffersPorts, "No processes with ports here.");
    }

    [SkippableFact]
    public async Task AService_ConnectsToThePortsItsProcessesName_AndNobodyElseDoes()
    {
        RequirePorts();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition
        {
            Sandbox = EchoSandbox, Processes = [EchoDefinition.Process("one", 19515), EchoDefinition.Process("two", 19516)],
        };
        await using var session = await OpenAsync(environment);
        var sandbox = await OpenEchoAsync(session);

        // Several at once, in both directions, larger than any buffer on the way.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async number =>
        {
            byte[] sent = System.Security.Cryptography.RandomNumberGenerator.GetBytes(2_000_000 + number), back = new byte[sent.Length];
            await using var connection = await sandbox.ConnectAsync(number % 2 == 0 ? 19515 : 19516);
            var writing = connection.WriteAsync(sent).AsTask();
            await connection.ReadExactlyAsync(back).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
            await writing;
            Assert.True(sent.AsSpan().SequenceEqual(back));
        }));

        Assert.Equal(SandboxErrorCodes.RequestInvalid,
            (await Assert.ThrowsAsync<SandboxRequestException>(async () => await sandbox.ConnectAsync(19517))).Code);
        const string Knock =
            "if command -v perl > /dev/null; then perl -e 'use Socket; socket(S, PF_INET, SOCK_STREAM, 0); print connect(S, sockaddr_in(19515, INADDR_LOOPBACK)) ? \"in\" : \"out\"'; " +
            "else nc 127.0.0.1 19515 < /dev/null 2> /dev/null && printf in || printf out; fi";
        Assert.Equal("out", (await RunAsync(await session.ForAgentAsync(new AgentEnvironmentSettings()), Knock)).Output);
        using var here = new System.Net.Sockets.TcpClient();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(async () => await here.ConnectAsync(System.Net.IPAddress.Loopback, 19515));
    }

    [SkippableFact]
    public async Task AConnection_EndsWithItsProcess_AndComesBackWhenThatDoes()
    {
        RequirePorts();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition { Sandbox = EchoSandbox, Processes = [EchoDefinition.Process("one", 19515)] };
        environment.Services["again"] = new EchoDefinition
        {
            Sandbox = EchoSandbox, Processes = [EchoDefinition.Process("one", 19518) with { Restart = SandboxProcessRestart.Always }],
        };
        await using var session = await OpenAsync(environment);
        IServiceSandbox sandbox = await OpenEchoAsync(session), again = await OpenEchoAsync(session, "again");

        foreach (var (ending, port) in new[] { (sandbox, 19515), (again, 19518) })
        {
            await using var idle = await ending.ConnectAsync(port);
            await RunAsync(ending, "touch \"$TMPDIR/end\"");
            Assert.Equal(0, await idle.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
        }

        for (var wait = System.Diagnostics.Stopwatch.StartNew(); ;)
        {
            try
            {
                Assert.Equal("back", await EchoAsync(again, 19518, "back"));
                break;
            }
            catch (Exception error) when (error is SandboxRequestException or IOException && wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(50);
            }
        }

        Assert.Equal(SandboxErrorCodes.ProcessNotReady,
            (await Assert.ThrowsAsync<SandboxRequestException>(async () => await sandbox.ConnectAsync(19515))).Code);
    }

    [SkippableFact]
    public async Task PortsThatOthersCouldUse_AreRefused()
    {
        RequireProvider();
        var internet = OffersPorts ? SandboxInternet.All : SandboxInternet.Blocked;
        ProvisionedEnvironment environment;
        try { environment = Create(Project, internet); }
        catch (ArgumentException) { throw new SkipException("Every sandbox here has a network of its own."); }
        Skip.If(environment.Internet != internet, "Every sandbox here has a network of its own.");
        environment.Services["echo"] = new EchoDefinition { Sandbox = new() { Folders = [] }, Processes = [EchoDefinition.Process("one", 19519)] };
        await using var session = await OpenAsync(environment);

        Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(() => OpenEchoAsync(session))).Code);
    }

    private static async Task<bool> IsMacAsync(IAgentEnvironmentAccess access) =>
        (await RunAsync(access, "uname")).Output.Trim() == "Darwin";

    /// <summary>A process that sends back what it gets, and ends when its input does.</summary>
    protected SandboxProcessRequest PipeProcess(string name) => new()
    {
        Name = name,
        Command = CommandsRunOnWindows
            ? ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "[Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput())"]
            : ["/bin/sh", "-c", "echo not-in-the-pipe >&2; exec cat"],
        Pipe = true,
        Restart = SandboxProcessRestart.Never,
    };

    [SkippableFact]
    public async Task AService_HasAPipeToItsProcess_WhichEndsWithIt()
    {
        RequireSandbox();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition
        {
            Sandbox = EchoSandbox,
            Processes =
            [
                PipeProcess("one"),
                new()
                {
                    Name = "two",
                    Command = CommandsRunOnWindows ? ["powershell.exe", "-NoProfile", "-Command", "Start-Sleep 60"] : ["/bin/sh", "-c", "sleep 60"],
                },
            ],
        };
        await using var session = await OpenAsync(environment);
        var sandbox = await OpenEchoAsync(session);

        await using var pipe = sandbox.OpenPipe("one");
        foreach (string refused in new[] { "one", "two", "three" })
            Assert.Equal(SandboxErrorCodes.RequestInvalid, Assert.Throws<SandboxRequestException>(() => sandbox.OpenPipe(refused)).Code);
        byte[] answer = new byte[2];
        await pipe.WriteAsync("hi"u8.ToArray());
        await pipe.ReadExactlyAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("hi"u8.ToArray(), answer);

        // Larger than any buffer on the way.
        byte[] sent = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3_000_001), back = new byte[sent.Length];
        var writing = pipe.WriteAsync(sent).AsTask();
        await pipe.ReadExactlyAsync(back).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        await writing;
        Assert.True(sent.AsSpan().SequenceEqual(back));

        await session.DisposeAsync();
        Assert.Equal(0, await pipe.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
        await Assert.ThrowsAsync<IOException>(async () => await pipe.WriteAsync(new byte[1]));
    }

    [SkippableFact]
    public async Task TheApplicationsVariables_ReachNeitherCommandsNorServices()
    {
        RequireSandbox();
        string key = $"HPD_TEST_{Guid.NewGuid():N}";
        System.Environment.SetEnvironmentVariable(key, "of-the-application");
        try
        {
            var environment = Create(Project);
            environment.Services["echo"] = new EchoDefinition
            {
                Sandbox = EchoSandbox,
                Processes =
                [
                    PipeProcess("one") with
                    {
                        Command = CommandsRunOnWindows
                            ? ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", $"\"$env:OWN [$env:{key}]\"; [Console]::In.ReadLine()"]
                            : ["/bin/sh", "-c", $"echo \"$OWN [${key}]\"; read -r line"],
                        Environment = new Dictionary<string, string> { ["OWN"] = "of-the-service" },
                    },
                ],
            };
            await using var session = await OpenAsync(environment);
            await using var pipe = (await OpenEchoAsync(session)).OpenPipe("one");
            using var output = new StreamReader(pipe);
            Assert.Equal("of-the-service []", await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));

            var commands = (await session.ForAgentAsync(new())).Commands!;
            var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
            {
                Target = commands.Target,
                Command = new ProcessCommandSpec
                {
                    FileName = CommandsRunOnWindows ? "powershell.exe" : "/bin/sh",
                    Arguments = CommandsRunOnWindows
                        ? ["-NoProfile", "-NonInteractive", "-Command", $"\"$env:OWN [$env:{key}]\""]
                        : ["-c", $"echo \"$OWN [${key}]\""],
                    Environment = new Dictionary<string, string?> { ["OWN"] = "of-the-command" },
                },
                Isolation = commands.Isolation,
            });
            Assert.Equal("of-the-command []", Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
        }
        finally { System.Environment.SetEnvironmentVariable(key, null); }
    }

    private static AgentCompanionRequest ShellCompanion(string script) => new() { Name = "helper", Command = ["/bin/sh", "-c", script] };

    /// <summary>Sends a line to a companion and reads one.</summary>
    private static async Task<string> AskAsync(IAgentCompanion companion, string line = "")
    {
        await companion.Pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        var answer = new List<byte>();
        byte[] next = new byte[1];
        while (await companion.Pipe.ReadAsync(next).AsTask().WaitAsync(TimeSpan.FromSeconds(30)) == 1 && next[0] != '\n')
            answer.Add(next[0]);
        return Encoding.UTF8.GetString([.. answer]);
    }

    private static async Task<string> EndOfAsync(IAgentCompanion companion)
    {
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(30); await Task.Delay(50))
        {
            if (await companion.FindEndAsync() is { } reason)
                return reason;
        }

        return "it still runs";
    }

    private const string Answers = "while read -r line; do eval \"$line\"; done";

    [SkippableFact]
    public async Task ACompanion_HasTheFoldersOfItsAgent_AndNoMore()
    {
        RequireProvider();
        var environment = TwoFolders();
        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Companions));
        await using var session = await OpenAsync(environment);
        var settings = new AgentEnvironmentSettings { Files = AgentFileAccess.For([new("project", FolderAccess.ReadOnly)]) };
        var access = await session.ForAgentAsync(settings);

        await using var companion = await ((IAgentCompanionHost)session).StartCompanionAsync(settings, ShellCompanion(Answers));

        Assert.Equal("project-content", await AskAsync(companion, "cat code.txt; echo"));
        Assert.Equal("refused", await AskAsync(companion, "touch made.txt 2>/dev/null && echo made || echo refused"));
        Assert.Equal("hidden", await AskAsync(companion, $"cat '{Path.Combine(Docs, "guide.txt")}' /workspaces/docs/guide.txt 2>/dev/null | grep -q docs && echo seen || echo hidden"));
        Assert.Equal("home", await AskAsync(companion, "echo kept > \"$HOME/file\" && test -s \"$HOME/file\" && echo home"));
        Assert.Null(await companion.FindEndAsync());

        // The same settings, and still not the same sandbox.
        Assert.Equal((0, "apart\n"), await RunAsync(access, "test -e /tmp/file && echo together || echo apart"));
    }

    [SkippableFact]
    public async Task ACompanion_HasItsOwnVariables_WhichNobodyElseSees()
    {
        RequireProvider();
        string key = $"HPD_TEST_{Guid.NewGuid():N}";
        System.Environment.SetEnvironmentVariable(key, "of-the-application");
        try
        {
            await using var session = await OpenAsync(Create(Project));
            var access = await session.ForAgentAsync(new());
            await using var companion = await ((IAgentCompanionHost)session).StartCompanionAsync(
                new(), ShellCompanion(Answers) with { Environment = new Dictionary<string, string> { ["TOKEN"] = "of-the-companion" } });

            Assert.Equal("of-the-companion none", await AskAsync(companion, $"echo \"$TOKEN ${{{key}:-none}}\""));
            Assert.NotEqual("", await AskAsync(companion, "echo \"$PATH\""));

            var (_, seen) = await RunAsync(access,
                "cat /proc/[0-9]*/environ /proc/[0-9]*/cmdline 2>/dev/null | tr '\\0' '\\n'; ps axeww -o command 2>/dev/null; env");
            Assert.DoesNotContain("of-the-companion", seen);
        }
        finally { System.Environment.SetEnvironmentVariable(key, null); }
    }

    [SkippableFact]
    public async Task ACompanion_WorksForAnAgentWithoutCommands_AndWithoutFiles()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var host = (IAgentCompanionHost)session;

        await using (var companion = await host.StartCompanionAsync(new() { Commands = false }, ShellCompanion(Answers)))
            Assert.Equal("project-content", await AskAsync(companion, "cat code.txt; echo"));
        await using (var companion = await host.StartCompanionAsync(new() { Files = AgentFileAccess.None }, ShellCompanion(Answers)))
            Assert.Equal("works", await AskAsync(companion, "echo works"));
    }

    [SkippableFact]
    public async Task ACompanion_SaysWhyItEnded()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var host = (IAgentCompanionHost)session;

        await using (var companion = await host.StartCompanionAsync(new(), ShellCompanion("read -r line; echo 'no such account' >&2; exit 3")))
        {
            Assert.Equal("", await AskAsync(companion));
            string reason = Assert.IsType<string>(await companion.FindEndAsync());
            Assert.Contains("code 3", reason);
            Assert.Contains("no such account", reason);
            await companion.DisposeAsync();
            Assert.Equal(reason, await companion.FindEndAsync());
        }

        // Whether it was started at all is known at once or a moment later.
        string missing;
        try
        {
            await using var companion = await host.StartCompanionAsync(new(), new() { Name = "helper", Command = ["hpd-no-such-program"] });
            missing = await EndOfAsync(companion);
        }
        catch (AgentEnvironmentException refused)
        {
            Assert.Equal(EnvironmentErrorCodes.CompanionFailed, refused.Code);
            missing = refused.Message;
        }

        Assert.Contains("hpd-no-such-program", missing);
    }

    [SkippableFact]
    public async Task ACompanion_EndsWithItsSandbox_AndWithTheEnvironment()
    {
        RequireProvider();
        var environment = Create(Project);
        environment.Sandboxes["locked"] = new() { ReadOnly = true };
        await using var session = await OpenAsync(environment);
        var host = (IAgentCompanionHost)session;
        await using var locked = await host.StartCompanionAsync(new() { Sandbox = "locked" }, ShellCompanion(Answers));
        await using var other = await host.StartCompanionAsync(new(), ShellCompanion(Answers));
        Assert.Equal("refused", await AskAsync(locked, "touch made.txt 2>/dev/null && echo made || echo refused"));

        await ((IEnvironmentManager)session).RestartAsync(new(EnvironmentPartKinds.Sandbox, "locked"));
        Assert.Equal(0, await locked.Pipe.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.NotNull(await locked.FindEndAsync());
        Assert.Equal("works", await AskAsync(other, "echo works"));

        await session.DisposeAsync();
        Assert.NotNull(await other.FindEndAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await host.StartCompanionAsync(new(), ShellCompanion(Answers)));
    }

    [SkippableFact]
    public async Task AProcessThatStartsAgain_HasANewPipe()
    {
        RequireSandbox();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition
        {
            Sandbox = EchoSandbox, Processes = [PipeProcess("one") with { Restart = SandboxProcessRestart.Always }],
        };
        await using var session = await OpenAsync(environment);
        var sandbox = await OpenEchoAsync(session);
        await sandbox.OpenPipe("one").DisposeAsync();

        Stream? pipe = null;
        for (var wait = System.Diagnostics.Stopwatch.StartNew(); pipe is null;)
        {
            try { pipe = sandbox.OpenPipe("one"); }
            catch (SandboxRequestException) when (wait.Elapsed < TimeSpan.FromSeconds(30)) { await Task.Delay(50); }
        }

        byte[] answer = new byte[5];
        await pipe.WriteAsync("again"u8.ToArray());
        await pipe.ReadExactlyAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("again"u8.ToArray(), answer);
        await pipe.DisposeAsync();
    }

    [Fact]
    public async Task AService_CanBeCreatedLater_AndDeleted()
    {
        var environment = Create(Project);
        environment.Services["wall"] = new ClockDefinition();
        await using var session = await OpenAsync(environment);
        var manager = (IEnvironmentManager)session;

        await manager.CreateAsync("wrist", new ClockDefinition());
        var clock = (Clock)await Assert.Single((await session.ForAgentAsync(Uses("wrist"))).Services).OpenAsync();
        await manager.DeleteAsync(new(EnvironmentPartKinds.Service, "wrist"));

        Assert.True(clock.Disposed);
        Assert.Equal(["wall"], manager.Features["clock"]!.Parts.Select(part => part.Name));
        Assert.Equal(EnvironmentErrorCodes.PartDeclared, (await Assert.ThrowsAsync<AgentEnvironmentException>(
            async () => await manager.DeleteAsync(new(EnvironmentPartKinds.Service, "wall")))).Code);
        Assert.Equal(EnvironmentErrorCodes.PartExists, (await Assert.ThrowsAsync<AgentEnvironmentException>(
            async () => await manager.CreateAsync("wall", new ClockDefinition()))).Code);
    }

    [SkippableFact]
    public async Task AServiceWhoseSandboxNamesAFolderNobodyHas_IsRefused()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));

        Assert.Equal(EnvironmentErrorCodes.PartMissing, (await Assert.ThrowsAsync<AgentEnvironmentException>(
            async () => await ((IEnvironmentManager)session).CreateAsync(
                "tower", new ClockDefinition { Sandbox = new() { Folders = ["attic"] } }))).Code);
    }
}
