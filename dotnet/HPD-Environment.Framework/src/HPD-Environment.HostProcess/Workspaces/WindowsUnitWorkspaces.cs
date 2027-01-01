namespace HPD.Environment.HostProcess;

using System.Runtime.Versioning;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing;
using HPD.Environment.Sandboxing.Platforms.Windows;

/// <summary>
/// The folders of one execution unit on Windows, and the sandboxes in which its processes use them: one for those without internet, and one
/// for each filter. Programs of one sandbox reach each other, so one that has no internet must not share it with one that has. All end
/// with the unit.
/// <para>
/// A sandbox is a container where Windows has them, and an AppContainer elsewhere, and always for programs on a desktop of their own: a container
/// keeps them from windows outside of it, and it is not known yet what that means for who drives them from there.
/// </para>
/// </summary>
internal sealed class WindowsUnitWorkspaces : IDisposable
{
    private static readonly SchemaId Schema = new("hpd.environment.host-process.workspace.v1");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IReadOnlyList<(string Path, bool Writable)> _roots;
    private readonly Dictionary<(int Filter, bool Container), Sandbox> _sandboxes = [];
    private readonly Dictionary<int, Sandbox> _offered = [];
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
        _sandboxes[(NoFilter, WindowsContainer.IsAvailable)] = Make(WindowsContainer.IsAvailable);
    }

    [SupportedOSPlatform("windows")]
    private Sandbox Make(bool container) =>
        container ? new InContainer(_roots, _programs.Needed) : new InAppContainer(_roots, _programs.Needed);

    private const int NoFilter = 0;

    public IReadOnlyList<string> Paths { get; }

    /// <summary>The folders in which the unit's processes look for programs first.</summary>
    public IReadOnlyList<string> Programs => _programs.Searched;

    /// <summary>The sandbox for a process, its home folder, and the port in it that leads to the filter.</summary>
    /// <param name="onDesktop">Whether it starts on a desktop of the unit's own.</param>
    /// <param name="ports">The ports it offers outside of the sandbox.</param>
    [SupportedOSPlatform("windows")]
    public async Task<(WindowsConfinement Sandbox, WindowsSandboxHome Home, int? WayOut)> EnterAsync(
        int? filterPort, bool onDesktop, IReadOnlyList<int> ports, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var kind = (filterPort ?? NoFilter, WindowsContainer.IsAvailable && !onDesktop);
            if (!_sandboxes.TryGetValue(kind, out var sandbox))
                _sandboxes[kind] = sandbox = Make(kind.Item2);
            foreach (int offered in ports)
                _offered[offered] = sandbox;
            if (filterPort is not { } port)
                return (sandbox.Confinement, sandbox.Home, null);

            if (sandbox.Relay is { Ended: true } ended)
            {
                sandbox.Relay = null;
                ended.Dispose();
            }

            sandbox.Relay ??= await WindowsNetworkRelay.StartAsync(
                sandbox.Confinement, sandbox.RelayProgram, sandbox.Home.Temporary, port, cancellationToken).ConfigureAwait(false);
            return (sandbox.Confinement, sandbox.Home, sandbox.Relay.Port);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Connects to a port that one of the unit's processes offers.</summary>
    /// <exception cref="IOException">Nothing answers there.</exception>
    [SupportedOSPlatform("windows")]
    public async Task<Stream> ConnectAsync(int port, CancellationToken cancellationToken)
    {
        Sandbox? sandbox;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_offered.TryGetValue(port, out sandbox))
                throw SandboxPorts.NothingAnswers(port);
            _ = sandbox.RelayProgram;
        }
        finally
        {
            _gate.Release();
        }

        return await WindowsSandboxConnection.OpenAsync(
            sandbox.Confinement, sandbox.RelayProgram, sandbox.Home.Temporary, port, cancellationToken).ConfigureAwait(false);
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
            foreach (var sandbox in _sandboxes.Values)
            {
                try { sandbox.Dispose(); }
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

    /// <summary>One sandbox, and its way out if it has one.</summary>
    [SupportedOSPlatform("windows")]
    private abstract class Sandbox : IDisposable
    {
        public abstract WindowsConfinement Confinement { get; }

        public abstract WindowsSandboxHome Home { get; }

        public WindowsNetworkRelay? Relay { get; set; }

        /// <summary>The folder with the program that carries connections.</summary>
        public abstract string RelayProgram { get; }

        public abstract void Dispose();
    }

    /// <summary>Every folder above these, and none that is in one of them.</summary>
    private static IEnumerable<string> FoldersAbove(IReadOnlyList<string> granted, string home)
    {
        var above = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in granted.Append(home))
        {
            for (string? folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)); folder is not null; folder = Path.GetDirectoryName(folder))
                above.Add(folder);
        }

        return above.Where(folder => !granted.Any(path => WindowsSandboxWorkspace.ContainsDirectory(path, folder)));
    }

    /// <summary>A container. Nothing of the folders themselves is changed for it, so nothing has to be taken back, also not after a crash.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class InContainer : Sandbox
    {
        private readonly WindowsContainer _container;
        private readonly WindowsSandboxWorkspace? _relay;

        public InContainer(IReadOnlyList<(string Path, bool Writable)> roots, IReadOnlyList<string> programs)
        {
            foreach (var (path, _) in roots)
            {
                if (!Directory.Exists(path))
                    throw new DirectoryNotFoundException($"The folder '{path}' does not exist.");
            }

            string[] read =
            [
                .. roots.Where(static root => !root.Writable).Select(static root => root.Path), .. programs,
                // Every user can read these. Some programs are installed in a way that AppContainers cannot, and for them a container is one.
                .. new[] { System.Environment.SpecialFolder.ProgramFiles, System.Environment.SpecialFolder.ProgramFilesX86 }
                    .Select(System.Environment.GetFolderPath).Where(static folder => folder.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase),
            ];
            string[] write = [.. roots.Where(static root => root.Writable).Select(static root => root.Path)];
            Home = WindowsSandboxHome.ForContainer(read);
            try
            {
                _relay = WindowsSandboxWorkspace.Create();
                RelayProgram = WindowsNetworkRelay.PutProgram(Path.Combine(_relay.Path, "relay"));
                _container = WindowsContainer.Create([.. write, Home.Path], [.. read, RelayProgram],
                    [.. FoldersAbove([.. write, .. read], Home.Path)]);
                Home.Prepare(_container);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public override WindowsConfinement Confinement => _container;

        public override WindowsSandboxHome Home { get; }

        public override string RelayProgram { get; } = "";

        public override void Dispose()
        {
            Relay?.Dispose();
            _container?.Dispose();
            _relay?.Dispose();
            Home.Dispose();
        }
    }

    /// <summary>One AppContainer, and its access to each folder.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class InAppContainer : Sandbox
    {
        private readonly List<IDisposable> _grants = [];

        public InAppContainer(IReadOnlyList<(string Path, bool Writable)> roots, IReadOnlyList<string> programs)
        {
            _profile = new WindowsAppContainerProfile();
            try
            {
                foreach (var (path, writable) in roots)
                    _grants.Add(new WindowsWorkspaceGrant(path, _profile.Sid, writable));
                foreach (string program in programs.Where(static program => !WindowsUnitPrograms.IsOpen(program)))
                {
                    try { _grants.Add(new WindowsWorkspaceGrant(program, _profile.Sid, writable: false)); }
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
            foreach (string folder in FoldersAbove(granted, Path.Combine(Path.GetTempPath(), "x")))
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

        private readonly WindowsAppContainerProfile _profile;

        public override WindowsConfinement Confinement => _profile;

        private WindowsSandboxHome? _home;

        /// <summary>Made for the first process.</summary>
        public override WindowsSandboxHome Home => _home ??= new WindowsSandboxHome(_profile);

        private WindowsSandboxWorkspace? _relay;
        private string? _relayProgram;

        public override string RelayProgram => _relayProgram ??= WindowsNetworkRelay.PutProgram(
            Path.Combine((_relay ??= WindowsSandboxWorkspace.Create(_profile.Sid)).Path, "relay"));

        public override void Dispose()
        {
            Relay?.Dispose();
            List<Exception> failures = [];
            foreach (var grant in _grants)
            {
                try { grant.Dispose(); }
                catch (Exception error) { failures.Add(error); }
            }

            _grants.Clear();
            try { _relay?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            try { _home?.Dispose(); }
            catch (Exception error) { failures.Add(error); }
            _profile.Dispose();
            if (failures.Count > 0)
                throw new AggregateException(failures);
        }
    }
}
