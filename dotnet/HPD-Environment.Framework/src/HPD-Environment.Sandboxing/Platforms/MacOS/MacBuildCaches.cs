namespace HPD.Environment.Sandboxing.Platforms.MacOS;

/// <summary>
/// Where build tools keep what they download and compile, for a sandbox on macOS. It reads the user's home folder and cannot write there, and
/// macOS cannot lay a folder of the sandbox's own over it, so the tools are told of another place by their own variables. Those that can also
/// read the user's cache are told where it is, so that nothing is downloaded twice.
/// </summary>
internal static class MacBuildCaches
{
    /// <summary>
    /// Makes the folder, once and before the sandbox runs anything: later a program in it could have put a link in its place, and what is done here
    /// is done outside of the sandbox. Gradle has one folder for its caches and for the user's settings, so those are links to the user's.
    /// </summary>
    public static void Prepare(string folder, string home)
    {
        string gradle = Directory.CreateDirectory(Path.Combine(folder, "gradle")).FullName;
        foreach (string name in new[] { "gradle.properties", "init.gradle", "init.gradle.kts", "init.d" })
        {
            string there = Path.Combine(home, ".gradle", name);
            if (Path.Exists(there))
                File.CreateSymbolicLink(Path.Combine(gradle, name), there);
        }
    }

    /// <summary>The variables that name it. Nothing is made or changed here.</summary>
    /// <param name="folder">The sandbox's own folder for them.</param>
    /// <param name="home">The user's home folder.</param>
    /// <param name="ask">A variable as the sandbox's programs would have it, null when it is not set.</param>
    /// <param name="internet">Whether the sandbox has all of the internet. With less Go cannot check certificates on macOS, and so downloads nothing.</param>
    public static IReadOnlyDictionary<string, string> Variables(string folder, string home, Func<string, string?> ask, bool internet)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GOCACHE"] = In("go-build"),
            ["npm_config_cache"] = In("npm"),
            ["YARN_CACHE_FOLDER"] = In("yarn"),
            ["PIP_CACHE_DIR"] = In("pip"),
            ["UV_CACHE_DIR"] = In("uv"),
            ["NUGET_PACKAGES"] = In("nuget"),
            ["NUGET_HTTP_CACHE_PATH"] = In("nuget-http"),
            ["GRADLE_USER_HOME"] = In("gradle"),
        };
        if (Existing(home, ".nuget", "packages") is { } packages)
            variables["NUGET_FALLBACK_PACKAGES"] = packages;
        if (Existing(home, ".gradle", "caches", "modules-2") is { } modules)
            variables["GRADLE_RO_DEP_CACHE"] = Path.GetDirectoryName(modules)!;

        // Maven takes its arguments apart at spaces.
        string repository = $"-Dmaven.repo.local={In("maven")}";
        if (Existing(home, ".m2", "repository") is { } downloaded)
            repository += $" -Dmaven.repo.local.tail={downloaded} -Dmaven.repo.local.tail.ignoreAvailability=true";
        if (!folder.Any(char.IsWhiteSpace) && !home.Any(char.IsWhiteSpace))
            variables["MAVEN_ARGS"] = repository;

        // Go cannot read a second cache, so it gets one of its own only where it can fill it. All of its folder, as it keeps the checksums of modules
        // beside them.
        if (internet && GoIsAsInstalled(home, ask))
            variables["GOPATH"] = In("go");

        return variables;

        string In(string name) => Path.Combine(folder, name);
    }

    /// <summary>False when Go is set up for private modules, another proxy or another place: those modules may be nowhere but in the user's cache.</summary>
    private static bool GoIsAsInstalled(string home, Func<string, string?> ask)
    {
        string[] names = ["GOPRIVATE", "GONOPROXY", "GOPROXY", "GOMODCACHE", "GOPATH", "GOENV"];
        if (names.Any(name => !string.IsNullOrEmpty(ask(name))))
            return false;
        try
        {
            return !File.ReadLines(Path.Combine(home, "Library", "Application Support", "go", "env"))
                .Any(line => names.Any(name => line.StartsWith(name + "=", StringComparison.Ordinal)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string? Existing(params string[] parts) => Path.Combine(parts) is var path && Directory.Exists(path) ? path : null;
}
