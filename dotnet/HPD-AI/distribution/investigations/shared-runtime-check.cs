#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;

// Reproduces a host-level experiment; it does not install a supported runtime.
try
{
    var options = ParseOptions(args);
    await RunAsync(options);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Shared-runtime experiment failed: {ex.Message}");
    return 1;
}

static Options ParseOptions(string[] args)
{
    if (OperatingSystem.IsWindows())
        throw new InvalidOperationException("This symlink-based experiment has only been prepared for Unix-like hosts; Windows has not been validated.");
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (int i = 0; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("Expected --dotnet-root PATH --framework-root PATH --smoke-project PATH --output NEW_PATH [--version X.Y.Z] [--runtime-artifact PATH].");
        if (!values.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException($"Duplicate option: {args[i]}");
    }
    string Required(string key) => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? Path.GetFullPath(value) : throw new ArgumentException($"Missing required option {key}.");
    var known = new HashSet<string>(["--dotnet-root", "--framework-root", "--smoke-project", "--output", "--version", "--runtime-artifact"], StringComparer.Ordinal);
    foreach (var key in values.Keys)
        if (!known.Contains(key)) throw new ArgumentException($"Unknown option: {key}");
    var version = values.GetValueOrDefault("--version", "1.0.0");
    if (!Regex.IsMatch(version, @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$", RegexOptions.CultureInvariant))
        throw new ArgumentException("Version must be a stable numeric X.Y.Z value.");
    return new(Required("--dotnet-root"), Required("--framework-root"), Required("--smoke-project"), Required("--output"), version, values.TryGetValue("--runtime-artifact", out var artifact) ? Path.GetFullPath(artifact) : null);
}

static async Task RunAsync(Options o)
{
    var dotnet = Path.Combine(o.DotnetRoot, "dotnet");
    var lib = Path.Combine(o.FrameworkRoot, "lib");
    foreach (var path in new[] { dotnet, o.SmokeProject, Path.Combine(o.FrameworkRoot, "HPD-AI.Framework.targets"), Path.Combine(lib, "HPD-AI.deps.json"), Path.Combine(lib, "HPD-Agent.dll"), Path.Combine(lib, "HPD-OpenApi.Core.dll") })
        if (!File.Exists(path)) throw new FileNotFoundException("Required experiment input not found", path);
    foreach (var path in new[] { Path.Combine(o.DotnetRoot, "host"), Path.Combine(o.DotnetRoot, "shared", "Microsoft.NETCore.App"), Path.Combine(o.DotnetRoot, "shared", "Microsoft.AspNetCore.App") })
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Required .NET directory not found: {path}");
    if (File.Exists(o.Output) || Directory.Exists(o.Output))
        throw new IOException($"Output already exists; choose a new path: {o.Output}");
    if (IsWithin(o.Output, o.DotnetRoot) || IsWithin(o.Output, o.FrameworkRoot))
        throw new IOException("Output must not be inside the .NET installation or the source framework directory.");

    if (o.RuntimeArtifact is not null && IsWithin(o.Output, o.RuntimeArtifact))
        throw new IOException("Output must not be inside the input runtime artifact.");
    if (o.RuntimeArtifact is not null)
    {
        var manifestPath = Path.Combine(o.RuntimeArtifact, "hpd-runtime-artifact.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (manifest.RootElement.GetProperty("frameworkVersion").GetString() != o.Version)
            throw new InvalidDataException("Requested version does not match the runtime artifact.");
        var verifier = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(o.SmokeProject)!, "..", "investigations", "create-runtime-artifact.cs"));
        if (!File.Exists(verifier)) throw new FileNotFoundException("Runtime artifact verifier not found", verifier);
        var verification = await RunProcess(dotnet, ["run", "--file", verifier, "--", "verify", "--artifact", o.RuntimeArtifact], Path.GetDirectoryName(verifier)!);
        if (verification.ExitCode != 0) throw new InvalidDataException($"Runtime artifact verification failed:\n{verification.Output}");
        Console.WriteLine(verification.Output.Trim());
    }
    Directory.CreateDirectory(o.Output);
    var configFile = Path.Combine(o.Output, "NuGet.Config");
    File.WriteAllText(configFile, "<configuration><packageSources><clear /></packageSources></configuration>\n");
    var smokeOutput = Path.Combine(o.Output, "smoke-build");
    Console.WriteLine("Building the existing smoke app with external package sources disabled...");
    var build = await RunProcess(dotnet, ["build", o.SmokeProject, "-c", "Release", "-o", smokeOutput, $"-p:HpdFrameworkRoot={o.FrameworkRoot}", "--configfile", configFile, "-v:q"], o.Output);
    if (build.ExitCode != 0) throw new InvalidOperationException($"Smoke build failed ({build.ExitCode}):\n{build.Output}");
    var smokeDll = Path.Combine(smokeOutput, "FrameworkSmoke.dll");
    if (!File.Exists(smokeDll)) throw new FileNotFoundException("Smoke build did not produce the expected application", smokeDll);

    var root = PrepareDotnetRoot(o, "dotnet-root");
    var frameworkDir = Path.Combine(root, "shared", "HPD.AI.Framework", o.Version);
    if (o.RuntimeArtifact is not null)
    {
        var artifactFramework = Path.Combine(o.RuntimeArtifact, "shared", "HPD.AI.Framework", o.Version);
        if (!File.Exists(Path.Combine(artifactFramework, "HPD.AI.Framework.deps.json")) || !File.Exists(Path.Combine(artifactFramework, "HPD.AI.Framework.runtimeconfig.json")))
            throw new InvalidDataException("Runtime artifact is missing framework manifests.");
        CopyDirectoryWithoutLinks(artifactFramework, frameworkDir);
        Console.WriteLine("Copied the runtime artifact into the isolated .NET root.");
    }
    else
    {
        Directory.CreateDirectory(frameworkDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(lib))
        {
            var fileName = Path.GetFileName(entry);
            // Never link generated manifest names to input files: those names are written below.
            if (fileName.Equals("HPD.AI.Framework.deps.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("HPD.AI.Framework.runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(frameworkDir, fileName);
            if (Directory.Exists(entry)) Directory.CreateSymbolicLink(target, entry);
            else File.CreateSymbolicLink(target, entry);
        }
        // The previous experiment's broad deps graph is reused only to reproduce the host test.
        File.Copy(Path.Combine(lib, "HPD-AI.deps.json"), Path.Combine(frameworkDir, "HPD.AI.Framework.deps.json"));
        WriteJson(Path.Combine(frameworkDir, "HPD.AI.Framework.runtimeconfig.json"), """
            {"runtimeOptions":{"tfm":"net10.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.AspNetCore.App","version":"10.0.0"}]}}
            """);
    }

    var host = Path.Combine(root, "dotnet");
    foreach (var name in new[] { "app-a", "app-b" })
    {
        var app = Path.Combine(o.Output, name);
        Directory.CreateDirectory(app);
        File.Copy(smokeDll, Path.Combine(app, "FrameworkSmoke.dll"));
        WriteJson(Path.Combine(app, "FrameworkSmoke.runtimeconfig.json"), $$"""
            {"runtimeOptions": {"tfm":"net10.0","framework": {"name":"HPD.AI.Framework","version":"{{o.Version}}" } } }
            """);
        WriteJson(Path.Combine(app, "FrameworkSmoke.deps.json"), """
            {"runtimeTarget":{"name":".NETCoreApp,Version=v10.0","signature":""},"compilationOptions":{},"targets":{".NETCoreApp,Version=v10.0":{"FrameworkSmoke/1.0.0":{"runtime":{"FrameworkSmoke.dll":{}}}}},"libraries":{"FrameworkSmoke/1.0.0":{"type":"project","serviceable":false,"sha512":""}}}
            """);
        var run = await RunProcess(host, [Path.Combine(app, "FrameworkSmoke.dll")], app);
        if (run.ExitCode != 0 || !run.Output.Contains("parsed operations: 1", StringComparison.Ordinal))
            throw new InvalidOperationException($"{name} failed ({run.ExitCode}):\n{run.Output}");
        if (Directory.EnumerateFiles(app, "HPD*.dll").Any()) throw new InvalidOperationException($"Unexpected HPD assembly in {name} output.");
        Console.WriteLine($"{name}: {run.Output.Trim()}");
    }
    var missingRoot = PrepareDotnetRoot(o, "missing-framework-root");
    var missing = await RunProcess(Path.Combine(missingRoot, "dotnet"), [Path.Combine(o.Output, "app-a", "FrameworkSmoke.dll")], o.Output);
    if (missing.ExitCode == 0 || !missing.Output.Contains("HPD.AI.Framework", StringComparison.Ordinal))
        throw new InvalidOperationException($"Expected missing-framework failure, got {missing.ExitCode}:\n{missing.Output}");
    Console.WriteLine($"Missing-framework check passed (exit {missing.ExitCode}).");
    Console.WriteLine($"Experiment created at: {o.Output}");
    Console.WriteLine(o.RuntimeArtifact is null
        ? "Experimental symlinks depend on the supplied .NET and HPD directories; this is not an installable release."
        : "Runtime assets were copied from the artifact. The isolated root links to the supplied .NET runtimes; this is not an installable release.");
}

static string PrepareDotnetRoot(Options o, string name)
{
    var root = Path.Combine(o.Output, name);
    Directory.CreateDirectory(Path.Combine(root, "shared"));
    var sourceHost = Path.Combine(o.DotnetRoot, "dotnet");
    var targetHost = Path.Combine(root, "dotnet");
    File.Copy(sourceHost, targetHost);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(targetHost, File.GetUnixFileMode(sourceHost));
    Directory.CreateSymbolicLink(Path.Combine(root, "host"), Path.Combine(o.DotnetRoot, "host"));
    foreach (var framework in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
        Directory.CreateSymbolicLink(Path.Combine(root, "shared", framework), Path.Combine(o.DotnetRoot, "shared", framework));
    return root;
}

static void CopyDirectoryWithoutLinks(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var entry in Directory.EnumerateFileSystemEntries(source))
    {
        if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Artifact contains a symbolic link: {entry}");
        var target = Path.Combine(destination, Path.GetFileName(entry));
        if (Directory.Exists(entry)) CopyDirectoryWithoutLinks(entry, target);
        else
        {
            File.Copy(entry, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(entry));
        }
    }
}

static bool IsWithin(string path, string parent)
{
    var relative = Path.GetRelativePath(parent, path);
    return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
}

static void WriteJson(string path, string value) => File.WriteAllText(path, value + "\n");

static async Task<ProcessResult> RunProcess(string file, IEnumerable<string> arguments, string workingDirectory)
{
    var info = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
    using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {file}");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    return new(process.ExitCode, (await stdout) + (await stderr));
}

sealed record Options(string DotnetRoot, string FrameworkRoot, string SmokeProject, string Output, string Version, string? RuntimeArtifact);
sealed record ProcessResult(int ExitCode, string Output);
