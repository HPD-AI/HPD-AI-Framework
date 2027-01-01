namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// An environment over one sandbox provider. Agents with the same rights share an execution unit; an agent with other
/// rights gets a unit of its own, created with only the folders and the internet access it was granted. The limits are
/// therefore part of the unit, and no single process has to be trusted to carry them.
/// </summary>
public abstract partial class ProvisionedEnvironment : IAgentEnvironment
{
    private readonly bool _singleFolder;
    private readonly Lazy<EnvironmentFeatures> _features;

    /// <param name="folder">The only folder, named <c>default</c>; null when the environment has none or names them.</param>
    protected ProvisionedEnvironment(string? folder)
    {
        Folders = new EnvironmentParts<FolderDefinition>(CheckNewFolder);
        Sandboxes = new EnvironmentParts<SandboxDefinition>(CheckSandbox);
        Desktops = new EnvironmentParts<DesktopDefinition>((name, desktop) => CheckDesktop(name, desktop, Desktops!));
        Services = new EnvironmentParts<ServiceDefinition>(CheckService);
        Programs = new EnvironmentParts<ProgramDefinition>(ProgramFiles.Check);
        _programs = new(() =>
        {
            Folders.Close();
            return FindPrograms();
        });
        if (folder is not null)
        {
            Folders.AddUnchecked(EnvironmentPartNames.Default, new FolderDefinition(folder));
            _singleFolder = true;
        }

        _features = new Lazy<EnvironmentFeatures>(() =>
        {
            CheckParts();
            Folders.Close();
            return Describe(Sandboxes.Close(), Desktops.Close(), Services.Close());
        });
    }

    /// <summary>The folders agents can be granted. Use it, or the constructor's single folder, not both.</summary>
    public EnvironmentParts<FolderDefinition> Folders { get; }

    /// <summary>
    /// Sandboxes besides the default one, which always exists and has the environment's own settings. More can be created while the environment
    /// is open.
    /// </summary>
    public EnvironmentParts<SandboxDefinition> Sandboxes { get; }

    /// <summary>
    /// Desktops, each a unit of its own beside the sandboxes. An agent uses one only when it was given it. More can be created while the
    /// environment is open.
    /// </summary>
    public EnvironmentParts<DesktopDefinition> Desktops { get; }

    /// <summary>
    /// What runs beside the sandboxes, such as a database or a browser. An agent's tools reach one only when the agent was given it. More can be created
    /// while the environment is open.
    /// </summary>
    public EnvironmentParts<ServiceDefinition> Services { get; }

    /// <summary>Internet access of every sandbox that sets none of its own.</summary>
    public SandboxInternet Internet
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            CheckInternet($"Sandbox '{EnvironmentPartNames.Default}'", value);
            field = value;
        }
    } = SandboxInternet.Blocked;

    public EnvironmentFeatures Features => _features.Value;

    /// <summary>Whether a client may approve a command that needs more than its agent was granted.</summary>
    protected virtual bool EscapeOffered => false;

    /// <summary>The internet modes a sandbox can have.</summary>
    protected abstract IReadOnlyList<NetworkEgressMode> InternetModes { get; }

    /// <summary>The process policy of every unit, before folders and internet access.</summary>
    protected abstract ProcessIsolationPolicy BaseIsolation { get; }

    /// <summary>Why the environment cannot hold this folder; null when it can.</summary>
    protected virtual string? RejectFolder(string name, FolderDefinition folder) => null;

    /// <summary>Why the environment cannot hold this desktop; null when it can.</summary>
    protected virtual string? RejectDesktop(string name, DesktopDefinition desktop) => "it offers no desktops.";

    /// <summary>Why a desktop cannot have this folder; null when it can.</summary>
    protected virtual string? RejectDesktopFolder(string name, FolderDefinition folder) => null;

    /// <summary>Why desktops cannot have programs; null when they can.</summary>
    protected virtual string? RejectDesktopPrograms => null;

    /// <summary>Why processes of a sandbox cannot offer ports; null when it has a network of its own, where nothing else reaches them.</summary>
    protected virtual string? RejectPorts(SandboxInternet internet) => internet.Mode == NetworkEgressMode.Unrestricted
        ? "a sandbox with all of the internet has no network of its own, so other programs could use them. Name the domains instead." : null;

    /// <summary>Why programs of a sandbox cannot have pipes with names of their own; null when they can, or have no need of it.</summary>
    protected virtual string? RejectPipeNames(SandboxApps apps) => null;

    /// <summary>Why programs of a sandbox cannot be let use Unix sockets among each other without reaching others; null when they can.</summary>
    protected virtual string? RejectUnixSockets(SandboxInternet internet) => null;

    /// <summary>Lets the programs of a sandbox use Unix sockets, with none but their own in reach.</summary>
    protected virtual ProcessIsolationPolicy AllowUnixSockets(ProcessIsolationPolicy isolation) =>
        isolation with { UnixSockets = new UnixSocketAccessPolicy { AllowAll = true } };

    /// <summary>The internet access of every desktop.</summary>
    protected virtual SandboxInternet DesktopInternet => SandboxInternet.Blocked;

    /// <summary>Whether a program that drives a desktop's apps works inside the desktop's limits.</summary>
    protected virtual bool DesktopClientsConfined => true;

    /// <summary>How a desktop starts.</summary>
    /// <param name="request">Its folders, internet access and base policy.</param>
    protected virtual DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => throw new NotSupportedException();

    /// <summary>The processor, memory and storage of a unit; the provider decides what is left out.</summary>
    protected virtual ResourceQuotaPolicy UnitResources => ResourceQuotaPolicy.Default;

    /// <summary>The provider of every sandbox and desktop of one open environment.</summary>
    protected abstract ISandboxProvisioningProvider CreateProvider();

    /// <summary>Where a folder is inside a unit.</summary>
    protected abstract string ExecutionPath(string name, FolderDefinition folder);

    /// <summary>Hides folders the unit's agent was not granted, where a unit could otherwise see them.</summary>
    protected virtual ProcessIsolationPolicy Hide(
        ProcessIsolationPolicy isolation, IReadOnlyList<FolderDefinition> notGranted) => isolation;

    public ValueTask<IEnvironmentSession> OpenAsync(
        EnvironmentOpenRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RuntimeId, nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        if (request.ReconnectTo is { } previous)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.ReconnectFailed, $"This environment does not keep sessions, so '{previous}' cannot be reopened.");
        CheckFoldersApart();
        CheckParts();
        return ValueTask.FromResult<IEnvironmentSession>(
            new ProvisionedEnvironmentSession(this, Folders.Close(), Sandboxes.Close(), Desktops.Close(), Services.Close()));
    }

    internal bool AllowsEscape => EscapeOffered;

    internal bool CanBlockInternet => InternetModes.Contains(NetworkEgressMode.Blocked);

    internal SandboxInternet InternetOf(SandboxDefinition sandbox) => sandbox.Internet ?? Internet;

    internal ProvisionedPlace CreatePlace() => new(CreateProvider);

    /// <summary>Opens a sandbox with exactly these rights.</summary>
    internal Task<ProvisionedUnit> OpenUnitAsync(
        ProvisionedPlace place,
        IReadOnlyList<GrantedFolder> granted,
        IReadOnlyList<FolderDefinition> notGranted,
        SandboxInternet internet,
        IReadOnlyList<string>? programs,
        CancellationToken cancellationToken) => place.OpenAsync(Request(granted, notGranted, internet, programs), cancellationToken);

    /// <summary>Starts a desktop.</summary>
    internal async Task<OpenDesktop> OpenDesktopAsync(
        ProvisionedPlace place, string name, DesktopDefinition desktop, CancellationToken cancellationToken)
    {
        var has = FoldersOf(desktop).ToHashSet(StringComparer.Ordinal);
        var plan = PlanDesktop(desktop, Request(
            Folders.Where(folder => has.Contains(folder.Key)).Select(folder => new GrantedFolder(
                folder.Key, folder.Value, folder.Value.ReadOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite)).ToArray(),
            Folders.Where(folder => !has.Contains(folder.Key)).Select(folder => folder.Value).ToArray(),
            DesktopInternet,
            RejectDesktopPrograms is null ? desktop.Programs : []));
        IDisposable? claim = plan.Claim?.Invoke();
        try
        {
            var unit = await place.OpenAsync(plan.Request, cancellationToken).ConfigureAwait(false);
            return new OpenDesktop(name, desktop, plan, unit, claim, has, DesktopClientsConfined);
        }
        catch
        {
            claim?.Dispose();
            throw;
        }
    }

    /// <summary>Starts a service.</summary>
    internal async Task<OpenService> OpenServiceAsync(
        ProvisionedPlace place, string name, ServiceDefinition service, CancellationToken cancellationToken)
    {
        var start = new ServiceStart(name, RunsHere, async (needs, token) =>
        {
            var sandbox = service.Sandbox ?? throw new InvalidOperationException(
                $"Service '{name}' opens a sandbox and does not say which one. Set {nameof(ServiceDefinition.Sandbox)} in its definition.");
            var has = (sandbox.Folders ?? Folders.Select(static folder => folder.Key)).ToHashSet(StringComparer.Ordinal);
            var request = Request(
                Folders.Where(folder => has.Contains(folder.Key)).Select(folder => new GrantedFolder(
                    folder.Key, folder.Value, folder.Value.ReadOnly || sandbox.ReadOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite)).ToArray(),
                Folders.Where(folder => !has.Contains(folder.Key)).Select(static folder => folder.Value).ToArray(),
                InternetOf(sandbox),
                sandbox.Programs);
            if (needs.UnixSockets)
            {
                if (RejectUnixSockets(InternetOf(sandbox)) is { } reason)
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.FeatureMissing, $"Service '{name}': its programs cannot have Unix sockets: {reason}");
                request = request with { Isolation = AllowUnixSockets(request.Isolation) };
            }

            if (needs.OwnMachNames.Count > 0)
            {
                if (needs.OwnMachNames.FirstOrDefault(static own => !IsOwnMachName(own)) is { } wrong)
                    throw new SandboxRequestException(
                        SandboxErrorCodes.RequestInvalid,
                        $"Service '{name}': '{wrong}' is not a name of its programs. It takes at least three parts, as in 'org.example.Browser.*', and none of the system's.");
                request = request with
                {
                    Isolation = request.Isolation with
                    {
                        Interactive = request.Isolation.Interactive with { OwnMachNames = [.. needs.OwnMachNames] },
                    },
                };
            }

            if (needs.OwnPorts.Any(static port => port is < 1024 or > ushort.MaxValue))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{name}': a port of its own is between 1024 and 65535.");
            if (needs.Apps != SandboxApps.None || needs.OwnPorts.Count > 0)
                request = request with
                {
                    Isolation = request.Isolation with { Interactive = request.Isolation.Interactive with { Apps = needs.Apps, OwnPorts = [.. needs.OwnPorts] } },
                };

            if (needs.OwnPipeNames && RejectPipeNames(needs.Apps) is { } closed)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.FeatureMissing, $"Service '{name}': its programs cannot have pipes with names of their own: {closed}");
            if (needs.Processes.Any(static process => process.Ports.Count > 0) && RejectPorts(InternetOf(sandbox)) is { } refusal)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.FeatureMissing, $"Service '{name}': its processes cannot offer ports: {refusal}");
            return await place.OpenAsync(request with { Processes = needs.Processes }, token).ConfigureAwait(false);
        });
        try
        {
            var value = await service.StartObjectAsync(start, cancellationToken).ConfigureAwait(false) ??
                throw new InvalidOperationException($"Service '{name}' started as null.");
            return new OpenService(name, value, start.Unit);
        }
        catch
        {
            if (start.Unit is { } unit)
                await unit.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsOwnMachName(string name)
    {
        string own = name.EndsWith(".*", StringComparison.Ordinal) ? name[..^2] : name;
        string[] parts = own.Split('.');
        return parts.Length >= 3 && !own.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase) &&
            parts.All(static part => part.Length > 0 && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    private sealed class ServiceStart(
        string name, bool onThisMachine, Func<ServiceSandboxRequest, CancellationToken, Task<ProvisionedUnit>> open) : IServiceStart
    {
        public string Name => name;
        public bool OnThisMachine => onThisMachine;
        public ProvisionedUnit? Unit { get; private set; }

        public async ValueTask<IServiceSandbox> OpenSandboxAsync(
            ServiceSandboxRequest? request = null, CancellationToken cancellationToken = default)
        {
            if (Unit is not null)
                throw new InvalidOperationException($"Service '{name}' already opened its sandbox.");
            Unit = await open(request ?? new(), cancellationToken).ConfigureAwait(false);
            return new ServiceSandbox(
                ProvisionedEnvironmentSession.Grant(name, Unit.Sandbox, commands: true, escape: false, desktop: null, services: []), Unit.Sandbox);
        }
    }

    private sealed class ServiceSandbox(IAgentEnvironmentAccess access, ProvisionedSandbox sandbox) : IServiceSandbox
    {
        public string Sandbox => access.Sandbox;
        public EnvironmentFileAccess? Files => access.Files;
        public EnvironmentCommandAccess? Commands => access.Commands;
        public IAgentDesktop? Desktop => access.Desktop;
        public IReadOnlyList<IAgentService> Services => access.Services;
        public Stream OpenPipe(string process) => sandbox.OpenPipe(process);
        public ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default) => sandbox.ConnectAsync(port, cancellationToken);
    }

    /// <summary>Starts a program that works for an agent, in a sandbox of its own with these rights.</summary>
    internal async Task<ProvisionedUnit> OpenCompanionAsync(
        ProvisionedPlace place,
        IReadOnlyList<GrantedFolder> granted,
        IReadOnlyList<FolderDefinition> notGranted,
        SandboxInternet internet,
        IReadOnlyList<string>? programs,
        AgentCompanionRequest companion,
        CancellationToken cancellationToken)
    {
        string? start = granted.Count > 0 ? ExecutionPath(granted[0].Name, granted[0].Definition) : null;
        string? directory = companion.WorkingDirectory switch
        {
            null or "" => start,
            { } path when (RunsHere ? Path.IsPathFullyQualified(path) : path.StartsWith('/')) => path,
            { } path when start is null => throw new AgentEnvironmentException(
                EnvironmentErrorCodes.SettingsInvalid,
                $"'{companion.Name}' starts in '{path}', but its agent has no folder that this could be in. Give the full path."),
            { } path => RunsHere ? Path.GetFullPath(path, start) : $"{start.TrimEnd('/')}/{path}",
        };
        var variables = new Dictionary<string, string>(companion.Environment, StringComparer.Ordinal);
        // On this machine the provider does it, because the folder is not at the same path on every system.
        if (!RunsHere)
            variables.TryAdd("HOME", "/tmp");
        return await place.OpenAsync(Request(granted, notGranted, internet, programs) with
        {
            Processes =
            [
                new SandboxProcessRequest
                {
                    Name = CompanionProcess,
                    Command = PrepareCompanion(companion.Command),
                    Environment = variables,
                    TemporaryHome = true,
                    WorkingDirectory = directory,
                    Pipe = true,
                    Restart = SandboxProcessRestart.Never,
                },
            ],
        }, cancellationToken).ConfigureAwait(false);
    }

    internal const string CompanionProcess = "companion";

    /// <summary>The command that starts a companion here, when the system needs another one for it.</summary>
    protected virtual IReadOnlyList<string> PrepareCompanion(IReadOnlyList<string> command) => command;

    internal SandboxInternet InternetOfDesktops => DesktopInternet;

    /// <summary>The names of the folders a desktop has.</summary>
    internal IEnumerable<string> FoldersOf(DesktopDefinition desktop) =>
        desktop.Folders ?? Folders.Where(folder => RejectDesktopFolder(folder.Key, folder.Value) is null).Select(folder => folder.Key);

    private SandboxSessionRequest Request(
        IReadOnlyList<GrantedFolder> granted, IReadOnlyList<FolderDefinition> notGranted, SandboxInternet internet,
        IReadOnlyList<string>? programs) => WithPrograms(new()
    {
        Resources = UnitResources,
        Isolation = Hide(BaseIsolation, notGranted) with
        {
            Network = new NetworkEgressPolicy
            {
                Mode = internet.Mode,
                AllowedDomains = internet.Domains.Select(domain => new DomainRule { Pattern = domain }).ToArray(),
                RequireProxyMediation = internet.Mode != NetworkEgressMode.Unrestricted,
            },
        },
        Workspaces = granted.Select(folder => SandboxWorkspaceRequest.HostDirectory(
            folder.Definition.Path,
            folder.Access == FolderAccess.ReadWrite ? AccessMode.ReadWrite : AccessMode.ReadOnly,
            folder.Name,
            ExecutionPath(folder.Name, folder.Definition)) with { CopyInOut = folder.Definition.Copy }).ToArray(),
    }, programs);

    private void CheckNewFolder(string name, FolderDefinition folder)
    {
        if (_singleFolder)
            throw new InvalidOperationException(
                "The environment was given its only folder in the constructor. Name every folder in Folders instead, or none.");
        if (RejectFolder(name, folder) is { } reason)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing, $"Folder '{name}': {reason}");
    }

    private void CheckSandbox(string name, SandboxDefinition sandbox)
    {
        if (name == EnvironmentPartNames.Default)
            throw new ArgumentException("The default sandbox has the environment's own settings; set those instead.", nameof(name));
        if (sandbox.Internet is { } internet)
            CheckInternet($"Sandbox '{name}'", internet);
    }

    private void CheckService(string name, ServiceDefinition service)
    {
        if (service.Feature is { } feature && (string.IsNullOrWhiteSpace(feature) || feature.Any(char.IsWhiteSpace) || ReservedFeatures.Contains(feature)))
            throw new ArgumentException($"Service '{name}' calls itself '{feature}', which is empty, has spaces, or already has a meaning.", nameof(service));
        if (service.Sandbox is null)
            return;
        if (service.Sandbox.Internet is { } internet)
            CheckInternet($"Service '{name}'", internet);
    }

    private static readonly string[] ReservedFeatures =
    [
        EnvironmentFeatureIds.Files, EnvironmentFeatureIds.Commands, EnvironmentFeatureIds.Desktop, EnvironmentFeatureIds.Services,
        EnvironmentFeatureIds.Internet, EnvironmentFeatureIds.Programs, EnvironmentFeatureIds.Companions,
        EnvironmentFeatureIds.Escape,
    ];

    /// <summary>Refuses a sandbox that is to be added while the environment is open.</summary>
    internal void CheckCreated(string name, SandboxDefinition sandbox)
    {
        CheckSandbox(name, sandbox);
        CheckSandboxFolders($"Sandbox '{name}'", sandbox);
    }

    /// <summary>Refuses a service that is to be added while the environment is open.</summary>
    internal void CheckCreated(string name, ServiceDefinition service)
    {
        CheckService(name, service);
        CheckSandboxFolders($"Service '{name}'", service.Sandbox);
    }

    /// <summary>Refuses a desktop that is to be added while the environment is open.</summary>
    internal void CheckCreated(string name, DesktopDefinition desktop, IEnumerable<KeyValuePair<string, DesktopDefinition>> others)
    {
        CheckDesktop(name, desktop, others);
        CheckDesktopFolders(name, desktop);
    }

    private void CheckDesktop(string name, DesktopDefinition desktop, IEnumerable<KeyValuePair<string, DesktopDefinition>> others)
    {
        if (RejectDesktop(name, desktop) is { } reason)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing, $"Desktop '{name}': {reason}");
        var apps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var app in desktop.Apps)
        {
            if (!apps.Add(EnvironmentPartNames.Validate(app.Name)))
                throw new ArgumentException($"Desktop '{name}' has two apps named '{app.Name}'.", nameof(desktop));
            if (app.Command.Count == 0 || string.IsNullOrWhiteSpace(app.Command[0]))
                throw new ArgumentException($"App '{app.Name}' of desktop '{name}' has no command.", nameof(desktop));
        }

        if (desktop.Account is { } account && others.FirstOrDefault(other => other.Key != name && other.Value.Account == account).Key is { } holder)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.DesktopInUse, $"Desktop '{name}' uses account '{account}', which desktop '{holder}' already uses.");
    }

    // Folders can be declared after what names them. Nobody may have set the internet access, and the environment may not offer what it then is.
    private void CheckParts()
    {
        CheckInternet($"Sandbox '{EnvironmentPartNames.Default}'", Internet);
        foreach (var (name, sandbox) in Sandboxes)
            CheckSandboxFolders($"Sandbox '{name}'", sandbox);
        foreach (var (name, service) in Services)
            CheckSandboxFolders($"Service '{name}'", service.Sandbox);
        foreach (var (name, desktop) in Desktops)
            CheckDesktopFolders(name, desktop);
        _ = _programs.Value;
    }

    private void CheckSandboxFolders(string what, SandboxDefinition? sandbox)
    {
        CheckProgramNames(what, sandbox?.Programs);
        foreach (string folder in sandbox?.Folders ?? [])
            FolderNamed(folder, what);
    }

    private void CheckDesktopFolders(string name, DesktopDefinition desktop)
    {
        CheckProgramNames($"Desktop '{name}'", desktop.Programs);
        if (desktop.Programs is { Count: > 0 } && RejectDesktopPrograms is { } refusal)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing, $"Desktop '{name}' cannot have programs: {refusal}");
        foreach (string folder in desktop.Folders ?? [])
        {
            if (RejectDesktopFolder(folder, FolderNamed(folder, $"Desktop '{name}'")) is { } reason)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.FeatureMissing, $"Desktop '{name}' cannot have folder '{folder}': {reason}");
        }
    }

    private FolderDefinition FolderNamed(string folder, string by) =>
        Folders.FirstOrDefault(known => known.Key == folder).Value ?? throw new AgentEnvironmentException(
            EnvironmentErrorCodes.PartMissing, $"{by} names folder '{folder}', which the environment does not have.");

    private void CheckInternet(string what, SandboxInternet internet)
    {
        if (!InternetModes.Contains(internet.Mode))
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing,
                $"{what} asks for internet access '{ModeName(internet.Mode)}', and this environment offers {string.Join(", ", InternetModes.Select(ModeName))}.");
    }

    // An agent granted only the outer folder would reach the inner one through it, whatever the inner one's own access.
    private void CheckFoldersApart()
    {
        var folders = Folders.Select(folder => (folder.Key, Path: ProgramFiles.Real(folder.Value.Path))).ToArray();
        for (int i = 0; i < folders.Length; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (Contains(folders[i].Path, folders[j].Path) || Contains(folders[j].Path, folders[i].Path))
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.LimitNotEnforceable,
                        $"Folders '{folders[j].Key}' and '{folders[i].Key}' overlap, so access to one would give access to the other.");
            }
        }
    }

    private static bool Contains(string outer, string inner)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string boundary = Path.TrimEndingDirectorySeparator(outer);
        return string.Equals(boundary, Path.TrimEndingDirectorySeparator(inner), comparison) ||
            inner.StartsWith(Path.EndsInDirectorySeparator(boundary) ? boundary : boundary + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>What it offers with these sandboxes, besides the default one, desktops and services.</summary>
    internal EnvironmentFeatures Describe(
        IReadOnlyDictionary<string, SandboxDefinition> sandboxes, IReadOnlyDictionary<string, DesktopDefinition> desktops,
        IReadOnlyDictionary<string, ServiceDefinition> services)
    {
        var features = new List<EnvironmentFeature>
        {
            new(EnvironmentFeatureIds.Commands)
            {
                CanCreate = true,
                Parts = sandboxes.Prepend(new(EnvironmentPartNames.Default, new SandboxDefinition()))
                    .Select(sandbox => new EnvironmentFeaturePart(sandbox.Key) { Facts = SandboxFacts(sandbox.Value) }).ToArray(),
            },
            new(EnvironmentFeatureIds.Internet)
            {
                Facts = Fact(EnvironmentFeatureFacts.Modes, string.Join(' ', InternetModes.Select(ModeName))),
            },
        };
        if (Folders.Count > 0)
        {
            features.Add(new(EnvironmentFeatureIds.Files)
            {
                Parts = Folders.Select(folder => new EnvironmentFeaturePart(folder.Key)
                {
                    Facts = Fact(EnvironmentFeatureFacts.Access, folder.Value.ReadOnly ? "readOnly" : "readWrite"),
                }).ToArray(),
            });
        }

        if (_programs.Value.Count > 0)
        {
            features.Add(new(EnvironmentFeatureIds.Programs)
            {
                Parts = _programs.Value.Select(program => new EnvironmentFeaturePart(program.Key)
                {
                    Facts = Fact(EnvironmentFeatureFacts.Commands, string.Join(' ', program.Value.Program.Commands.Keys)),
                }).ToArray(),
            });
        }

        if (desktops.Count > 0)
        {
            features.Add(new(EnvironmentFeatureIds.Desktop)
            {
                CanCreate = true,
                Parts = desktops.Select(desktop => new EnvironmentFeaturePart(desktop.Key) { Facts = DesktopFacts(desktop.Value) }).ToArray(),
            });
        }

        if (services.Count > 0)
        {
            features.Add(Offer(EnvironmentFeatureIds.Services, services));
            features.AddRange(services.Where(static service => service.Value.Feature is not null)
                .GroupBy(static service => service.Value.Feature!, StringComparer.Ordinal).Select(same => Offer(same.Key, same)));
        }

        features.Add(new(EnvironmentFeatureIds.Companions));
        if (EscapeOffered)
            features.Add(new(EnvironmentFeatureIds.Escape));
        return new EnvironmentFeatures(features);

        EnvironmentFeature Offer(string id, IEnumerable<KeyValuePair<string, ServiceDefinition>> of) => new(id)
        {
            CanCreate = true,
            Parts = of.Select(service => new EnvironmentFeaturePart(service.Key)
            {
                Facts = service.Value.Sandbox is { } sandbox ? SandboxFacts(sandbox) : new Dictionary<string, string>(),
            }).ToArray(),
        };

        Dictionary<string, string> SandboxFacts(SandboxDefinition sandbox)
        {
            var facts = Fact(EnvironmentFeatureFacts.Internet, ModeName(InternetOf(sandbox).Mode));
            if (Folders.Count > 0)
            {
                facts.Add(EnvironmentFeatureFacts.Folders, string.Join(' ', sandbox.Folders ?? Folders.Select(static folder => folder.Key)));
                facts.Add(EnvironmentFeatureFacts.Access, sandbox.ReadOnly ? "readOnly" : "readWrite");
            }

            AddPrograms(facts, sandbox.Programs);

            return facts;
        }

        Dictionary<string, string> DesktopFacts(DesktopDefinition desktop)
        {
            var has = FoldersOf(desktop).ToArray();
            var facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EnvironmentFeatureFacts.Internet] = ModeName(DesktopInternet.Mode),
                [EnvironmentFeatureFacts.Folders] = string.Join(' ', has),
                [EnvironmentFeatureFacts.Apps] = string.Join(' ', desktop.Apps.Select(app => app.Name)),
                [EnvironmentFeatureFacts.Clients] = DesktopClientsConfined ? "confined" : "unconfined",
            };
            if (RejectDesktopPrograms is null)
                AddPrograms(facts, desktop.Programs);
            if (desktop.Folders is null && Folders.Select(folder => folder.Key).Except(has).ToArray() is { Length: > 0 } leftOut)
                facts.Add(EnvironmentFeatureFacts.FoldersLeftOut, string.Join(' ', leftOut));
            return facts;
        }

        void AddPrograms(Dictionary<string, string> facts, IReadOnlyList<string>? names)
        {
            if (_programs.Value.Count > 0)
                facts.Add(EnvironmentFeatureFacts.Programs, string.Join(' ', ProgramNames(names)));
        }

        static Dictionary<string, string> Fact(string name, string value) => new(StringComparer.Ordinal) { [name] = value };
    }

    private static string ModeName(NetworkEgressMode mode) => mode switch
    {
        NetworkEgressMode.Blocked => "none",
        NetworkEgressMode.Unrestricted => "all",
        _ => "domains",
    };
}

/// <summary>How one desktop starts: what <see cref="ProvisionedEnvironment"/> asks of a kind of environment.</summary>
/// <param name="Request">The unit, with everything the desktop needs in it.</param>
/// <param name="Home">See <see cref="IOpenDesktop.Home"/>.</param>
public sealed record DesktopPlan(SandboxSessionRequest Request, string? Home)
{
    /// <summary>Processes without which there is no desktop. When one of them fails, the desktop has ended.</summary>
    public IReadOnlyList<string> Essential { get; init; } = [];

    /// <summary>Takes what only one desktop can have at a time, or throws; what it returns is disposed when the desktop has ended.</summary>
    public Func<IDisposable>? Claim { get; init; }
}

internal readonly record struct GrantedFolder(string Name, FolderDefinition Definition, FolderAccess Access);
