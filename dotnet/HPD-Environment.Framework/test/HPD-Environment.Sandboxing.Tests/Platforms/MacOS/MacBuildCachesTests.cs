using HPD.Environment.Sandboxing.Platforms.MacOS;

namespace HPD.Environment.Sandboxing.Tests.Platforms.MacOS;

public sealed class MacBuildCachesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hpd-caches-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Home => Path.Combine(_root.FullName, "home");

    private IReadOnlyDictionary<string, string> Variables(bool internet = true, params (string Name, string Value)[] set) => MacBuildCaches.Variables(
        Directory.CreateDirectory(Path.Combine(_root.FullName, "own")).FullName, Home,
        name => set.FirstOrDefault(pair => pair.Name == name).Value, _ => internet);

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

        var variables = Variables();

        Assert.Equal(nuget, variables["NUGET_FALLBACK_PACKAGES"]);
        Assert.Contains($"-Dmaven.repo.local.tail={maven}", variables["MAVEN_ARGS"]);
        Assert.Equal(Path.GetDirectoryName(gradle), variables["GRADLE_RO_DEP_CACHE"]);
        Assert.Equal("a=b", File.ReadAllText(Path.Combine(variables["GRADLE_USER_HOME"], "gradle.properties")));
        Assert.Equal(variables, Variables());
    }

    [SkippableFact]
    public void Go_HasItsOwnModules_OnlyWhereItCanGetThem()
    {
        Skip.If(OperatingSystem.IsWindows(), "Its paths are those of macOS.");
        Assert.True(Variables().ContainsKey("GOMODCACHE"));
        Assert.False(Variables(internet: false).ContainsKey("GOMODCACHE"));
        Assert.False(Variables(internet: true, ("GOPRIVATE", "git.example.com")).ContainsKey("GOMODCACHE"));
        InHome("Library/Application Support/go/env", "GOPROXY=https://proxy.example.com\n");
        Assert.False(Variables().ContainsKey("GOMODCACHE"));
        Assert.True(Variables().ContainsKey("GOCACHE"));
    }

    [SkippableFact]
    public void WhatGoMadeReadOnly_GoesWithTheSandbox()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no such folders.");
        string unit = SandboxPrivateTemp.Create();
        string module = Directory.CreateDirectory(Path.Combine(SandboxPrivateTemp.Caches(unit), "go-mod", "x@v1")).FullName;
        File.WriteAllText(Path.Combine(module, "x.go"), "package x");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(module, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        SandboxPrivateTemp.Delete(unit);

        Assert.False(Directory.Exists(unit));
    }
}
