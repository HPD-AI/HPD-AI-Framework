namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>
/// An environment over a sandbox provider. Agents with the same rights share an execution unit; an agent with other
/// rights gets a unit of its own, created with only the folders and the internet access it was granted. The limits are
/// therefore part of the unit, and no single process has to be trusted to carry them.
/// </summary>
public abstract class ProvisionedEnvironment : IAgentEnvironment
{
    private readonly bool _singleFolder;
    private readonly Lazy<EnvironmentFeatures> _features;

    /// <param name="folder">The only folder, named <c>default</c>; null when the environment has none or names them.</param>
    protected ProvisionedEnvironment(string? folder)
    {
        Folders = new EnvironmentParts<FolderDefinition>(CheckNewFolder);
        Sandboxes = new EnvironmentParts<SandboxDefinition>((name, sandbox) => CheckSandbox(name, sandbox));
        Desktops = new EnvironmentParts<DesktopDefinition>(CheckDesktop);
        if (folder is not null)
        {
            Folders.AddUnchecked(EnvironmentPartNames.Default, new FolderDefinition(folder));
            _singleFolder = true;
        }

        _features = new Lazy<EnvironmentFeatures>(DescribeFeatures);
    }

    /// <summary>The folders agents can be granted. Use it, or the constructor's single folder, not both.</summary>
    public EnvironmentParts<FolderDefinition> Folders { get; }

    /// <summary>Sandboxes besides the default one, which always exists and has the environment's own settings.</summary>
    public EnvironmentParts<SandboxDefinition> Sandboxes { get; }

    /// <summary>Desktops, each a unit of its own. An agent uses one only when its settings say so.</summary>
    public EnvironmentParts<DesktopDefinition> Desktops { get; }

    /// <summary>Internet access of every sandbox that sets none of its own.</summary>
    public SandboxInternet Internet
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            CheckInternet(EnvironmentPartNames.Default, value);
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

    /// <summary>Why the environment cannot hold this sandbox; null when it can.</summary>
    protected virtual string? RejectSandbox(string name, SandboxDefinition sandbox) => null;

    /// <summary>Why the environment cannot hold this desktop; null when it can.</summary>
    protected virtual string? RejectDesktop(string name, DesktopDefinition desktop) => "it offers no desktops.";

    /// <summary>Why a desktop cannot have this folder; null when it can.</summary>
    protected virtual string? RejectDesktopFolder(string name, FolderDefinition folder) => null;

    /// <summary>The internet access of every desktop.</summary>
    protected virtual SandboxInternet DesktopInternet => SandboxInternet.Blocked;

    /// <summary>Whether a program that drives a desktop's apps works inside the desktop's limits.</summary>
    protected virtual bool DesktopClientsConfined => true;

    /// <summary>How a desktop starts.</summary>
    /// <param name="request">Its folders, internet access and base policy.</param>
    protected virtual DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => throw new NotSupportedException();

    /// <summary>A provider for one unit. The unit owns it.</summary>
    protected abstract ISandboxProvisioningProvider CreateProvider(SandboxDefinition sandbox);

    /// <summary>Where a folder is inside a unit.</summary>
    protected abstract string ExecutionPath(string name, FolderDefinition folder);

    /// <summary>Unit settings for these folders, such as room for a copied one.</summary>
    protected virtual SandboxUnitRequest UnitFor(IEnumerable<KeyValuePair<string, FolderDefinition>> folders) =>
        SandboxUnitRequest.Default;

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
        CheckDefaultInternet();
        CheckDesktops();
        return ValueTask.FromResult<IEnvironmentSession>(
            new ProvisionedEnvironmentSession(this, Folders.Close(), Sandboxes.Close(), Desktops.Close()));
    }

    internal bool AllowsEscape => EscapeOffered;

    internal bool CanBlockInternet => InternetModes.Contains(NetworkEgressMode.Blocked);

    internal SandboxInternet InternetOf(SandboxDefinition sandbox) => sandbox.Internet ?? Internet;

    /// <summary>Opens a unit with exactly these rights.</summary>
    internal async Task<ProvisionedUnit> OpenUnitAsync(
        SandboxDefinition sandbox,
        IReadOnlyList<GrantedFolder> granted,
        IReadOnlyList<FolderDefinition> notGranted,
        SandboxInternet internet,
        CancellationToken cancellationToken)
    {
        var request = Request(granted, notGranted, internet) with
        {
            Resources = sandbox.Resources ?? ResourceQuotaPolicy.Default,
            Unit = UnitFor(granted.Select(folder => KeyValuePair.Create(folder.Name, folder.Definition))),
        };
        return await ProvisionedUnit.OpenAsync(CreateProvider(sandbox), request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a desktop.</summary>
    internal async Task<OpenDesktop> OpenDesktopAsync(string name, DesktopDefinition desktop, CancellationToken cancellationToken)
    {
        var has = FoldersOf(desktop).ToHashSet(StringComparer.Ordinal);
        var plan = PlanDesktop(desktop, Request(
            Folders.Where(folder => has.Contains(folder.Key)).Select(folder => new GrantedFolder(
                folder.Key, folder.Value, folder.Value.ReadOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite)).ToArray(),
            Folders.Where(folder => !has.Contains(folder.Key)).Select(folder => folder.Value).ToArray(),
            DesktopInternet));
        IDisposable? claim = plan.Claim?.Invoke();
        try
        {
            var unit = await ProvisionedUnit.OpenAsync(
                CreateProvider(new SandboxDefinition { Image = desktop.Image }), plan.Request, cancellationToken).ConfigureAwait(false);
            return new OpenDesktop(name, desktop, plan, unit, claim, has, DesktopClientsConfined);
        }
        catch
        {
            claim?.Dispose();
            throw;
        }
    }

    internal SandboxInternet InternetOfDesktops => DesktopInternet;

    /// <summary>The names of the folders a desktop has.</summary>
    internal IEnumerable<string> FoldersOf(DesktopDefinition desktop) =>
        desktop.Folders ?? Folders.Where(folder => RejectDesktopFolder(folder.Key, folder.Value) is null).Select(folder => folder.Key);

    private SandboxSessionRequest Request(
        IReadOnlyList<GrantedFolder> granted, IReadOnlyList<FolderDefinition> notGranted, SandboxInternet internet) => new()
    {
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
    };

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
            CheckInternet(name, internet);
        if (RejectSandbox(name, sandbox) is { } reason)
            throw new AgentEnvironmentException(EnvironmentErrorCodes.FeatureMissing, $"Sandbox '{name}': {reason}");
    }

    private void CheckDesktop(string name, DesktopDefinition desktop)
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

        if (desktop.Account is { } account && Desktops.FirstOrDefault(other => other.Key != name && other.Value.Account == account).Key is { } holder)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.DesktopInUse, $"Desktop '{name}' uses account '{account}', which desktop '{holder}' already uses.");
    }

    // Folders can be declared after the desktop that names them.
    private void CheckDesktops()
    {
        foreach (var (name, desktop) in Desktops)
        {
            foreach (string folder in desktop.Folders ?? [])
            {
                if (Folders.FirstOrDefault(known => known.Key == folder).Value is not { } definition)
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.PartMissing, $"Desktop '{name}' names folder '{folder}', which the environment does not have.");
                if (RejectDesktopFolder(folder, definition) is { } reason)
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.FeatureMissing, $"Desktop '{name}' cannot have folder '{folder}': {reason}");
            }
        }
    }

    // Nobody may have set it, and the environment may not offer what it then is.
    private void CheckDefaultInternet() => CheckInternet(EnvironmentPartNames.Default, Internet);

    private void CheckInternet(string sandbox, SandboxInternet internet)
    {
        if (!InternetModes.Contains(internet.Mode))
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing,
                $"Sandbox '{sandbox}' asks for internet access '{ModeName(internet.Mode)}', and this environment offers {string.Join(", ", InternetModes.Select(ModeName))}.");
    }

    // An agent granted only the outer folder would reach the inner one through it, whatever the inner one's own access.
    private void CheckFoldersApart()
    {
        var folders = Folders.Select(folder => (folder.Key, Path: RealPath(folder.Value.Path))).ToArray();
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

    private static string RealPath(string path)
    {
        // Every part of the path can be a link, not only the last one.
        string root = Path.GetPathRoot(path)!;
        string real = root;
        foreach (string part in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, part);
            if (Directory.Exists(real) && Directory.ResolveLinkTarget(real, returnFinalTarget: true) is { } target)
                real = RealPath(target.FullName);
        }

        return real;
    }

    private static bool Contains(string outer, string inner)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string boundary = Path.TrimEndingDirectorySeparator(outer);
        return string.Equals(boundary, Path.TrimEndingDirectorySeparator(inner), comparison) ||
            inner.StartsWith(Path.EndsInDirectorySeparator(boundary) ? boundary : boundary + Path.DirectorySeparatorChar, comparison);
    }

    private EnvironmentFeatures DescribeFeatures()
    {
        CheckDefaultInternet();
        CheckDesktops();
        var sandboxes = Sandboxes.Prepend(new(EnvironmentPartNames.Default, new SandboxDefinition()));
        var features = new List<EnvironmentFeature>
        {
            new(EnvironmentFeatureIds.Commands)
            {
                Parts = sandboxes.Select(sandbox => new EnvironmentFeaturePart(sandbox.Key)
                {
                    Facts = Fact(EnvironmentFeatureFacts.Internet, ModeName(InternetOf(sandbox.Value).Mode)),
                }).ToArray(),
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

        if (Desktops.Count > 0)
        {
            features.Add(new(EnvironmentFeatureIds.Desktop)
            {
                Parts = Desktops.Select(desktop => new EnvironmentFeaturePart(desktop.Key) { Facts = DesktopFacts(desktop.Value) }).ToArray(),
            });
        }

        if (EscapeOffered)
            features.Add(new(EnvironmentFeatureIds.Escape));
        Folders.Close();
        Sandboxes.Close();
        Desktops.Close();
        return new EnvironmentFeatures(features);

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
            if (desktop.Folders is null && Folders.Select(folder => folder.Key).Except(has).ToArray() is { Length: > 0 } leftOut)
                facts.Add(EnvironmentFeatureFacts.FoldersLeftOut, string.Join(' ', leftOut));
            return facts;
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
    /// <summary>Services without which there is no desktop. When one of them fails, the desktop has ended.</summary>
    public IReadOnlyList<string> Essential { get; init; } = [];

    /// <summary>Takes what only one desktop can have at a time, or throws; what it returns is disposed when the desktop has ended.</summary>
    public Func<IDisposable>? Claim { get; init; }
}

internal readonly record struct GrantedFolder(string Name, FolderDefinition Definition, FolderAccess Access);
