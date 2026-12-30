namespace HPD.Environment.Contracts;

/// <summary>
/// A program of this machine that the environment's sandboxes can run by name. It brings no rights: it runs under the limits of the sandbox and
/// the agent that start it, and nobody in a sandbox can change it. It is a file, whose command is the program's name in the environment, or a
/// folder, which says in <see cref="Commands"/> what runs.
/// </summary>
/// <example><c>environment.Programs["ffmpeg"] = "/opt/ffmpeg/bin/ffmpeg";</c></example>
public record ProgramDefinition : EnvironmentPartDefinition
{
    /// <summary>A program that says in <see cref="For"/> where it is.</summary>
    public ProgramDefinition()
    {
    }

    /// <param name="path">The file or folder, for every system in <see cref="For"/> that is not named there.</param>
    public ProgramDefinition(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
    }

    public sealed override string Kind => EnvironmentPartKinds.Program;

    /// <summary>The full path on this machine.</summary>
    public string? Path { get; }

    /// <summary>
    /// Its builds, by system: <c>linux-x64</c>, <c>linux-arm64</c>, <c>osx-x64</c>, <c>osx-arm64</c>, <c>win-x64</c> or <c>win-arm64</c>. An
    /// environment that is a container or a virtual machine needs one for Linux, whatever this machine is.
    /// </summary>
    public IReadOnlyDictionary<string, string> For { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// For a folder: the files in it that run by their name, such as <c>bin/company</c>, always with '/'. On Windows <c>.exe</c> can be left out.
    /// </summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    /// <summary>Left out, and not refused, where there is no build for the system.</summary>
    public bool Optional { get; init; }

    /// <summary>The full path of the build for a system; null when there is none. Asked when an environment opens.</summary>
    public virtual string? Find(string system) =>
        For.TryGetValue(system, out string? path) ? System.IO.Path.GetFullPath(path) : Path;

    public static implicit operator ProgramDefinition(string path) => new(path);
}

/// <summary>A program as the processes of a sandbox find it.</summary>
public sealed record SandboxProgram
{
    /// <summary>The file or folder it is, where the sandbox runs.</summary>
    public required string Path { get; init; }

    /// <summary>What runs, by command: full paths where the sandbox runs.</summary>
    public required IReadOnlyDictionary<string, string> Commands { get; init; }
}
