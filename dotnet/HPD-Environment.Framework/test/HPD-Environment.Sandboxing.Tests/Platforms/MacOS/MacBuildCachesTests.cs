using HPD.Environment.Sandboxing.Platforms.MacOS;

namespace HPD.Environment.Sandboxing.Tests.Platforms.MacOS;

public sealed class MacBuildCachesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hpd-caches-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Own => Path.Combine(_root.FullName, "own");

    private string Home => Path.Combine(_root.FullName, "home");

    private IReadOnlyDictionary<string, string> Variables(bool internet = true, params (string Name, string Value)[] set) => MacBuildCaches.Variables(
        Own, Home,
        name => set.FirstOrDefault(pair => pair.Name == name).Value, internet);

    private string InHome(string path, string? content = null)
    {
        string full = Path.Combine(Home, path);
        Directory.CreateDirectory(content is null ? full : Path.GetDirectoryName(full)!);
        if (content is not null)
            File.WriteAllText(full, content);
        return full;
    }

    [SkippableFact]
    public void WhatTheUserDownloadedBefore_IsReadByTheToolsThatCan()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        string nuget = InHome(".nuget/packages"), maven = InHome(".m2/repository"), gradle = InHome(".gradle/caches/modules-2");
        InHome(".gradle/gradle.properties", "a=b");
        MacBuildCaches.Prepare(Own, Home);

        var variables = Variables();

        Assert.Equal(nuget, variables["NUGET_FALLBACK_PACKAGES"]);
        // Maven takes its arguments apart at spaces, and a temporary folder can have one.
        if (Own.Any(char.IsWhiteSpace))
            Assert.False(variables.ContainsKey("MAVEN_ARGS"));
        else
            Assert.Contains($"-Dmaven.repo.local.tail={maven}", variables["MAVEN_ARGS"]);
        Assert.Equal(Path.GetDirectoryName(gradle), variables["GRADLE_RO_DEP_CACHE"]);
        Assert.Equal("a=b", File.ReadAllText(Path.Combine(variables["GRADLE_USER_HOME"], "gradle.properties")));

        // What a program of the sandbox puts in its place is not followed.
        Directory.Delete(Own, recursive: true);
        string outside = InHome("outside");
        Directory.CreateSymbolicLink(Own, outside);
        Assert.Equal(variables, Variables());
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [SkippableFact]
    public void Go_HasItsOwnModules_OnlyWhereItCanGetThem()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        Assert.True(Variables().ContainsKey("GOPATH"));
        Assert.False(Variables(internet: false).ContainsKey("GOPATH"));
        Assert.False(Variables(internet: true, ("GOPRIVATE", "git.example.com")).ContainsKey("GOPATH"));
        InHome("Library/Application Support/go/env", "GOPROXY=https://proxy.example.com\n");
        Assert.False(Variables().ContainsKey("GOPATH"));
        Assert.True(Variables().ContainsKey("GOCACHE"));
    }

    [SkippableFact]
    public void WhatGoMadeReadOnly_GoesWithTheSandbox()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no such folders.");
        string unit = SandboxPrivateTemp.Create();
        string module = Directory.CreateDirectory(Path.Combine(SandboxPrivateTemp.Caches(unit), "go", "pkg", "mod", "x@v1")).FullName;
        File.WriteAllText(Path.Combine(module, "x.go"), "package x");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(module, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        SandboxPrivateTemp.Delete(unit);

        Assert.False(Directory.Exists(unit));

        // A link in its place is deleted, and what it leads to stays as it is.
        string other = InHome("other/caches");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(other, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        Directory.CreateSymbolicLink(unit, Path.GetDirectoryName(other)!);
        SandboxPrivateTemp.Delete(unit);
        Assert.False(Path.Exists(unit));
        Assert.True(Directory.Exists(other));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(other));
    }
}
