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
        return ValueTask.FromResult<IEnvironmentSession>(
            new ProvisionedEnvironmentSession(this, Folders.Close(), Sandboxes.Close()));
    }

    internal bool AllowsEscape => EscapeOffered;

    internal SandboxInternet InternetOf(SandboxDefinition sandbox) => sandbox.Internet ?? Internet;

    /// <summary>Opens a unit with exactly these rights.</summary>
    internal async Task<ProvisionedUnit> OpenUnitAsync(
        SandboxDefinition sandbox,
        IReadOnlyList<GrantedFolder> granted,
        IReadOnlyList<FolderDefinition> notGranted,
        SandboxInternet internet,
        CancellationToken cancellationToken)
    {
        var isolation = Hide(BaseIsolation, notGranted) with
        {
            Network = new NetworkEgressPolicy
            {
                Mode = internet.Mode,
                AllowedDomains = internet.Domains.Select(domain => new DomainRule { Pattern = domain }).ToArray(),
                RequireProxyMediation = internet.Mode != NetworkEgressMode.Unrestricted,
            },
        };
        var request = new SandboxSessionRequest
        {
            Isolation = isolation,
            Workspaces = granted.Select(folder => SandboxWorkspaceRequest.HostDirectory(
                folder.Definition.Path,
                folder.Access == FolderAccess.ReadWrite ? AccessMode.ReadWrite : AccessMode.ReadOnly,
                folder.Name,
                ExecutionPath(folder.Name, folder.Definition)) with { CopyInOut = folder.Definition.Copy }).ToArray(),
            Resources = sandbox.Resources ?? ResourceQuotaPolicy.Default,
            Unit = UnitFor(granted.Select(folder => KeyValuePair.Create(folder.Name, folder.Definition))),
        };
        return await ProvisionedUnit.OpenAsync(CreateProvider(sandbox), request, cancellationToken).ConfigureAwait(false);
    }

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

        if (EscapeOffered)
            features.Add(new(EnvironmentFeatureIds.Escape));
        Folders.Close();
        Sandboxes.Close();
        return new EnvironmentFeatures(features);

        static Dictionary<string, string> Fact(string name, string value) => new(StringComparer.Ordinal) { [name] = value };
    }

    private static string ModeName(NetworkEgressMode mode) => mode switch
    {
        NetworkEgressMode.Blocked => "none",
        NetworkEgressMode.Unrestricted => "all",
        _ => "domains",
    };
}

internal readonly record struct GrantedFolder(string Name, FolderDefinition Definition, FolderAccess Access);
