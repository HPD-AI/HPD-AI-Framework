using HPD.Environment.Sandboxing.Platforms.Linux;
using HPD.Environment.Sandboxing.Security;
using Xunit;

namespace HPD.Environment.Sandboxing.Tests.Platforms.Linux;

public class BubblewrapBuilderTests
{
    [Fact]
    public void Build_IncludesNewSession()
    {
        var builder = new BubblewrapBuilder();
        var cmd = builder.GetArguments();

        Assert.Contains("--new-session", cmd);
    }

    [Fact]
    public void Build_IncludesDieWithParent()
    {
        var builder = new BubblewrapBuilder();
        var cmd = builder.GetArguments();

        Assert.Contains("--die-with-parent", cmd);
    }

    [Fact]
    public void BuildCommand_KeepsEveryArgumentAsItIs()
    {
        var command = new BubblewrapBuilder("/opt/bwrap").BuildCommand(["node", "script.js", "safe; touch /tmp/pwned"]);

        Assert.Equal("/opt/bwrap", command.FileName);
        Assert.Equal(["--", "node", "script.js", "safe; touch /tmp/pwned"], command.ArgumentList.TakeLast(4));
    }


    [Fact]
    public void WithReadOnlyRoot_AddsRoBind()
    {
        var builder = new BubblewrapBuilder();
        builder.WithReadOnlyRoot();
        var cmd = builder.GetArguments();

        Assert.Contains("--ro-bind", cmd);
        Assert.Contains("/", cmd);
    }

    [Fact]
    public void WithWritablePath_AddsBindMount()
    {
        // Use a path that exists on any system (temp directory)
        var existingPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var builder = new BubblewrapBuilder();
        builder.WithWritablePath(existingPath);
        var cmd = builder.GetArguments();

        Assert.Contains("--bind", cmd);
        // The path gets normalized and quoted
        Assert.Contains(PathNormalizer.Normalize(existingPath), cmd);
    }

    [Fact]
    public void WithTmpfs_AddsTmpfsMount()
    {
        var builder = new BubblewrapBuilder();
        builder.WithTmpfs("/tmp");
        var cmd = builder.GetArguments();

        Assert.Contains("--tmpfs", cmd);
        Assert.Contains("/tmp", cmd);
    }

    [Fact]
    public void WithAllowedReadPath_AddsReadOnlyBindMount()
    {
        var existingPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var builder = new BubblewrapBuilder();
        builder.WithAllowedReadPath(existingPath);
        var cmd = builder.GetArguments();

        Assert.Contains("--ro-bind", cmd);
        Assert.Contains(PathNormalizer.Normalize(existingPath), cmd);
    }

    [Fact]
    public void WithAllowedReadPath_AfterDeniedReadPath_RebindsAllowPathAfterTmpfs()
    {
        using var tempRoot = new TempDirectory();
        var denied = Path.Combine(tempRoot.Path, "secret");
        var allowed = Path.Combine(denied, "public");
        Directory.CreateDirectory(allowed);

        var builder = new BubblewrapBuilder();
        builder.WithDeniedReadPath(denied);
        builder.WithAllowedReadPath(allowed);
        var args = builder.GetArguments();

        var tmpfsIndex = args.Select((arg, index) => (arg, index))
            .First(item => item.arg == "--tmpfs")
            .index;
        var normalizedAllowed = PathNormalizer.Normalize(allowed);
        var allowedIndex = args.Select((arg, index) => (arg, index))
            .Last(item => item.arg == normalizedAllowed)
            .index;

        Assert.True(tmpfsIndex >= 0);
        Assert.True(allowedIndex > tmpfsIndex);
    }

    [Fact]
    public void WithDeniedReadPath_Root_DoesNotTmpfsRoot()
    {
        var builder = new BubblewrapBuilder();
        builder.WithDeniedReadPath("/");
        var args = builder.GetArguments();

        Assert.DoesNotContain(args.Select((arg, index) => (arg, index)), item =>
            item.arg == "--tmpfs" &&
            item.index + 1 < args.Count &&
            args[item.index + 1] == "/");
    }

    [Fact]
    public void WithDeniedReadPaths_UnmatchedGlob_StoresFilesystemWarning()
    {
        using var tempRoot = new TempDirectory();
        var builder = new BubblewrapBuilder();
        builder.WithDeniedReadPaths([Path.Combine(tempRoot.Path, "**", "*.missing")]);

        Assert.Contains(builder.GetFilesystemWarnings(), warning =>
            warning.Contains("did not match", StringComparison.Ordinal));
    }

    [Fact]
    public void WithFilesystemPlan_AppliesWriteDenyAfterAllowRead()
    {
        using var tempRoot = new TempDirectory();
        var workspace = Path.Combine(tempRoot.Path, "workspace");
        var output = Path.Combine(workspace, "output");
        var allowed = Path.Combine(workspace, "public");
        var deniedWrite = Path.Combine(output, ".npmrc");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(allowed);
        File.WriteAllText(deniedWrite, "blocked");

        var builder = new BubblewrapBuilder();
        builder.WithFilesystemPlan(
            allowWritePaths: [output],
            denyReadPaths: [workspace],
            allowReadPaths: [allowed],
            denyWritePaths: [deniedWrite]);
        var args = builder.GetArguments();

        var allowReadIndex = LastIndexOfArg(args, PathNormalizer.Normalize(allowed));
        var writeDenyIndex = LastIndexOfArg(args, PathNormalizer.Normalize(deniedWrite));

        Assert.True(allowReadIndex >= 0);
        Assert.True(writeDenyIndex > allowReadIndex);
    }

    [Fact]
    public void WithNetworkIsolation_AddsUnshareNet()
    {
        var builder = new BubblewrapBuilder();
        builder.WithNetworkIsolation();
        var cmd = builder.GetArguments();

        Assert.Contains("--unshare-net", cmd);
    }

    [Fact]
    public void WithPidIsolation_AddsUnsharePid()
    {
        var builder = new BubblewrapBuilder();
        builder.WithPidIsolation();
        var cmd = builder.GetArguments();

        Assert.Contains("--unshare-pid", cmd);
        Assert.Contains("--proc", cmd);
    }

    [Fact]
    public void WithPidIsolation_InAContainer_ShowsItsProcReadOnly()
    {
        var args = new BubblewrapBuilder().WithPidIsolation(freshProc: false).GetArguments();

        Assert.Contains("--unshare-pid", args);
        Assert.DoesNotContain("--proc", args);
        Assert.Contains("--ro-bind /proc /proc", string.Join(' ', args));
    }

    [Fact]
    public void WithSurroundingProcesses_KeepsTheirIdsAndTheirProc()
    {
        var args = new BubblewrapBuilder().WithSurroundingProcesses().GetArguments();

        Assert.DoesNotContain("--unshare-pid", args);
        Assert.DoesNotContain("--as-pid-1", args);
        Assert.Contains("--ro-bind /proc /proc", string.Join(' ', args));
    }

    [Fact]
    public void WithHostNameIsolation_AddsUnshareUts() =>
        Assert.Contains("--unshare-uts", new BubblewrapBuilder().WithHostNameIsolation().GetArguments());

    [Fact]
    public void WithSharedMemoryIsolation_AddsUnshareIpc() =>
        Assert.Contains("--unshare-ipc", new BubblewrapBuilder().WithSharedMemoryIsolation().GetArguments());

    [Fact]
    public void WithDevices_AddsDevMount()
    {
        var builder = new BubblewrapBuilder();
        builder.WithDevices();
        var cmd = builder.GetArguments();

        Assert.Contains("--dev", cmd);
        Assert.Contains("/dev", cmd);
    }

    [Fact]
    public void WithEnvironmentVariable_AddsSetsEnv()
    {
        var builder = new BubblewrapBuilder();
        builder.WithEnvironmentVariable("TEST_VAR", "test_value");
        var cmd = builder.GetArguments();

        Assert.Contains("--setenv", cmd);
        Assert.Contains("TEST_VAR", cmd);
        Assert.Contains("test_value", cmd);
    }




    [Fact]
    public void FluentInterface_AllowsChaining()
    {
        var existingPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var cmd = new BubblewrapBuilder()
            .WithReadOnlyRoot()
            .WithWritablePath(existingPath)
            .WithNetworkIsolation()
            .WithDevices()
            .GetArguments();

        Assert.Contains("--ro-bind", cmd);
        Assert.Contains("--bind", cmd);
        Assert.Contains("--unshare-net", cmd);
        Assert.Contains("--dev", cmd);
    }

    [Fact]
    public void GetArguments_ReturnsCurrentArgs()
    {
        var builder = new BubblewrapBuilder();
        builder.WithReadOnlyRoot();
        builder.WithNetworkIsolation();

        var args = builder.GetArguments();

        Assert.Contains("--new-session", args);
        Assert.Contains("--die-with-parent", args);
        Assert.Contains("--ro-bind", args);
        Assert.Contains("--unshare-net", args);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"hpd-bwrap-test-{Guid.NewGuid():N}");

        public TempDirectory()
        {
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private static int LastIndexOfArg(IReadOnlyList<string> args, string value)
    {
        for (var i = args.Count - 1; i >= 0; i--)
        {
            if (args[i] == value)
                return i;
        }

        return -1;
    }
}
