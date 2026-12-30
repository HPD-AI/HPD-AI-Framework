namespace HPD.Environment.Runtime;

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HPD.Environment.Contracts;

/// <summary>A program of an environment, with its build for one system.</summary>
/// <param name="Source">The file or folder on this machine.</param>
/// <param name="Commands">For a folder: what runs, as paths in it with '/'. Empty for a file, whose command is the name.</param>
internal sealed record EnvironmentProgram(string Name, string Source, IReadOnlyDictionary<string, string> Commands)
{
    public bool IsFolder => Commands.Count > 0;

    /// <summary>The program where a sandbox runs.</summary>
    /// <param name="at">Where the folder is there or, for a file, the file.</param>
    public SandboxProgram Placed(string at) => new()
    {
        Path = at,
        Commands = IsFolder
            ? Commands.ToDictionary(command => command.Key, command => $"{at}/{command.Value}", StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal) { [Name] = at },
    };
}

/// <summary>Finds programs on this machine and keeps what a sandbox needs of them beside it.</summary>
internal static class ProgramFiles
{
    public const string LinuxX64 = "linux-x64";
    public const string LinuxArm64 = "linux-arm64";

    public static string ThisSystem { get; } =
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + Name(RuntimeInformation.OSArchitecture);

    public static string Linux(Architecture architecture) => "linux-" + Name(architecture);

    private static string Name(Architecture architecture) => architecture.ToString().ToLowerInvariant();

    /// <summary>
    /// Files made for sandboxes. They stay, so that the next sandbox has them at once. It is not a temporary folder, because on some systems
    /// sandboxes can write to those, and what one had changed there another would run.
    /// </summary>
    public static string Cache
    {
        get
        {
            string data = System.Environment.GetFolderPath(
                System.Environment.SpecialFolder.LocalApplicationData, System.Environment.SpecialFolderOption.DoNotVerify);
            return data.Length > 0
                ? Path.Combine(data, "HPD", "programs")
                : throw new InvalidOperationException("Programs need a folder of the user's own for their files, and this user has none. Set HOME.");
        }
    }

    /// <summary>Throws unless the commands of a definition can be used.</summary>
    public static void Check(string name, ProgramDefinition program)
    {
        foreach (string path in program.Commands)
        {
            string command = path[(path.LastIndexOf('/') + 1)..];
            if (command.Length == 0 || !char.IsAsciiLetterOrDigit(command[0]) ||
                command.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.' or '+')))
                throw new ArgumentException($"Program '{name}': '{command}' is not a command: use letters, digits, '-', '_', '.' or '+'.", nameof(program));
            if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Split('/').Any(static part => part is "" or "." or ".." || part.Contains(':')))
                throw new ArgumentException($"Program '{name}': '{path}' is not a path in its folder with '/'.", nameof(program));
        }
    }

    /// <summary>The build for a system; null when an optional program has none.</summary>
    public static EnvironmentProgram? Resolve(string name, ProgramDefinition program, string system)
    {
        if (program.Find(system) is not { } path)
            return program.Optional ? null : throw Refused(EnvironmentErrorCodes.FeatureMissing, $"it has no build for '{system}', where this environment's sandboxes run.");
        path = Real(Path.GetFullPath(path));
        if (program.Commands.Count == 0)
        {
            if (Directory.Exists(path))
                throw Refused(EnvironmentErrorCodes.PartMissing, $"'{path}' is a folder, so {nameof(ProgramDefinition.Commands)} must say what runs in it.");
            CheckFile(path);
            return new EnvironmentProgram(name, path, new Dictionary<string, string>());
        }

        if (!Directory.Exists(path))
            throw Refused(EnvironmentErrorCodes.PartMissing, $"there is no folder '{path}'.");
        var commands = new SortedDictionary<string, string>(StringComparer.Ordinal);
        bool windows = system.StartsWith("win-", StringComparison.Ordinal);
        foreach (string inside in program.Commands)
        {
            string file = windows && !File.Exists(Path.Combine(path, inside)) ? inside + ".exe" : inside;
            CheckFile(Path.Combine(path, file));
            if (!commands.TryAdd(windows ? Path.GetFileNameWithoutExtension(file) : Path.GetFileName(file), file))
                throw Refused(EnvironmentErrorCodes.PartExists, $"two of its commands are called '{Path.GetFileName(file)}'.");
        }

        return new EnvironmentProgram(name, path, commands);

        void CheckFile(string file)
        {
            if (!File.Exists(file))
                throw Refused(EnvironmentErrorCodes.PartMissing, $"there is no file '{file}'.");
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                throw Refused(EnvironmentErrorCodes.PartMissing, $"'{file}' is not marked as a program (chmod +x).");
            if (MadeFor(file) is { } made && !Runs(made, system))
                throw Refused(EnvironmentErrorCodes.FeatureMissing, $"'{file}' is for '{made}', and this environment's sandboxes run on '{system}'.");
        }

        AgentEnvironmentException Refused(string code, string why) => new(code, $"Program '{name}': {why}");
    }

    private static bool Runs(string made, string system) => made == system ||
        // These two systems also run what was made for their older processor.
        (made, system) is ("osx-x64", "osx-arm64") or ("win-x64", "win-arm64") ||
        made == system[..system.IndexOf('-')];

    /// <summary>What a file says it was made for; null when it does not, as a script.</summary>
    internal static string? MadeFor(string file)
    {
        Span<byte> start = stackalloc byte[64];
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length)
            return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(start) == 0x7f454c46)
            return BinaryPrimitives.ReadUInt16LittleEndian(start[18..]) switch { 62 => LinuxX64, 183 => LinuxArm64, _ => "another processor" };
        switch (BinaryPrimitives.ReadUInt32LittleEndian(start))
        {
            case 0xfeedfacf:
                return BinaryPrimitives.ReadUInt32LittleEndian(start[4..]) switch { 0x01000007 => "osx-x64", 0x0100000c => "osx-arm64", _ => "another processor" };
            // Several builds in one file. A Java class starts the same way, and has a version where this has a small count.
            case 0xbebafeca when BinaryPrimitives.ReadUInt32BigEndian(start[4..]) < 20:
                return "osx";
        }

        if (start[0] != 'M' || start[1] != 'Z')
            return null;
        stream.Position = BinaryPrimitives.ReadUInt32LittleEndian(start[60..]);
        Span<byte> header = stackalloc byte[6];
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
            return null;
        // One for the 32-bit system runs on every Windows.
        return BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) switch { 0x8664 => "win-x64", 0xaa64 => "win-arm64", _ => "win" };
    }

    /// <summary>A folder of its own with a copy of a file, under the name of its command.</summary>
    public static string CopyOf(string file, string command)
    {
        var info = new FileInfo(file);
        return Keep($"{command}\n{info.FullName}\n{info.Length}\n{info.LastWriteTimeUtc.Ticks}", folder =>
        {
            string name = OperatingSystem.IsWindows() ? command + info.Extension : command;
            info.CopyTo(Path.Combine(folder, name));
        });
    }

    /// <summary>A folder with a link for each command.</summary>
    public static string LinksTo(IEnumerable<SandboxProgram> programs)
    {
        var commands = programs.SelectMany(static program => program.Commands).OrderBy(static command => command.Key, StringComparer.Ordinal).ToArray();
        return Keep(string.Join('\n', commands.Select(static command => $"{command.Key}\t{command.Value}")), folder =>
        {
            foreach (var (command, path) in commands)
                File.CreateSymbolicLink(Path.Combine(folder, command), path);
        });
    }

    /// <summary>The folder with these contents. It is made once, and appears only when it is complete.</summary>
    /// <param name="key">What decides the contents.</param>
    public static string Keep(string key, Action<string> fill)
    {
        string cache = Cache;
        string folder = Path.Combine(cache, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]);
        if (Directory.Exists(folder))
            return folder;
        string making = Path.Combine(cache, $".{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(making);
        else
            Directory.CreateDirectory(making, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        try
        {
            fill(making);
            Directory.Move(making, folder);
        }
        catch (IOException) when (Directory.Exists(folder))
        {
            // Another process was faster, with the same contents.
            Directory.Delete(making, recursive: true);
        }
        catch
        {
            Directory.Delete(making, recursive: true);
            throw;
        }

        return folder;
    }

    /// <summary>The path without links, of which every part can be one.</summary>
    public static string Real(string path)
    {
        string root = Path.GetPathRoot(path)!;
        string real = root;
        foreach (string part in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, part);
            FileSystemInfo info = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
            if (info.Exists && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                real = Real(target.FullName);
        }

        return real;
    }
}
