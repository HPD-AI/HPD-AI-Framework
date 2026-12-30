namespace HPD.Environment.Contracts;

/// <summary>
/// What an environment offers, by id. Ids are open: an unknown one is ignored, so a new feature breaks neither an
/// environment nor a client.
/// </summary>
public sealed class EnvironmentFeatures(IEnumerable<EnvironmentFeature> features)
{
    private readonly Dictionary<string, EnvironmentFeature> _features =
        features.ToDictionary(feature => feature.Id, StringComparer.Ordinal);

    public static EnvironmentFeatures None { get; } = new([]);

    public IReadOnlyCollection<EnvironmentFeature> All => _features.Values;

    public EnvironmentFeature? this[string id] => _features.GetValueOrDefault(id);

    public bool Has(string id) => _features.ContainsKey(id);
}

/// <summary>One thing an environment offers.</summary>
public sealed record EnvironmentFeature(string Id)
{
    /// <summary>What there is of it by name, each with its own facts; empty for a feature that occurs once.</summary>
    public IReadOnlyList<EnvironmentFeaturePart> Parts { get; init; } = [];

    /// <summary>Whether more can be created while the environment is open.</summary>
    public bool CanCreate { get; init; }

    /// <summary>Facts that hold for all of them.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; init; } = Empty.StringDictionary;
}

public sealed record EnvironmentFeaturePart(string Name)
{
    public IReadOnlyDictionary<string, string> Facts { get; init; } = Empty.StringDictionary;
}

public static class EnvironmentFeatureIds
{
    /// <summary>Folders agents can use. Its parts are the folders.</summary>
    public const string Files = "files";

    /// <summary>Commands agents can run. Its parts are the sandboxes.</summary>
    public const string Commands = "commands";

    /// <summary>Desktops agents can use. Its parts are the desktops.</summary>
    public const string Desktop = "desktop";

    /// <summary>
    /// Things of the application's own that agents can use (<see cref="CustomPartDefinition"/>). Those that say what they are are also offered
    /// under that id, such as <c>database</c>.
    /// </summary>
    public const string Parts = "parts";

    /// <summary>Internet access of commands. The fact <c>modes</c> lists <c>none</c>, <c>all</c> and <c>domains</c>.</summary>
    public const string Internet = "internet";

    /// <summary>Programs the environment's sandboxes can run by name. Its parts are the programs.</summary>
    public const string Programs = "programs";

    /// <summary>Programs that work for an agent from a sandbox of their own (<see cref="IAgentCompanionHost"/>).</summary>
    public const string Companions = "companions";

    /// <summary>A client may approve a command that needs more than its agent was granted.</summary>
    public const string Escape = "escape";
}

public static class EnvironmentFeatureFacts
{
    /// <summary>On <see cref="EnvironmentFeatureIds.Internet"/>: the modes a sandbox can have.</summary>
    public const string Modes = "modes";

    /// <summary>On a sandbox, a desktop or a part with a sandbox: its internet mode.</summary>
    public const string Internet = "internet";

    /// <summary>On a folder or a sandbox: the most access an agent can have.</summary>
    public const string Access = "access";

    /// <summary>On a sandbox, a desktop or a part with a sandbox: the names of the folders it has.</summary>
    public const string Folders = "folders";

    /// <summary>On a sandbox, a desktop or a part with a sandbox: the names of the programs it has.</summary>
    public const string Programs = "programs";

    /// <summary>On a program: what runs it.</summary>
    public const string Commands = "commands";

    /// <summary>On a desktop: the names of the folders the environment cannot share with it.</summary>
    public const string FoldersLeftOut = "foldersLeftOut";

    /// <summary>On a desktop: the names of its apps.</summary>
    public const string Apps = "apps";

    /// <summary>
    /// On a desktop: <c>confined</c>, or <c>unconfined</c> when the program that reads and drives the apps for the agent runs outside the
    /// desktop's limits. The apps are always inside them.
    /// </summary>
    public const string Clients = "clients";
}
