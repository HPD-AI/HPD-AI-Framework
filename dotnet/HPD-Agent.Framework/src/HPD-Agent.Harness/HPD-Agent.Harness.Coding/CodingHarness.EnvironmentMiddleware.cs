using HPD.Environment.Contracts;
using System.Runtime.InteropServices;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using HPD.Agent;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>
/// Config for <see cref="EnvironmentContextMiddleware"/>.
/// </summary>
[AgentConfig(Section = "environment")]
public sealed partial record EnvironmentContextConfig
{
    public partial string? ShellExecutableOverride { get; init; }

    public partial string? ShellKindOverride { get; init; }

    /// <summary>Arguments placed before the command for the shell; empty uses the detected shell's own.</summary>
    public partial ImmutableArray<string> ShellCommandArgumentsPrefixOverride { get; init; }
}

/// <summary>
/// ToolHarness-scoped middleware that tells the model where the coding toolharness is running.
/// </summary>
[Middleware(Identity)]
public sealed class EnvironmentContextMiddleware : IToolHarnessMiddleware
{
    /// <summary>Stable configuration identity.</summary>
    public const string Identity = "coding.environment";

    private readonly IConfig<EnvironmentContextConfig> _config;

    public EnvironmentContextMiddleware(IConfig<EnvironmentContextConfig> config)
    {
        _config = config;
    }

    public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        var workspace = context.Environment?.Files;
        var commands = context.Environment?.Commands;
        var environmentContext = EnvironmentContext.ForExecution(commands, _config.For(context)) with { Programs = commands?.Programs ?? [] };
        var environmentInstructions = environmentContext.SerializeToXml(workspace);
        var state = context.GetMiddlewareState<EnvironmentContextState>();

        // In every request, always at the end: a system prompt that has it once and then not is read from no cache, and the
        // model would know where it runs for one call only. The options may still hold it from the turn's previous call.
        var instructions = context.Options.Instructions;
        if (state?.LastSerializedContext is { Length: > 0 } last)
            instructions = instructions?.Replace("\n\n" + last, "", StringComparison.Ordinal);
        context.Options.Instructions = string.IsNullOrWhiteSpace(instructions) || instructions == state?.LastSerializedContext
            ? environmentInstructions
            : $"{instructions}\n\n{environmentInstructions}";
        if (state?.LastSerializedContext == environmentInstructions)
            return Task.CompletedTask;

        context.UpdateMiddlewareState<EnvironmentContextState>(s => s with
        {
            LastContext = environmentContext,
            LastSerializedContext = environmentInstructions
        });

        return Task.CompletedTask;
    }

    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        if (context.ResultMetadata.TryGet<ReadFileSnapshot>(
                CodingToolMetadataKeys.ReadFileSnapshot,
                out var snapshot))
        {
            RecordReadFileSnapshot(context, snapshot);
            return Task.CompletedTask;
        }

        if (context.ResultMetadata.TryGet<CodingFileMutationSnapshot>(
                CodingToolMetadataKeys.FileMutationSnapshot,
                out var mutation))
        {
            RecordFileMutation(context, mutation);
        }

        return Task.CompletedTask;
    }

    private static void RecordReadFileSnapshot(AfterFunctionContext context, ReadFileSnapshot snapshot)
    {
        context.UpdateMiddlewareState<ReadFileState>(state =>
        {
            var updated = new Dictionary<string, ReadFileSnapshot>(
                state.FilesByPath,
                StringComparer.Ordinal)
            {
                [snapshot.Path] = snapshot
            };

            return state with { FilesByPath = updated };
        });
    }

    private static void RecordFileMutation(AfterFunctionContext context, CodingFileMutationSnapshot mutation)
    {
        context.UpdateMiddlewareState<ReadFileState>(state =>
        {
            var updated = new Dictionary<string, ReadFileSnapshot>(
                state.FilesByPath,
                StringComparer.Ordinal);

            if (mutation.Kind == CodingFileMutationKind.Deleted)
            {
                updated.Remove(mutation.Path);
                return state with { FilesByPath = updated };
            }

            if (mutation.Text == null)
                return state with { FilesByPath = updated };

            var lines = ReadLines(mutation.Text);
            updated[mutation.Path] = new ReadFileSnapshot
            {
                Path = mutation.Path,
                ReadAt = DateTimeOffset.UtcNow,
                LastWriteTimeUtc = mutation.LastWriteTimeUtc ?? DateTimeOffset.UtcNow,
                Length = mutation.ByteLength ?? Encoding.UTF8.GetByteCount(mutation.Text),
                Offset = 1,
                Limit = Math.Max(1, lines.Count),
                StartLine = lines.Count == 0 ? 0 : 1,
                EndLine = lines.Count,
                LinesRead = lines.Count,
                TotalLines = lines.Count,
                Truncated = false,
                Coverage = lines.Count == 0 ? ReadFileCoverage.EmptyFile : ReadFileCoverage.FullFile,
                SourceKind = ReadFileSourceKind.FileSystem,
                ReturnedContentHash = ComputeReturnedContentHash(lines)
            };

            return state with { FilesByPath = updated };
        });
    }

    private static IReadOnlyList<string> ReadLines(string text)
    {
        using var reader = new StringReader(text);
        var lines = new List<string>();
        string? line;
        while ((line = reader.ReadLine()) != null)
            lines.Add(line);

        return lines;
    }

    private static string ComputeReturnedContentHash(IReadOnlyList<string> lines)
    {
        var content = string.Join('\n', lines);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>
/// Session-scoped environment middleware state.
/// </summary>
[MiddlewareState(Scope = StateScope.Session)]
public sealed record EnvironmentContextState
{
    public EnvironmentContext? LastContext { get; init; }

    public string? LastSerializedContext { get; init; }
}

public sealed record CodingFileMutationSnapshot
{
    public required string ToolName { get; init; }
    public required string Path { get; init; }
    public required CodingFileMutationKind Kind { get; init; }
    public string? Text { get; init; }
    public long? ByteLength { get; init; }
    public DateTimeOffset? LastWriteTimeUtc { get; init; }
}

public enum CodingFileMutationKind
{
    Created,
    Changed,
    Deleted
}

/// <summary>
/// Minimal environment snapshot for coding toolharness context.
/// </summary>
public sealed record EnvironmentContext
{
    public string Cwd { get; init; } = Directory.GetCurrentDirectory();

    public string Shell { get; init; } = DetectShellInfo(null).Name;

    public string ShellExecutable { get; init; } = DetectShellInfo(null).Executable;

    public string ShellKind { get; init; } = DetectShellInfo(null).Kind;

    public IReadOnlyList<string> ShellCommandArgumentsPrefix { get; init; } = DetectShellInfo(null).CommandArgumentsPrefix;

    public IReadOnlyList<DetectedShell> AvailableShells { get; init; } = DetectShellInfo(null).AvailableShells;

    /// <summary>Commands that the application put there for the agent. A model that is not told tries others first, or none.</summary>
    public IReadOnlyList<string> Programs { get; init; } = [];

    public string CurrentDate { get; init; } = DateTime.Now.ToString("yyyy-MM-dd");

    public string Timezone { get; init; } = TimeZoneInfo.Local.Id;

    public string OperatingSystem { get; init; } = DetectOperatingSystem();

    public string OsVersion { get; init; } = Environment.OSVersion.VersionString;

    public bool IsWindows { get; init; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    public string DirectorySeparator { get; init; } = Path.DirectorySeparatorChar.ToString();

    public string AltDirectorySeparator { get; init; } = Path.AltDirectorySeparatorChar.ToString();

    public string PathSeparator { get; init; } = Path.PathSeparator.ToString();

    public bool IsGitRepository { get; init; } = DetectGitRepository();

    public string WorkspaceRoot { get; init; } = FindWorkspaceRoot();

    public string TempDirectory { get; init; } = Path.GetTempPath();

    public static EnvironmentContext CreateCurrent(EnvironmentContextConfig? config = null)
    {
        var cwd = Directory.GetCurrentDirectory();
        var gitRoot = FindGitRoot();
        var shellInfo = DetectShellInfo(config);

        return new EnvironmentContext
        {
            Cwd = cwd,
            Shell = shellInfo.Name,
            ShellExecutable = shellInfo.Executable,
            ShellKind = shellInfo.Kind,
            ShellCommandArgumentsPrefix = shellInfo.CommandArgumentsPrefix,
            AvailableShells = shellInfo.AvailableShells,
            CurrentDate = DateTimeOffset.Now.ToString("yyyy-MM-dd"),
            Timezone = TimeZoneInfo.Local.Id,
            OperatingSystem = DetectOperatingSystem(),
            OsVersion = Environment.OSVersion.VersionString,
            IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            DirectorySeparator = Path.DirectorySeparatorChar.ToString(),
            AltDirectorySeparator = Path.AltDirectorySeparatorChar.ToString(),
            PathSeparator = Path.PathSeparator.ToString(),
            IsGitRepository = gitRoot != null,
            WorkspaceRoot = gitRoot ?? cwd,
            TempDirectory = Path.GetTempPath()
        };
    }

    internal static EnvironmentContext ForExecution(
        EnvironmentCommandAccess? execution,
        EnvironmentContextConfig? config = null)
    {
        if (execution?.EnforcementLocation == SandboxEnforcementLocation.Host)
            return CreateCurrent(config);
        // Without commands nobody knows the system the files are on. That of the application would be wrong.
        if (execution?.Platform is not { } platform)
            return new EnvironmentContext
            {
                Cwd = "", WorkspaceRoot = "", TempDirectory = "", IsGitRepository = false, OperatingSystem = "", OsVersion = "", IsWindows = false, DirectorySeparator = "/",
                AltDirectorySeparator = "/", PathSeparator = "", Shell = "", ShellKind = "", ShellExecutable = "", ShellCommandArgumentsPrefix = [], AvailableShells = [],
            };

        bool windows = string.Equals(platform.OperatingSystem, "windows", StringComparison.OrdinalIgnoreCase);
        string executable = config?.ShellExecutableOverride ?? (windows ? "cmd.exe" : "/bin/sh");
        string kind = config?.ShellKindOverride ??
            (config?.ShellExecutableOverride is not null ? InferShellKind(executable, windows) : windows ? "cmd" : "posix");
        string name = Path.GetFileNameWithoutExtension(executable.Split('/', '\\')[^1]);
        return new EnvironmentContext
        {
            Cwd = string.Empty,
            WorkspaceRoot = string.Empty,
            TempDirectory = string.Empty,
            IsGitRepository = false,
            OperatingSystem = platform.OperatingSystem,
            OsVersion = platform.Version ?? string.Empty,
            IsWindows = windows,
            DirectorySeparator = windows ? "\\" : "/",
            AltDirectorySeparator = "/",
            PathSeparator = windows ? ";" : ":",
            Shell = name,
            ShellKind = kind,
            ShellExecutable = executable,
            ShellCommandArgumentsPrefix = (config?.ShellCommandArgumentsPrefixOverride is { IsDefaultOrEmpty: false } overridePrefix ? overridePrefix.ToArray() : null)
                ?? GetDefaultShellArgumentsPrefix(kind),
            AvailableShells = [],
        };
    }

    public string SerializeToXml(EnvironmentFileAccess? workspace = null)
    {
        var builder = new StringBuilder();


        builder.AppendLine("  <environment_context>");
        if (Shell.Length > 0)
        {
            builder.AppendLine($"    <shell>{EscapeXml(Shell)}</shell>");
            builder.AppendLine($"    <shell_executable>{EscapeXml(ShellExecutable)}</shell_executable>");
            builder.AppendLine($"    <shell_kind>{EscapeXml(ShellKind)}</shell_kind>");
            if (IsWindows && ShellKind == "powershell" &&
                Path.GetFileName(ShellExecutable).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                builder.AppendLine("    <shell_syntax>Use Windows PowerShell syntax. Use PowerShell cmdlets and semicolon-separated statements. Bash commands and the &amp;&amp; operator are unavailable.</shell_syntax>");
            }
            builder.AppendLine("    <shell_command_arguments>");
            foreach (var argument in ShellCommandArgumentsPrefix)
                builder.AppendLine($"      <arg>{EscapeXml(argument)}</arg>");
            builder.AppendLine("    </shell_command_arguments>");
        }
        builder.AppendLine($"    <current_date>{EscapeXml(CurrentDate)}</current_date>");
        builder.AppendLine($"    <timezone>{EscapeXml(Timezone)}</timezone>");
        if (OperatingSystem.Length > 0)
        {
            builder.AppendLine($"    <operating_system>{EscapeXml(OperatingSystem)}</operating_system>");
            builder.AppendLine($"    <os_version>{EscapeXml(OsVersion)}</os_version>");
            builder.AppendLine($"    <is_windows>{IsWindows.ToString().ToLowerInvariant()}</is_windows>");
            builder.AppendLine($"    <directory_separator>{EscapeXml(DirectorySeparator)}</directory_separator>");
            builder.AppendLine($"    <alt_directory_separator>{EscapeXml(AltDirectorySeparator)}</alt_directory_separator>");
            builder.AppendLine($"    <path_separator>{EscapeXml(PathSeparator)}</path_separator>");
        }
        if (workspace is { Folders.Count: > 0 })
        {
            var rootId = workspace.WorkingDirectory.RootId;
            var workspaceRoot = new EnvironmentPath(rootId, string.Empty);
            var workingDirectory = CodingWorkspacePathAccess.Display(workspace, workspace.WorkingDirectory);
            builder.AppendLine($"    <workspace_root>{EscapeXml(workspaceRoot.ToString())}</workspace_root>");
            builder.AppendLine("    <selected_workspace>");
            builder.AppendLine($"      <default_root_id>{EscapeXml(rootId.Value)}</default_root_id>");
            builder.AppendLine($"      <working_directory>{EscapeXml(workingDirectory)}</working_directory>");
            builder.AppendLine("      <roots>");
            foreach (var root in workspace.Folders)
            {
                var address = new EnvironmentPath(root.Id, string.Empty);
                builder.AppendLine(
                    $"        <root id=\"{EscapeXml(root.Id.Value)}\" label=\"{EscapeXml(root.DisplayName)}\" path=\"{EscapeXml(address.ToString())}\" access=\"{root.Access}\" />");
            }
            builder.AppendLine("      </roots>");
            builder.AppendLine("    </selected_workspace>");
        }
        if (Programs.Count > 0)
            builder.AppendLine($"    <provided_commands>{EscapeXml(string.Join(' ', Programs))}</provided_commands>");
        if (Shell.Length > 0)
        {
            builder.AppendLine("    <available_shells>");
            foreach (var shell in AvailableShells)
            {
                builder.AppendLine(
                    $"      <shell name=\"{EscapeXml(shell.Name)}\" executable=\"{EscapeXml(shell.Executable)}\" kind=\"{EscapeXml(shell.Kind)}\" source=\"{EscapeXml(shell.Source)}\" available=\"{shell.Available.ToString().ToLowerInvariant()}\" selected=\"{shell.Selected.ToString().ToLowerInvariant()}\" />");
            }
            builder.AppendLine("    </available_shells>");
        }
        builder.Append("  </environment_context>");

        return builder.ToString();
    }

    private static ShellInfo DetectShellInfo(EnvironmentContextConfig? config)
    {
        var candidates = new List<DetectedShell>();

        if (!string.IsNullOrWhiteSpace(config?.ShellExecutableOverride))
        {
            var executable = config.ShellExecutableOverride!;
            var kind = string.IsNullOrWhiteSpace(config.ShellKindOverride)
                ? InferShellKind(executable)
                : config.ShellKindOverride!;
            var prefix = (config.ShellCommandArgumentsPrefixOverride is { IsDefaultOrEmpty: false } overridePrefix ? overridePrefix.ToArray() : null)
                ?? GetDefaultShellArgumentsPrefix(kind);

            var selected = new DetectedShell(
                Name: Path.GetFileNameWithoutExtension(executable),
                Executable: executable,
                Kind: kind,
                Source: "config",
                Available: true,
                Selected: true);

            candidates.Add(selected);
            return new ShellInfo(
                selected.Name,
                selected.Executable,
                selected.Kind,
                prefix,
                candidates);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return DetectWindowsShellInfo(candidates);

        return DetectPosixShellInfo(candidates);
    }

    private static ShellInfo DetectPosixShellInfo(List<DetectedShell> candidates)
    {
        var shell = System.Environment.GetEnvironmentVariable("SHELL");
        AddPosixCandidate(candidates, shell, "SHELL");
        AddPosixCandidate(candidates, "/bin/zsh", "well_known");
        AddPosixCandidate(candidates, "/bin/bash", "well_known");
        AddPosixCandidate(candidates, "/bin/sh", "well_known");

        var selected = candidates.FirstOrDefault(candidate => candidate.Available && candidate.Kind == "posix")
            ?? candidates.FirstOrDefault(candidate => candidate.Available)
            ?? new DetectedShell("sh", "/bin/sh", "posix", "fallback", true, false);

        return BuildShellInfo(selected, candidates);
    }

    private static ShellInfo DetectWindowsShellInfo(List<DetectedShell> candidates)
    {
        AddWindowsPathCandidate(candidates, "pwsh", "PATH");
        AddWindowsPathCandidate(candidates, "powershell.exe", "PATH");

        var systemRoot = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(systemRoot))
        {
            AddWindowsFileCandidate(
                candidates,
                Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
                "well_known");
        }

        var comSpec = System.Environment.GetEnvironmentVariable("ComSpec");
        AddWindowsFileCandidate(candidates, comSpec, "ComSpec");
        AddWindowsPathCandidate(candidates, "cmd.exe", "PATH");

        var selected = candidates.FirstOrDefault(candidate => candidate.Available && candidate.Kind == "powershell")
            ?? candidates.FirstOrDefault(candidate => candidate.Available && candidate.Kind == "cmd")
            ?? candidates.FirstOrDefault(candidate => candidate.Available)
            ?? new DetectedShell("cmd", "cmd.exe", "cmd", "fallback", true, false);

        return BuildShellInfo(selected, candidates);
    }

    private static ShellInfo BuildShellInfo(DetectedShell selected, List<DetectedShell> candidates)
    {
        var selectedShell = selected with { Selected = true };
        var normalizedCandidates = candidates
            .Select(candidate => candidate.Executable == selected.Executable
                ? candidate with { Selected = true }
                : candidate with { Selected = false })
            .ToList();

        if (!normalizedCandidates.Any(candidate =>
                string.Equals(candidate.Executable, selectedShell.Executable, StringComparison.OrdinalIgnoreCase)))
        {
            normalizedCandidates.Add(selectedShell);
        }

        return new ShellInfo(
            selectedShell.Name,
            selectedShell.Executable,
            selectedShell.Kind,
            GetDefaultShellArgumentsPrefix(selectedShell.Kind),
            normalizedCandidates);
    }

    private static void AddPosixCandidate(List<DetectedShell> candidates, string? executable, string source)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return;

        var fullPath = Path.IsPathRooted(executable)
            ? executable
            : FindExecutableOnPath(executable);
        if (string.IsNullOrWhiteSpace(fullPath))
            return;

        AddCandidate(candidates, fullPath, source, IsExecutableFile(fullPath));
    }

    private static void AddWindowsPathCandidate(List<DetectedShell> candidates, string executable, string source)
    {
        var fullPath = FindExecutableOnPath(executable);
        if (!string.IsNullOrWhiteSpace(fullPath))
            AddCandidate(candidates, fullPath, source, true);
    }

    private static void AddWindowsFileCandidate(List<DetectedShell> candidates, string? executable, string source)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return;

        AddCandidate(candidates, executable, source, File.Exists(executable));
    }

    private static void AddCandidate(List<DetectedShell> candidates, string executable, string source, bool available)
    {
        if (candidates.Any(candidate => string.Equals(candidate.Executable, executable, StringComparison.OrdinalIgnoreCase)))
            return;

        candidates.Add(new DetectedShell(
            Name: Path.GetFileNameWithoutExtension(executable),
            Executable: executable,
            Kind: InferShellKind(executable),
            Source: source,
            Available: available,
            Selected: false));
    }

    private static string InferShellKind(string executable, bool? windows = null)
    {
        var name = Path.GetFileNameWithoutExtension(executable.Split('/', '\\')[^1]);

        if (name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("powershell", StringComparison.OrdinalIgnoreCase))
            return "powershell";

        if (name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
            return "cmd";

        if (name.Equals("sh", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("bash", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("zsh", StringComparison.OrdinalIgnoreCase))
            return "posix";

        return (windows ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) ? "cmd" : "posix";
    }

    private static IReadOnlyList<string> GetDefaultShellArgumentsPrefix(string shellKind)
        => shellKind switch
        {
            "powershell" => ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command"],
            "cmd" => ["/C"],
            _ => ["-lc"]
        };

    private static string? FindExecutableOnPath(string executable)
    {
        if (Path.IsPathRooted(executable))
            return File.Exists(executable) ? executable : null;

        var path = System.Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var names = GetExecutableCandidateNames(executable);
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate) && (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || IsExecutableFile(candidate)))
                    return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> GetExecutableCandidateNames(string executable)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || Path.HasExtension(executable))
            return [executable];

        var pathExt = System.Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = string.IsNullOrWhiteSpace(pathExt)
            ? [".exe", ".cmd", ".bat", ".ps1"]
            : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return extensions
            .Select(extension => executable + extension)
            .Prepend(executable)
            .ToArray();
    }

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
            return false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return true;

        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & UnixFileMode.UserExecute) != 0 ||
                   (mode & UnixFileMode.GroupExecute) != 0 ||
                   (mode & UnixFileMode.OtherExecute) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool DetectGitRepository()
    {
        return FindGitRoot() != null;
    }

    private static string FindWorkspaceRoot()
    {
        return FindGitRoot() ?? Directory.GetCurrentDirectory();
    }

    private static string? FindGitRoot()
    {
        try
        {
            var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (directory != null)
            {
                var gitPath = Path.Combine(directory.FullName, ".git");
                if (Directory.Exists(gitPath) || File.Exists(gitPath))
                    return directory.FullName;

                directory = directory.Parent;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string DetectOperatingSystem()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return "darwin";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return "linux";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return "windows";

        return "unknown";
    }

    private static string EscapeXml(string value)
    {
        return value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }
}

public sealed record DetectedShell(
    string Name,
    string Executable,
    string Kind,
    string Source,
    bool Available,
    bool Selected);

internal sealed record ShellInfo(
    string Name,
    string Executable,
    string Kind,
    IReadOnlyList<string> CommandArgumentsPrefix,
    IReadOnlyList<DetectedShell> AvailableShells);
