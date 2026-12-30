namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

public abstract partial class ProvisionedEnvironment
{
    private readonly Lazy<IReadOnlyDictionary<string, AvailableProgram>> _programs;

    /// <summary>
    /// What sandboxes can run by name, beside what is there already. Every sandbox has all of them unless it names its own. <c>rg</c>, which also
    /// makes the search fast, is there from the start.
    /// </summary>
    public EnvironmentParts<ProgramDefinition> Programs { get; }

    /// <summary>The systems the sandboxes may turn out to run on.</summary>
    protected virtual IReadOnlyList<string> Systems { get; } = [ProgramFiles.LinuxX64, ProgramFiles.LinuxArm64];

    /// <summary>Whether sandboxes run on this machine itself, where a program stays where it is.</summary>
    protected virtual bool RunsHere => false;

    /// <param name="Builds">By system.</param>
    private sealed record AvailableProgram(ProgramDefinition Definition, SandboxProgram Program, IReadOnlyDictionary<string, EnvironmentProgram> Builds);

    /// <summary>The environment's programs for the system its sandboxes turned out to run on, and where they are to be put.</summary>
    internal IReadOnlyList<(EnvironmentProgram Program, string Folder)> ProgramsFor(string system) => _programs.Value
        .Select(program => (Build: program.Value.Builds.TryGetValue(system, out var build) ? build
            // Says why there is none, unless there need not be.
            : ProgramFiles.Resolve(program.Key, program.Value.Definition, system), Folder: FolderOf(program.Key)))
        .Where(static program => program.Build is not null).Select(static program => (program.Build!, program.Folder)).ToArray();

    private static string FolderOf(string program) => $"/opt/hpd-programs/{program}";

    private Dictionary<string, AvailableProgram> FindPrograms()
    {
        var found = new Dictionary<string, AvailableProgram>(StringComparer.Ordinal);
        foreach (var (name, definition) in Programs.Close())
        {
            // It must run on the system there turns out to be, which is not known yet, and not on the others.
            var builds = new Dictionary<string, EnvironmentProgram>(StringComparer.Ordinal);
            AgentEnvironmentException? none = null;
            foreach (string system in Systems)
            {
                try
                {
                    if (ProgramFiles.Resolve(name, definition, system) is { } build)
                        builds.Add(system, build);
                }
                catch (AgentEnvironmentException error) when (error.Code == EnvironmentErrorCodes.FeatureMissing) { none ??= error; }
            }

            if (builds.Count == 0)
            {
                if (none is not null)
                    throw none;
                continue;
            }

            var any = builds.Values.First();
            if (builds.Values.Any(build => !CanProtect(name, definition, build)))
                continue;
            string at = RunsHere ? any.Source : any.IsFolder ? FolderOf(name) : $"{FolderOf(name)}/{name}";
            found.Add(name, new(definition, any.Placed(at), builds));
        }

        foreach (var same in found.SelectMany(static program => program.Value.Program.Commands.Keys.Select(command => (command, program.Key)))
                     .GroupBy(static command => command.command, StringComparer.OrdinalIgnoreCase).Where(static same => same.Count() > 1))
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.PartExists, $"Programs {string.Join(" and ", same.Select(static one => $"'{one.Key}'"))} have the same command '{same.Key}'.");
        return found;
    }

    /// <summary>Whether nobody can change the program through a folder. Throws where it must be there, unless it is optional.</summary>
    private bool CanProtect(string name, ProgramDefinition definition, EnvironmentProgram program)
    {
        foreach (var (folder, about) in Folders)
        {
            string path = ProgramFiles.Real(about.Path);
            // A rule keeps it from being written where it is in a folder, and Windows has none for that.
            if (!Contains(program.Source, path) && (!Contains(path, program.Source) || !(RunsHere && OperatingSystem.IsWindows())))
                continue;
            if (definition.Optional)
                return false;
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.LimitNotEnforceable,
                $"Program '{name}' and folder '{folder}' overlap, so who can write to the folder could change the program. Put it elsewhere.");
        }

        return true;
    }

    /// <summary>Gives a sandbox its programs, and keeps the others out of it where they are not simply part of this machine.</summary>
    /// <param name="names">Null is all of them.</param>
    private SandboxSessionRequest WithPrograms(SandboxSessionRequest request, IReadOnlyList<string>? names)
    {
        var programs = _programs.Value;
        var rules = new List<PathAccessRule>(request.Isolation.Filesystem.Rules);
        foreach (var (name, program) in programs)
        {
            if (!RunsHere && names?.Contains(name) == false)
                rules.Add(new() { Kind = PathAccessRuleKind.DenyRead, Path = new HostPath(FolderOf(name)) });
            foreach (var build in program.Builds.Values)
            {
                foreach (var (folder, about) in Folders)
                {
                    string path = ProgramFiles.Real(about.Path);
                    if (Contains(path, build.Source))
                        rules.Add(new()
                        {
                            Kind = PathAccessRuleKind.DenyWrite,
                            Path = new HostPath(RunsHere ? build.Source
                                : $"{ExecutionPath(folder, about)}/{Path.GetRelativePath(path, build.Source).Replace(Path.DirectorySeparatorChar, '/')}"),
                        });
                }
            }
        }

        return request with
        {
            Programs = programs.Where(program => names?.Contains(program.Key) != false).Select(static program => program.Value.Program).ToArray(),
            Isolation = request.Isolation with { Filesystem = request.Isolation.Filesystem with { Rules = rules } },
        };
    }

    private void CheckProgramNames(string what, IReadOnlyList<string>? names)
    {
        if (names?.FirstOrDefault(name => !Programs.Any(program => program.Key == name)) is { } unknown)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, $"{what} names program '{unknown}', which the environment does not have.");
    }

    private IEnumerable<string> ProgramNames(IReadOnlyList<string>? names) =>
        _programs.Value.Keys.Where(name => names?.Contains(name) != false);
}
