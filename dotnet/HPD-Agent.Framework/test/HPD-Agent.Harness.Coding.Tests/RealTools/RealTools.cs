using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using HPD.Environment.Contracts;
using HPD.Environment.Containers.Docker;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Xunit.Sdk;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>
/// Tests with the real language servers and debuggers of <c>RealTools/*.json</c>, which also say how each is installed. They run for the names in
/// <c>HPD_REAL_TOOLS</c> (<c>pyright,gopls</c>, or <c>all</c>), and what is named there must be on the <c>PATH</c>. In a container they run when
/// <c>HPD_REAL_TOOLS_IMAGE</c> names an image that has them.
/// </summary>
internal static class RealTools
{
    internal static string? Image => Setting("HPD_REAL_TOOLS_IMAGE");

    /// <summary>Where the engine listens, when it is not at a usual place or there are several: <c>HPD_CONTAINER_ENGINE_SOCKET</c>.</summary>
    private static string? Engine => Setting("HPD_CONTAINER_ENGINE_SOCKET");

    internal static bool IsNamed(string name) =>
        Setting("HPD_REAL_TOOLS") is { } named && named.Split(',', StringSplitOptions.TrimEntries) is var names && (names is ["all"] || names.Contains(name));

    internal static IReadOnlyDictionary<string, T> Load<T>(string list) =>
        JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RealTools", list)), JsonSerializerOptions.Web)!;

    /// <summary>A folder for a project. On macOS the one for temporary files is behind a link, which compilers write down without it.</summary>
    internal static DirectoryInfo CreateProject(string prefix)
    {
        var folder = Directory.CreateTempSubdirectory(prefix);
        return OperatingSystem.IsMacOS() && Directory.Exists("/private" + folder.FullName) ? new DirectoryInfo("/private" + folder.FullName) : folder;
    }

    internal static ProvisionedEnvironment Environment(string place, string folder) => place == "container"
        ? new DockerEnvironment(Image!, folder) { Engine = new() { EngineSocketPath = Engine } }
        : Local(folder);

    /// <summary>
    /// On Windows a sandbox sees only the programs of Windows and Program Files, and those the environment names. <c>HPD_REAL_TOOLS_FOLDERS</c> has
    /// the folders of the others, and their commands are what the <c>PATH</c> finds in them.
    /// </summary>
    private static LocalEnvironment Local(string folder)
    {
        var environment = new LocalEnvironment(folder) { AllowEscape = false };
        if (!OperatingSystem.IsWindows() || Setting("HPD_REAL_TOOLS_FOLDERS") is not { } named)
            return environment;
        var path = System.Environment.GetEnvironmentVariable("PATH")!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "rg" };
        foreach (var (root, number) in named.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(Directory.Exists).Select((root, number) => (Path.GetFullPath(root), number)))
        {
            string[] commands = [.. path.Where(place => Directory.Exists(place) && !Path.GetRelativePath(root, place).StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(Path.GetRelativePath(root, place)))
                .SelectMany(static place => Directory.EnumerateFiles(place))
                .Where(static file => Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".cmd" or ".bat")
                .Where(file => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file), @"^[A-Za-z0-9][A-Za-z0-9_.+-]*$") && known.Add(Path.GetFileNameWithoutExtension(file)))
                .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))];
            if (commands.Length > 0)
                environment.Programs[$"tools-{number}"] = new ProgramDefinition(root) { Commands = commands };
        }
        return environment;
    }

    /// <summary>
    /// Runs a line of the lists: a program and its arguments, separated by spaces. It runs where the agent works, because what a compiler writes
    /// names the folder it ran in.
    /// </summary>
    internal static void Run(string line, string directory, string place)
    {
        string[] engine = Engine is { } path ? ["--host", path.StartsWith('/') ? "unix://" + path : "npipe://" + path.Replace('\\', '/')] : [];
        var start = place == "container" ? new ProcessStartInfo("docker", [.. engine, "run", "--rm", "-v", $"{directory}:/workspace", "-w", "/workspace", Image!, "sh", "-c", line])
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", "/d /c " + line) : new ProcessStartInfo("sh", ["-c", line]);
        start.WorkingDirectory = directory;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{line}\n{output.Result}\n{error}");
    }

    /// <summary>No process that names the project outlives its agent by more than a moment.</summary>
    internal static async Task AssertNothingLeftAsync(string project)
    {
        IReadOnlyList<string> left = [];
        for (var wait = 0; wait < 20 && (left = await ProcessesAsync(project)).Count > 0; wait++)
            await Task.Delay(250);
        Assert.Empty(left);
    }

    private static async Task<IReadOnlyList<string>> ProcessesAsync(string text)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell", ["-NoProfile", "-Command", "Get-CimInstance Win32_Process | ForEach-Object { \"$($_.ProcessId) $($_.CommandLine)\" }"])
            : new ProcessStartInfo("ps", ["-Awwo", "pid,args"]);
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start)!;
        var lines = (await process.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.TrimEntries);
        return [.. lines.Where(line => line.Contains(text, StringComparison.Ordinal))];
    }

    private static string? Setting(string name) =>
        System.Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
}

/// <summary>Each named tool of a list, in each place this machine has.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RealToolDataAttribute(string list) : DataAttribute
{
    public override IEnumerable<object[]> GetData(MethodInfo testMethod) =>
        from name in RealTools.Load<JsonElement>(list).Keys
        where RealTools.IsNamed(name)
        from place in RealTools.Image is null ? ["here"] : new[] { "here", "container" }
        select new object[] { name, place };
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class RealToolTheoryAttribute : TheoryAttribute
{
    public RealToolTheoryAttribute(string list)
    {
        if (BubblewrapAvailability.IsMissing) Skip = BubblewrapAvailability.MissingReason;
        else if (!RealTools.Load<JsonElement>(list).Keys.Any(RealTools.IsNamed)) Skip = "HPD_REAL_TOOLS names none of " + list + ".";
    }
}
