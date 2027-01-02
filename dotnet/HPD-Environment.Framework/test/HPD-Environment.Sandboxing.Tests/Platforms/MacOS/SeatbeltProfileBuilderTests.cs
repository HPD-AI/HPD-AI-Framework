using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.MacOS;
using Xunit;

namespace HPD.Environment.Sandboxing.Tests.Platforms.MacOS;

public class SeatbeltProfileBuilderTests
{
    /// <summary>How the profile has a path: the tests also run on Windows, where a full path names its drive.</summary>
    private static string P(string path) => Path.GetFullPath(path).Replace("\\", "\\\\");

    [Fact]
    public void Build_IncludesVersionHeader()
    {
        var builder = new SeatbeltProfileBuilder("test-session");
        var profile = builder.Build();

        Assert.Contains("(version 1)", profile);
    }

    [Fact]
    public void Build_IncludesDenyDefault()
    {
        var builder = new SeatbeltProfileBuilder("test-session");
        var profile = builder.Build();

        Assert.Contains("(deny default", profile);
    }

    [Fact]
    public void AllowGuiSession_OpensIpcButNotFilesOrAppleEvents()
    {
        var plain = new SeatbeltProfileBuilder("t").DenyRead("/Users").Build();
        Assert.DoesNotContain("(allow mach-lookup)", plain);
        Assert.DoesNotContain("(allow iokit-open)", plain);

        var gui = new SeatbeltProfileBuilder("t").DenyRead("/Users").AllowGuiSession().Build();
        Assert.Contains("(allow mach-lookup)", gui);
        Assert.Contains("(allow iokit-open)", gui);
        Assert.Contains("(deny appleevent-send)", gui);
        // The file rules are the same profile's: the read deny is still there, and comes before the GUI block,
        // which grants no file access.
        Assert.Contains("(deny file-read*", gui);
        var block = gui[gui.IndexOf("; GUI session", StringComparison.Ordinal)..];
        Assert.DoesNotContain("file-read", block);
        Assert.DoesNotContain("file-write", block);
    }

    [Fact]
    public void AllowUnixSocketsIn_OpensOneFolder_AndKeepsTheSocketsOfOthersOut()
    {
        if (OperatingSystem.IsWindows())
            return; // paths of macOS
        var root = Directory.CreateTempSubdirectory("hpd.sockets-");
        try
        {
            var link = Path.Combine(root.FullName, "link");
            var folder = root.CreateSubdirectory("real").FullName;
            Directory.CreateSymbolicLink(link, folder);

            // On macOS the folder for temporary files is behind a link.
            var real = OperatingSystem.IsMacOS() && Directory.Exists("/private" + folder) ? "/private" + folder : folder;
            var closed = new SeatbeltProfileBuilder("t").WithNetwork(false).AllowWrite("/tmp").AllowUnixSocketsIn(link).Build();

            var inside = $"(regex #\"^{System.Text.RegularExpressions.Regex.Escape(real)}/[^/]+$\")";
            Assert.Contains($"(allow network-outbound (remote unix-socket {inside}))", closed);
            var guard = closed.IndexOf($"(deny file-write-create file-write-unlink (require-all (vnode-type SOCKET) (require-not {inside})))", StringComparison.Ordinal);
            Assert.True(guard > closed.LastIndexOf("(allow file-write", StringComparison.Ordinal), "the last rule that fits is the one that counts");
            Assert.Contains($"  (literal \"{real}\")\n  (literal \"{Path.GetDirectoryName(real)}\")", closed);

            // With all of the internet the sockets of others are closed, and then this folder is opened.
            var online = new SeatbeltProfileBuilder("t").WithNetwork(true).AllowUnixSocketsIn(link).Build();
            Assert.True(online.IndexOf("(deny network-outbound (remote unix-socket))", StringComparison.Ordinal) is > 0 and var others &&
                others < online.IndexOf($"(allow network-outbound (remote unix-socket {inside}))", StringComparison.Ordinal));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Build_IncludesLogTag()
    {
        var builder = new SeatbeltProfileBuilder("my-log-tag-123");
        var profile = builder.Build();

        Assert.Contains("my-log-tag-123", profile);
    }

    [Fact]
    public void AllowWrite_AddsAllowFileWriteRule()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowWrite("/tmp/test");
        var profile = builder.Build();

        Assert.Contains("(allow file-write*", profile);
        Assert.Contains(P("/tmp/test"), profile);
    }

    [Fact]
    public void AllowWrite_HandlesMultiplePaths()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowWrite(["/tmp/a", "/tmp/b", "/tmp/c"]);
        var profile = builder.Build();

        Assert.Contains(P("/tmp/a"), profile);
        Assert.Contains(P("/tmp/b"), profile);
        Assert.Contains(P("/tmp/c"), profile);
    }

    [Fact]
    public void Build_AllowsResolvedMacOSTemporaryDirectoryAlias()
    {
        var tmpdir = System.Environment.GetEnvironmentVariable("TMPDIR");
        if (string.IsNullOrWhiteSpace(tmpdir) ||
            !Path.GetFullPath(tmpdir).StartsWith("/var/folders/", StringComparison.Ordinal))
            return;

        var profile = new SeatbeltProfileBuilder("test").Build();
        var normalized = Path.GetFullPath(tmpdir).TrimEnd('/');

        Assert.Contains($"(subpath \"{normalized}\")", profile);
        Assert.Contains($"(subpath \"/private{normalized}\")", profile);
    }

    [Fact]
    public void DenyWrite_AddsDenyFileWriteRule()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyWrite("/protected/path");
        var profile = builder.Build();

        Assert.Contains("(deny file-write*", profile);
        Assert.Contains(P("/protected/path"), profile);
    }

    [Fact]
    public void DenyRead_AddsDenyFileReadRule()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyRead("/secret/path");
        var profile = builder.Build();

        Assert.Contains("(deny file-read*", profile);
        Assert.Contains(P("/secret/path"), profile);
    }

    [Fact]
    public void AllowRead_AddsAllowFileReadRuleAfterDenyRead()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyRead("/secret");
        builder.AllowRead("/secret/public");
        var profile = builder.Build();

        var denyIndex = profile.IndexOf("(deny file-read*", StringComparison.Ordinal);
        var allowIndex = profile.IndexOf(P("/secret/public"), StringComparison.Ordinal);

        Assert.Contains("(allow file-read*", profile);
        Assert.True(denyIndex >= 0);
        Assert.True(allowIndex > denyIndex);
    }

    [Fact]
    public void WithNetwork_AllowsNetworkWhenTrue()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.WithNetwork(allowed: true);
        var profile = builder.Build();

        Assert.Contains("(allow network*)", profile);
    }

    [SkippableFact]
    public void AllOfTheInternet_IsNotTheSocketsOfTheUser()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        const string closed = "(deny network-outbound (remote unix-socket))";

        string open = new SeatbeltProfileBuilder("test").WithNetwork(true).Build();
        Assert.True(open.IndexOf("(allow network*)", StringComparison.Ordinal) < open.IndexOf(closed, StringComparison.Ordinal));
        Assert.DoesNotContain(closed, new SeatbeltProfileBuilder("test").WithNetwork(true).AllowAllUnixSockets().Build());
        // What is named stays open.
        string named = new SeatbeltProfileBuilder("test").WithNetwork(true).AllowUnixSocket("/opt/x.sock").Build();
        Assert.Contains(closed, named);
        Assert.True(named.IndexOf(closed, StringComparison.Ordinal) < named.IndexOf("(allow network-outbound (remote unix-socket \"/opt/x.sock\"))", StringComparison.Ordinal));
    }

    [SkippableFact]
    public void OtherUnits_StayClosed_WhereTheFolderThatHoldsThemIsOpen()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        string profile = new SeatbeltProfileBuilder("test").AllowWrite("/opt/t").KeepOutOfOtherUnits("/opt/t/hpd-unit-me").Build();

        int closed = profile.IndexOf("(require-all (regex #\"^/opt/t/hpd-unit-\") (require-not (subpath \"/opt/t/hpd-unit-me\")))", StringComparison.Ordinal);
        Assert.True(closed > profile.LastIndexOf("(allow file-write", StringComparison.Ordinal), profile);
        string kept = profile[profile.IndexOf("(deny file-write-create file-write-unlink", StringComparison.Ordinal)..];
        Assert.Contains("(literal \"/opt/t/hpd-unit-me\")", kept);
        Assert.Contains("(literal \"/opt/t\")", kept);
    }

    [Fact]
    public void WithNetwork_DeniesNetworkWhenFalse()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.WithNetwork(allowed: false);
        var profile = builder.Build();

        Assert.Contains("(deny network*)", profile);
    }

    [Fact]
    public void WithNetwork_IncludesProxyPortRules()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.WithNetwork(allowed: true, httpProxyPort: 8080, socksProxyPort: 1080);
        var profile = builder.Build();

        Assert.Contains("localhost:8080", profile);
        Assert.Contains("localhost:1080", profile);
        Assert.Contains("(allow network-outbound (remote ip \"localhost:8080\"))", profile);
        Assert.Contains("(allow network-outbound (remote ip \"localhost:1080\"))", profile);
    }

    [Fact]
    public void WithNetwork_FilteredProxyPorts_DoesNotAllowAllNetwork()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.WithNetwork(allowed: true, httpProxyPort: 8080, socksProxyPort: 1080);
        var profile = builder.Build();

        Assert.DoesNotContain("(allow network*)", profile);
        Assert.DoesNotContain("(deny network*)", profile);
    }

    [Fact]
    public void AllowPty_AddsPseudoTtyRules()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowPty();
        var profile = builder.Build();

        Assert.Contains("(allow pseudo-tty)", profile);
        Assert.Contains("/dev/ptmx", profile);
    }

    [Fact]
    public void AllowLocalBinding_AddsBindRule()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowLocalBinding();
        var profile = builder.Build();

        Assert.Contains("network-bind", profile);
        Assert.Contains("*:*", profile);
    }

    [Fact]
    public void Build_DoesNotAllowTrustdByDefault()
    {
        var builder = new SeatbeltProfileBuilder("test");
        var profile = builder.Build();

        Assert.DoesNotContain("com.apple.trustd.agent", profile);
    }

    [Fact]
    public void AllowTrustdLookup_AddsTrustdGlobalName()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowTrustdLookup();
        var profile = builder.Build();

        Assert.Contains("(global-name \"com.apple.trustd.agent\")", profile);
    }

    [Fact]
    public void AllowMachLookup_AddsExactGlobalName()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowMachLookup("com.example.service");
        var profile = builder.Build();

        Assert.Contains("; Configured Mach lookup rules", profile);
        Assert.Contains("(global-name \"com.example.service\")", profile);
    }

    [Fact]
    public void AllowMachLookup_TrailingWildcard_AddsPrefix()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowMachLookup("com.example.*");
        var profile = builder.Build();

        Assert.Contains("(global-name-prefix \"com.example.\")", profile);
    }

    [Fact]
    public void AllowMachLookup_AllWildcard_AllowsMachLookup()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowMachLookup("*");
        var profile = builder.Build();

        Assert.Contains("(allow mach-lookup)", profile);
    }

    [Fact]
    public void AllowMachNames_AllowsBothToRegisterAndToLookUp()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowMachNames(["org.example.App.Rendezvous.*"]);

        var lines = builder.Build();

        Assert.Contains("(allow mach-register mach-lookup\n  (global-name-prefix \"org.example.App.Rendezvous.\")\n)", lines);
        Assert.DoesNotContain("mach-register", new SeatbeltProfileBuilder("test").Build());
    }

    [SkippableFact]
    public void AllowApps_OpensWhatAppsEndWithout_AndSocketsOnlyInTheirOwnFolder()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        string made = Directory.CreateTempSubdirectory("hpd.apps-").FullName;
        string own = OperatingSystem.IsMacOS() && Directory.Exists("/private" + made) ? "/private" + made : made;
        Directory.CreateDirectory(Path.Combine(own, "tmp"));
        string none = new SeatbeltProfileBuilder("test").WithNetwork(true, 3128).AllowApps(SandboxApps.None, own).AllowUnixSocketsIn(Path.Combine(own, "tmp")).Build();
        string app = new SeatbeltProfileBuilder("test").WithNetwork(true, 3128).AllowApps(SandboxApps.WithoutWindows, own).AllowUnixSocketsIn(Path.Combine(own, "tmp")).Build();
        string window = new SeatbeltProfileBuilder("test").WithNetwork(true, 3128).AllowApps(SandboxApps.WithWindows, own).AllowUnixSocketsIn(Path.Combine(own, "tmp")).Build();

        Assert.DoesNotContain("launchservicesd", none);
        Assert.Contains("com.apple.coreservices.launchservicesd", app);
        Assert.DoesNotContain("windowserver", app);
        Assert.Contains("com.apple.windowserver.active", window);
        foreach (string profile in new[] { app, window })
        {
            // Any other socket leads out of the sandbox, such as that of a container engine.
            Assert.All(profile.Split('\n').Where(line => line.Contains("unix-socket")), line => Assert.Contains($"(subpath \"{own}\")", line));
            Assert.Contains($"(deny file-write-create file-write-unlink (require-all (vnode-type SOCKET) (require-not (subpath \"{own}\"))))", profile);
            Assert.Contains($"(deny file-write-unlink (require-all (vnode-type DIRECTORY) (require-not (subpath \"{own}\"))))", profile);
            Assert.DoesNotContain("(allow mach-lookup)", profile);
            Assert.DoesNotContain("lsopen", profile);
        }
        Directory.Delete(own, recursive: true);
    }

    [Fact]
    public void AllowOwnPorts_OpensThoseOnThisMachineOnly()
    {
        string profile = new SeatbeltProfileBuilder("test").WithNetwork(true, 3128).AllowOwnPorts([49222]).Build();

        Assert.Contains("(allow network-bind network-inbound (local ip \"localhost:49222\"))", profile);
        Assert.Contains("(allow network-outbound (remote ip \"localhost:49222\"))", profile);
        Assert.DoesNotContain("*:", profile);
    }

    [Fact]
    public void Build_IncludesMoveBlockingRules()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyWrite("/protected");
        var profile = builder.Build();

        Assert.Contains("file-write-unlink", profile);
        Assert.Contains("file-write-create", profile);
    }

    [Fact]
    public void Build_ReAllowsMoveOperationsForExplicitWriteRootsBeforeReDenyingWriteDenyPaths()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyRead("/workspace");
        builder.AllowWrite("/workspace/out");
        builder.DenyWrite("/workspace/out/.git/hooks");
        var profile = builder.Build();

        var allowWriteRoot = profile.IndexOf($"(allow file-write-create\n  (subpath \"{P("/workspace/out")}\")", StringComparison.Ordinal);
        var reDenyWritePath = profile.LastIndexOf($"(deny file-write-create\n  (subpath \"{P("/workspace/out/.git/hooks")}\")", StringComparison.Ordinal);

        Assert.True(allowWriteRoot >= 0);
        Assert.True(reDenyWritePath > allowWriteRoot);
    }

    [Fact]
    public void Build_IncludesEssentialPermissions()
    {
        var builder = new SeatbeltProfileBuilder("test");
        var profile = builder.Build();

        // Should include essential process permissions
        Assert.Contains("(allow process-exec)", profile);
        Assert.Contains("(allow process-fork)", profile);
    }

    [Fact]
    public void Build_UsesSpecificSysctlAllowlist()
    {
        var builder = new SeatbeltProfileBuilder("test");
        var profile = builder.Build();

        Assert.Contains("; Sysctl - specific sysctls only", profile);
        Assert.Contains("(allow sysctl-read\n", profile);
        Assert.Contains("(sysctl-name \"hw.activecpu\")", profile);
        Assert.Contains("(sysctl-name \"kern.osproductversion\")", profile);
        Assert.Contains("(sysctl-name \"machdep.cpu.brand_string\")", profile);
        Assert.Contains("(sysctl-name-prefix \"hw.optional.arm\")", profile);
        Assert.Contains("(sysctl-name-prefix \"kern.proc.pid.\")", profile);
        Assert.DoesNotContain("(allow sysctl-read)", profile);
    }

    [Fact]
    public void Build_AllowsOnlySpecificSysctlWriteForV8ThreadCalculations()
    {
        var builder = new SeatbeltProfileBuilder("test");
        var profile = builder.Build();

        Assert.Contains("(allow sysctl-write\n  (sysctl-name \"kern.tcsm_enable\")\n)", profile);
    }

    [Fact]
    public void Build_HandleGlobPatterns()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.DenyWrite("**/*.config");
        var profile = builder.Build();

        // Should use regex for glob patterns
        Assert.Contains("regex", profile);
    }

    [Fact]
    public void FluentInterface_AllowsChaining()
    {
        var profile = new SeatbeltProfileBuilder("test")
            .AllowWrite("/tmp")
            .DenyRead("/secret")
            .WithNetwork(true)
            .AllowPty()
            .Build();

        Assert.Contains("/tmp", profile);
        Assert.Contains(P("/secret"), profile);
        Assert.Contains("network", profile);
        Assert.Contains("pseudo-tty", profile);
    }

    [Fact]
    public void AllowAllUnixSockets_AddsUnixSocketRules()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowAllUnixSockets();
        var profile = builder.Build();

        Assert.Contains("AF_UNIX", profile);
        Assert.Contains("(allow system-socket (socket-domain AF_UNIX))", profile);
        Assert.Contains("(allow network-bind (local unix-socket \"*\"))", profile);
        Assert.Contains("(allow network-outbound (remote unix-socket \"*\"))", profile);
        Assert.Contains("network-outbound", profile);
        Assert.DoesNotContain("(allow network-outbound (socket-domain AF_UNIX))", profile);
        Assert.DoesNotContain("(allow network-inbound (socket-domain AF_UNIX))", profile);
        Assert.DoesNotContain("(allow network-bind (socket-domain AF_UNIX))", profile);
    }

    [Fact]
    public void AllowUnixSockets_AddsSpecificSocketPaths()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowUnixSockets(["/var/run/docker.sock", "/tmp/ssh-agent.sock"]);
        var profile = builder.Build();

        Assert.Contains(P("/var/run/docker.sock"), profile);
        Assert.Contains(P("/tmp/ssh-agent.sock"), profile);
        Assert.Contains("file-read*", profile);
        Assert.Contains("network-outbound", profile);
        Assert.Contains("(allow system-socket (socket-domain AF_UNIX))", profile);
        Assert.Contains($"(allow network-bind (local unix-socket \"{P("/var/run/docker.sock")}\"))", profile);
        Assert.Contains($"(allow network-outbound (remote unix-socket \"{P("/var/run/docker.sock")}\"))", profile);
        Assert.Contains($"(allow network-bind (local unix-socket \"{P("/tmp/ssh-agent.sock")}\"))", profile);
        Assert.Contains($"(allow network-outbound (remote unix-socket \"{P("/tmp/ssh-agent.sock")}\"))", profile);
        Assert.DoesNotContain("socket-literal", profile);
    }

    [Fact]
    public void AllowUnixSocket_AddsSingleSocketPath()
    {
        var builder = new SeatbeltProfileBuilder("test");
        builder.AllowUnixSocket("/var/run/docker.sock");
        var profile = builder.Build();

        Assert.Contains(P("/var/run/docker.sock"), profile);
    }

    [Fact]
    public void NoUnixSockets_DoesNotAddUnixSocketRules()
    {
        var builder = new SeatbeltProfileBuilder("test");
        var profile = builder.Build();

        Assert.DoesNotContain("AF_UNIX", profile);
        // The file should not contain Unix socket section header
        Assert.DoesNotContain("; Unix socket rules", profile);
    }
}
