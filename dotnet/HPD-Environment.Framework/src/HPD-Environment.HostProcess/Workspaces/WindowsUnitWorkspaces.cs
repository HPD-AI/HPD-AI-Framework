namespace HPD.Environment.HostProcess;

using System.Runtime.Versioning;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.Windows;

/// <summary>
/// The folders of one execution unit on Windows, and the AppContainers in which its processes use them: one for those without internet, and one
/// for each filter. Programs of one AppContainer reach each other, so one that has no internet must not share it with one that has. All end
/// with the unit.
/// </summary>
internal sealed class WindowsUnitWorkspaces : IDisposable
{
    private static readonly SchemaId Schema = new("hpd.environment.host-process.workspace.v1");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IReadOnlyList<(string Path, bool Writable)> _roots;
    private readonly Dictionary<int, Container> _containers = [];
    private readonly WindowsUnitPrograms _programs;
    private bool _disposed;

    [SupportedOSPlatform("windows")]
    public WindowsUnitWorkspaces(IReadOnlyList<(string Path, bool Writable)> roots, IReadOnlyList<SandboxProgram>? programs = null)
    {
        _programs = new WindowsUnitPrograms(programs ?? []);
        if (roots.Any(root => !Path.IsPathFullyQualified(root.Path)))
            throw new ArgumentException("Live Windows workspaces require absolute paths.", nameof(roots));
        _roots = roots.Select(root => (Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path)), root.Writable)).ToArray();
        Paths = _roots.Select(root => root.Path).ToArray();
        for (int i = 0; i < Paths.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (WindowsSandboxWorkspace.ContainsDirectory(Paths[i], Paths[j]) ||
                    WindowsSandboxWorkspace.ContainsDirectory(Paths[j], Paths[i]))
                    throw new ArgumentException("Windows workspace roots must be disjoint.", nameof(roots));
            }
        }

        // Now, so that a folder that cannot be granted fails the unit and not its first process.
        _containers[NoFilter] = new Container(_roots, _programs.Needed);
    }

    private const int NoFilter = 0;

    public IReadOnlyList<string> Paths { get; }

    /// <summary>The folders in which the unit's processes look for programs first.</summary>
    public IReadOnlyList<string> Programs => _programs.Searched;

    /// <summary>The AppContainer for a process, its home folder, and the port in it that leads to the filter.</summary>
    [SupportedOSPlatform("windows")]
    public async Task<(WindowsAppContainerProfile Profile, WindowsSandboxHome Home, int? WayOut)> EnterAsync(int? filterPort, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_containers.TryGetValue(filterPort ?? NoFilter, out var container))
                _containers[filterPort ?? NoFilter] = container = new Container(_roots, _programs.Needed);
            if (filterPort is not { } port)
                return (container.Profile, container.Home, null);

            if (container.Relay is { Ended: true } ended)
            {
                container.Relay = null;
                ended.Dispose();
            }

            container.Relay ??= await WindowsNetworkRelay.StartAsync(container.Profile, port, cancellationToken).ConfigureAwait(false);
            return (container.Profile, container.Home, container.Relay.Port);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>What a unit's specification carries for one folder.</summary>
    public static ProviderExtensionData Extension(string path, bool writable) => new(
        HostProcessProviderDescriptor.ProviderId, Schema, new ContentType("text/plain"),
        Encoding.UTF8.GetBytes((writable ? "w" : "r") + path));

    /// <summary>The folders a unit's specification carries.</summary>
    public static IReadOnlyList<(string Path, bool Writable)> Read(ExecutionUnitSpec spec) => spec.ProviderExtensions
        .Where(extension => extension.SchemaId.Equals(Schema))
        .Select(extension => Encoding.UTF8.GetString(extension.Payload.Span))
        .Select(text => (text[1..], text[0] == 'w'))
        .ToArray();

    [SupportedOSPlatform("windows")]
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            List<Exception> failures = [];
            foreach (var container in _containers.Values)
            {
                try { container.Dispose(); }
                catch (Exception error) { failures.Add(error); }
            }

            if (failures.Count > 0)
                throw new AggregateException("Windows workspace grant cleanup failed.", failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One AppContainer, its access to each folder, and its way out if it has one.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class Container : IDisposable
    {
        private readonly List<IDisposable> _grants = [];

        public Container(IReadOnlyList<(string Path, bool Writable)> roots, IReadOnlyList<string> programs)
        {
            Profile = new WindowsAppContainerProfile();
            try
            {
                foreach (var (path, writable) in roots)
                    _grants.Add(new WindowsWorkspaceGrant(path, Profile.Sid, writable));
                foreach (string program in programs.Where(static program => !WindowsUnitPrograms.IsOpen(program)))
                {
                    try { _grants.Add(new WindowsWorkspaceGrant(program, Profile.Sid, writable: false)); }
                    catch (UnauthorizedAccessException error)
                    {
                        throw new SandboxRequestException(
                            SandboxErrorCodes.CapabilityUnsupported,
                            $"This user may not let sandboxes read '{program}', where a program is ({error.Message}). Copy it to a folder of the user's own.");
                    }
                }

                ShowFoldersAbove([.. roots.Select(static root => root.Path), .. programs]);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// What this user may not open, the top folders, an administrator opens once (<see cref="WindowsSandboxSetup"/>).
        /// </summary>
        private void ShowFoldersAbove(IReadOnlyList<string> granted)
        {
            var above = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in granted.Append(Path.Combine(Path.GetTempPath(), "x")))
            {
                for (string? folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)); folder is not null; folder = Path.GetDirectoryName(folder))
                    above.Add(folder);
            }

            foreach (string folder in above.Where(folder => !granted.Any(path => WindowsSandboxWorkspace.ContainsDirectory(path, folder))))
            {
                try
                {
                    if (WindowsFolderSight.Open(folder) is { } sight)
                        _grants.Add(sight);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
                {
                    // Not this user's folder, or one on a drive without access entries.
                }
            }
        }

        public WindowsAppContainerProfile Profile { get; }

        private WindowsSandboxHome? _home;

        /// <summary>Made for the first process.</summary>
        public WindowsSandboxHome Home => _home ??= new WindowsSandboxHome(Profile.Sid);

        public WindowsNetworkRelay? Relay { get; set; }

        public void Dispose()
        {
            Relay?.Dispose();
            List<Exception> failures = [];
            foreach (var grant in _grants)
            {
                try { grant.Dispose(); }
                catch (Exception error) { failures.Add(error); }
            }

            _grants.Clear();
            try { _home?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            Profile.Dispose();
            if (failures.Count > 0)
                throw new AggregateException(failures);
        }
    }
}
