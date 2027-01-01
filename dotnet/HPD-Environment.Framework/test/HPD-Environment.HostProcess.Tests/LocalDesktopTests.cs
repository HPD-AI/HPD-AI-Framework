namespace HPD.Environment.HostProcess.Tests;

using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>Desktops of <see cref="LocalEnvironment"/>, on real ones where this machine has the parts of one.</summary>
public sealed class LocalDesktopTests : IDisposable
{
    private static readonly AgentEnvironmentSettings Qa = new() { Desktop = AgentDesktopChoice.Named("qa") };

    // Not under /tmp: a desktop has a private one.
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "desktops", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static ValueTask<IEnvironmentSession> OpenAsync(IAgentEnvironment environment) =>
        environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "desktops" });

    private static void RequireDesktop() => Skip.IfNot(
        OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && File.Exists("/usr/bin/Xvfb") && File.Exists("/usr/bin/xprop") &&
        File.Exists("/usr/bin/openbox") && File.Exists("/usr/libexec/at-spi2-registryd"), "Needs Linux with the parts of a desktop.");

    private static async Task<string> ShellAsync(IOpenDesktop desktop, string script, params (string Name, string? Value)[] environment)
    {
        await using var process = await desktop.StartClientAsync(new DesktopClient("/bin/sh")
        {
            Arguments = ["-c", script],
            Environment = environment.ToDictionary(variable => variable.Name, variable => variable.Value),
        });
        await process.CloseStdinAsync();
        var output = new StringBuilder();
        await foreach (var chunk in process.ReadOutputAsync())
            output.Append(Encoding.UTF8.GetString(chunk.Bytes.Span));
        await process.WaitAsync();
        return output.ToString().Trim();
    }

    [Fact]
    public void WhatADesktopHereCannotHave_IsRefusedWhenItIsDeclared()
    {
        var environment = new LocalEnvironment();
        string? account = OperatingSystem.IsMacOS() ? "agent" : null;
        void Refused(DesktopDefinition desktop) => Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
            Assert.Throws<AgentEnvironmentException>(() => environment.Desktops["qa"] = desktop).Code);

        if (!OperatingSystem.IsLinux())
            Refused(new() { Account = account, Screen = new(800, 600) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new DesktopScreen(800, 100));
        Refused(OperatingSystem.IsMacOS() ? new() : new() { Account = "agent" });
        Assert.Throws<ArgumentException>(() => environment.Desktops["qa"] = new() { Account = account, Apps = [new("a", ["x"]), new("a", ["y"])] });
        Assert.Throws<ArgumentException>(() => environment.Desktops["qa"] = new() { Account = account, Apps = [new("a", [])] });
    }

    [SkippableFact]
    public void AFolderADesktopNames_MustExist_WheneverItIsDeclared()
    {
        Skip.If(OperatingSystem.IsMacOS(), "A desktop there needs an account.");
        var environment = new LocalEnvironment { Desktops = { ["qa"] = new() { Folders = ["docs"] } } };
        Assert.Equal(EnvironmentErrorCodes.PartMissing, Assert.Throws<AgentEnvironmentException>(() => environment.Features).Code);

        environment = new LocalEnvironment { Desktops = { ["qa"] = new() { Folders = ["docs"], Apps = [new("editor", ["gedit"])] } } };
        environment.Folders["docs"] = Folder("docs");
        environment.Folders["project"] = Folder("project");
        var part = Assert.Single(environment.Features[EnvironmentFeatureIds.Desktop]!.Parts);
        Assert.Equal("qa", part.Name);
        Assert.Equal("docs", part.Facts[EnvironmentFeatureFacts.Folders]);
        Assert.Equal("editor", part.Facts[EnvironmentFeatureFacts.Apps]);
        Assert.Equal("none", part.Facts[EnvironmentFeatureFacts.Internet]);
        Assert.Equal(OperatingSystem.IsLinux() ? "confined" : "unconfined", part.Facts[EnvironmentFeatureFacts.Clients]);
        Assert.Throws<InvalidOperationException>(() => environment.Desktops["later"] = new());
    }

    [SkippableFact]
    public async Task AnAgentGetsADesktopOnlyWhenItAsks_AndNoneIsStarted()
    {
        Skip.If(OperatingSystem.IsMacOS());
        await using var session = await OpenAsync(new LocalEnvironment { Desktops = { ["qa"] = new() } });
        var nothing = new AgentEnvironmentSettings { Commands = false };

        Assert.Null((await session.ForAgentAsync(nothing)).Desktop);
        var granted = (await session.ForAgentAsync(nothing with { Desktop = AgentDesktopChoice.Named("qa") })).Desktop!;
        Assert.Equal("qa", granted.Name);
        Assert.Null(granted.Opened);
        Assert.Null(granted.Running);
        var missing = await Assert.ThrowsAsync<AgentEnvironmentException>(async () =>
            await session.ForAgentAsync(nothing with { Desktop = AgentDesktopChoice.Default }));
        Assert.Equal(EnvironmentErrorCodes.PartMissing, missing.Code);
        Assert.Contains("qa", missing.Message);
    }

    [SkippableFact]
    public async Task ALimitOnFiles_IsRefusedWithADesktopThatHasMore()
    {
        Skip.If(OperatingSystem.IsMacOS());
        var environment = new LocalEnvironment { Desktops = { ["qa"] = new(), ["bare"] = new() { Folders = [] } } };
        environment.Folders["project"] = Folder("project");
        await using var session = await OpenAsync(environment);
        var limited = new AgentEnvironmentSettings { Commands = false, Files = AgentFileAccess.None };

        var refused = await Assert.ThrowsAsync<AgentEnvironmentException>(async () =>
            await session.ForAgentAsync(limited with { Desktop = AgentDesktopChoice.Named("qa") }));
        Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, refused.Code);
        Assert.NotNull((await session.ForAgentAsync(limited with { Desktop = AgentDesktopChoice.Named("bare") })).Desktop);
    }

    [Fact]
    public void AnAccount_IsHeldByOneDesktopAtATime()
    {
        using (LocalDesktops.ClaimAccount("agent", _root))
        {
            Assert.Equal(EnvironmentErrorCodes.DesktopInUse,
                Assert.Throws<AgentEnvironmentException>(() => LocalDesktops.ClaimAccount("agent", _root)).Code);
            LocalDesktops.ClaimAccount("other", _root).Dispose();
        }

        LocalDesktops.ClaimAccount("agent", _root).Dispose();
    }

    [SkippableFact]
    public async Task AgentsShareADesktop_WithItsFoldersAndApps()
    {
        RequireDesktop();
        string project = Folder("project"), secret = Folder("secret");
        File.WriteAllText(Path.Combine(secret, "key"), "hidden");
        var environment = new LocalEnvironment
        {
            Desktops =
            {
                ["qa"] = new()
                {
                    Folders = ["project"],
                    Apps =
                    [
                        new("first", ["/bin/sh", "-c", "echo $HOME > \"$1\"; exec sleep 600", "sh", Path.Combine(project, "it's first")]) { StartWithDesktop = true },
                        new("second", ["/bin/sh", "-c", $"echo $DISPLAY > {project}/second; exec sleep 600"]),
                    ],
                },
            },
        };
        environment.Folders["project"] = project;
        environment.Folders["secret"] = secret;
        await using var session = await OpenAsync(environment);

        var one = await (await session.ForAgentAsync(Qa)).Desktop!.OpenAsync();
        var two = await (await session.ForAgentAsync(Qa with { Commands = false })).Desktop!.OpenAsync();

        Assert.Same(one, two);
        var idle = (await session.ForAgentAsync(Qa)).Desktop!;
        Assert.Null(idle.Opened);
        Assert.Same(one, idle.Running);
        Assert.Equal([project], one.Folders);
        Assert.Contains("window id", await ShellAsync(one, "xprop -root _NET_SUPPORTING_WM_CHECK"));
        // Each app has shared memory of its own, whose numbers the display would take for another app's.
        Assert.Equal("RENDER", await ShellAsync(one, "xprop -root > /dev/null && xdpyinfo | grep -o -w -e RENDER -e MIT-SHM"));
        await WaitForAsync(Path.Combine(project, "it's first"), one.Home!);
        Assert.False(File.Exists(Path.Combine(project, "second")));
        Assert.Equal("[\"a:b\"] :99", await ShellAsync(one, "echo $HPD_TOLD $DISPLAY", ("HPD_TOLD", "[\"a:b\"]")));
        using var turn = new CancellationTokenSource();
        await using (var app = await one.StartAppAsync("second", turn.Token))
        {
            await WaitForAsync(Path.Combine(project, "second"), ":99");
            await turn.CancelAsync();
            await Task.Delay(200);
            Assert.False(app.WaitAsync().IsCompleted);
        }

        Assert.Equal("hidden", await ShellAsync(one, $"test -e {secret}/key && echo visible || echo hidden"));
        Assert.Equal(EnvironmentErrorCodes.PartMissing,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await one.StartAppAsync("third"))).Code);
    }

    [SkippableFact]
    public async Task TwoDesktops_RunAtOnce_AndDoNotSeeEachOther()
    {
        RequireDesktop();
        await using var session = await OpenAsync(new LocalEnvironment
        {
            Desktops = { ["qa"] = new(), ["other"] = new() { WindowManager = false, Screen = new(800, 600) } },
        });

        var opened = await Task.WhenAll(
            (await session.ForAgentAsync(Qa)).Desktop!.OpenAsync().AsTask(),
            (await session.ForAgentAsync(Qa with { Desktop = AgentDesktopChoice.Named("other") })).Desktop!.OpenAsync().AsTask());

        Assert.NotEqual(opened[0].Id, opened[1].Id);
        await ShellAsync(opened[0], "xprop -root -f HPD_MARK 8s -set HPD_MARK here");
        Assert.Contains("here", await ShellAsync(opened[0], "xprop -root HPD_MARK"));
        Assert.DoesNotContain("here", await ShellAsync(opened[1], "xprop -root HPD_MARK"));
        Assert.Contains("Width: 1280", await ShellAsync(opened[0], "xwininfo -root"));
        Assert.Contains("Width: 800", await ShellAsync(opened[1], "xwininfo -root"));
        Assert.DoesNotContain("window id", await ShellAsync(opened[1], "xprop -root _NET_SUPPORTING_WM_CHECK"));
    }

    [SkippableFact]
    public async Task ADesktopThatEnded_IsLostToTheRunThatUsedIt_AndReplacedForTheNext()
    {
        RequireDesktop();
        await using var session = await OpenAsync(new LocalEnvironment { Desktops = { ["qa"] = new() } });
        var access = (await session.ForAgentAsync(Qa)).Desktop!;
        var first = await access.OpenAsync();
        var shared = await first.AttachAsync((_, _) => ValueTask.FromResult(new Shared()));

        await ((OpenDesktop)first).Sandbox.StopProcessesAsync();

        Assert.False(await first.IsRunningAsync());
        Assert.Equal(EnvironmentErrorCodes.Lost,
            (await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await access.OpenAsync())).Code);
        Assert.True(shared.Disposed);
        var next = await (await session.ForAgentAsync(Qa)).Desktop!.OpenAsync();
        Assert.NotEqual(first.Id, next.Id);
        Assert.True(await next.IsRunningAsync());
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
    }

    [SkippableFact]
    public async Task WhatIsAttached_IsOneForAll_AndEndsBeforeTheDesktop()
    {
        RequireDesktop();
        var session = await OpenAsync(new LocalEnvironment { Desktops = { ["qa"] = new() } });
        var desktop = await (await session.ForAgentAsync(Qa)).Desktop!.OpenAsync();
        int made = 0;
        var begun = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        async ValueTask<Shared> Create(IOpenDesktop on, CancellationToken cancellationToken)
        {
            Assert.Same(desktop, on);
            Interlocked.Increment(ref made);
            begun.TrySetResult();
            await finish.Task.WaitAsync(cancellationToken);
            var process = await on.StartClientAsync(new DesktopClient("/bin/cat"), cancellationToken);
            return new Shared
            {
                End = async () =>
                {
                    await Task.Delay(200);
                    Assert.False(process.WaitAsync().IsCompleted);
                    await process.DisposeAsync();
                },
            };
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await desktop.AttachAsync<Shared>((_, _) => throw new InvalidOperationException("The first try fails.")));
        using var impatient = new CancellationTokenSource();
        var first = desktop.AttachAsync(Create, impatient.Token).AsTask();
        await begun.Task;
        var second = desktop.AttachAsync(Create).AsTask();
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        finish.SetResult();
        var shared = await second;
        Assert.Equal(1, made);

        // One that is still being made when the desktop closes is told to stop, and waited for.
        var starting = new TaskCompletionSource();
        var late = desktop.AttachAsync(async (_, closing) =>
        {
            starting.SetResult();
            await Task.Delay(Timeout.Infinite, closing).ContinueWith(_ => { }, TaskScheduler.Default);
            return new Late();
        }).AsTask();
        await starting.Task;
        await session.DisposeAsync();

        Assert.True((await late).Disposed);
        Assert.True(shared.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await desktop.AttachAsync(Create));
    }

    private static async Task WaitForAsync(string file, string text)
    {
        for (var until = DateTime.UtcNow.AddSeconds(15); !File.Exists(file) || File.ReadAllText(file).Trim() != text; await Task.Delay(50))
            Assert.True(DateTime.UtcNow < until, $"{file} never said '{text}'.");
    }

    private class Shared : IAsyncDisposable
    {
        internal Func<Task>? End { get; init; }
        internal bool Disposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            if (End is { } end)
                await end();
            Disposed = true;
        }
    }

    private sealed class Late : Shared;
}
