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
    }

    protected string Root { get; }
    protected string Project { get; }
    protected string Docs { get; }

    /// <summary>Skips the test where the provider cannot run.</summary>
    protected abstract void RequireProvider();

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
        access.Files!.Paths.ToExecutionPath(new WorkspacePath(new WorkspaceRootId(folder), file)).Value;

    private static async Task<string> RefusedAsync(ValueTask<IAgentEnvironmentAccess> access) =>
        (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await access)).Code;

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
            new WorkspacePath(new WorkspaceRootId(EnvironmentPartNames.Default), "made.txt"), new WorkspaceTextReadOptions());
        Assert.Contains("made", read!.Content);
        var found = await access.Files.Store.SearchTextAsync(new WorkspaceSearchRequest
        {
            Root = new WorkspacePath(new WorkspaceRootId(EnvironmentPartNames.Default), ""),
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
            var found = await files.Store.SearchTextAsync(new WorkspaceSearchRequest
            {
                Root = new WorkspacePath(new WorkspaceRootId(EnvironmentPartNames.Default), start),
                Query = "needle",
                IncludeHidden = true,
            });
            Assert.True(found.Results.Count == 1, $"From '{start}': {found.Status} {found.Message}");
            Assert.Equal("src/.hidden/deep.txt", found.Results[0].Path.RelativePath);
        }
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
                new WorkspacePath(new WorkspaceRootId(EnvironmentPartNames.Default), "code.txt"), "changed", new WorkspaceWriteCondition());
            Assert.NotEqual(WorkspaceMutationOutcome.Succeeded, write.Outcome);
        }
        catch (UnauthorizedAccessException) { }

        Assert.Contains("project-content", output);
        Assert.NotEqual(0, exit);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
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
            new WorkspacePath(new WorkspaceRootId("docs"), "guide.txt"), new WorkspaceTextReadOptions()));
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

        await RunAsync(writer, $"printf secret > {path}; printf secret > /var/tmp/note-{session.Id}");

        Assert.Contains("secret", (await RunAsync(writer, $"cat {path}")).Output);
        Assert.DoesNotContain("secret", (await RunAsync(reader, $"cat {path} /var/tmp/note-{session.Id}")).Output);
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
        Assert.Equal(EnvironmentErrorCodes.FeatureMissing, await RefusedAsync(session.ForAgentAsync(new() { Desktop = AgentPartChoice.Default })));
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
}
