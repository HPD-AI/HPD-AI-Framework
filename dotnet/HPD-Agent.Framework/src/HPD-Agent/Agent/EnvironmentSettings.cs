using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// Where an agent works and what it takes from there: the <c>environment</c> section of a definition. It never says which kind of environment
/// that is, so the same definition works in every runtime whose environment has what it asks for.
/// </summary>
/// <remarks>
/// A member left out means "as offered" for files, commands and internet, and "what the agent's tool harnesses need" for a desktop and
/// services. What is written holds exactly. A run (<see cref="AgentRunConfig.Environment"/>) may choose another place, in code, and of what
/// the agent uses it can only take away (<see cref="Combine.Limit"/>).
/// </remarks>
[AgentConfig(Section = "environment")]
[JsonConverter(typeof(SettingsJsonConverter<EnvironmentSettings>))]
public sealed partial record EnvironmentSettings : ISettingsLayering<EnvironmentSettings>
{
    /// <summary>
    /// The environment the agent works in. When neither the run nor the definition names one, it is that of the run that caused this one, or
    /// the default one.
    /// </summary>
    [RunConfig(CodeOnly = true)] public partial string? Name { get; init; }

    /// <summary>The sandbox in it the agent works in; null is the default one. A run that names only a sandbox stays in its environment.</summary>
    [RunConfig(CodeOnly = true)] public partial string? Sandbox { get; init; }

    /// <summary>The folders the agent may use; null is every folder as offered.</summary>
    [RunConfig(Combine.Limit)] public partial AgentFileAccess? Files { get; init; }

    /// <summary>Whether the agent may run commands. A command can read files, so an agent without files cannot have them.</summary>
    [RunConfig(Combine.Limit)] public partial bool? Commands { get; init; }

    /// <summary>
    /// The desktop the agent may use, with everything on it. Left out, an agent with a harness that needs one gets the one named <c>default</c>,
    /// or the only one the environment declares; it has to be named when there are several. A run can only take it away.
    /// </summary>
    [RunConfig(Combine.Limit)] public partial AgentDesktopChoice? Desktop { get; init; }

    /// <summary>
    /// The names of the services the agent's tools may use, such as a database. Left out, the agent gets for each kind a harness of its needs the
    /// one named <c>default</c>, or the only one the environment declares.
    /// </summary>
    [RunConfig(Combine.Limit)] public partial AgentServiceNames? Services { get; init; }

    /// <summary>Whether the agent's commands may use the internet access of its sandbox.</summary>
    [RunConfig(Combine.Limit)] public partial AgentInternetAccess? Internet { get; init; }

    /// <summary>Whether the settings say where to work.</summary>
    internal bool NamesPlace() => Name is not null || Sandbox is not null;

    /// <summary>What the settings take away, without where to work, or null when that is nothing.</summary>
    internal static EnvironmentSettings? LimitsOf(EnvironmentSettings? settings) =>
        settings is null || Settings.Unset(settings, nameof(Name), nameof(Sandbox)) is var limits && !Settings.AnySet(limits) ? null : limits;

    /// <summary>A sandbox belongs to the environment it was named with: a layer that names another environment does not keep it.</summary>
    EnvironmentSettings? ISettingsLayering<EnvironmentSettings>.LayerOver(EnvironmentSettings lower, string path) =>
        Name is null || Settings.IsSet(this, "sandbox") ? null : Settings.LayerMembers(Settings.Unset(lower, nameof(Sandbox)), this, path);

    /// <summary>Whether a runtime without a default environment cannot satisfy the settings.</summary>
    internal bool AsksForSomething() =>
        Name is not null || Sandbox is not null || Files is { GrantsNothing: false } || Commands == true || Desktop?.Name is not null ||
        Services is { Count: > 0 };

    /// <summary>Whether the settings give the agent this feature of its environment.</summary>
    internal bool Grants(string feature, EnvironmentFeatures offered) => feature switch
    {
        EnvironmentFeatureIds.Files => Files is not { GrantsNothing: true },
        EnvironmentFeatureIds.Commands => Commands ?? Files is not { GrantsNothing: true },
        EnvironmentFeatureIds.Desktop => Desktop?.Name is not null,
        EnvironmentFeatureIds.Internet => Internet != AgentInternetAccess.Blocked,
        _ when !IsService(feature) => true,
        _ => offered[feature]?.Parts is not { Count: > 0 } services || services.Any(service => Services?.Contains(service.Name) == true),
    };

    /// <summary>Whether a feature is a kind of service, which an application names itself.</summary>
    internal static bool IsService(string feature) => feature is not (EnvironmentFeatureIds.Files or EnvironmentFeatureIds.Commands or
        EnvironmentFeatureIds.Desktop or EnvironmentFeatureIds.Internet or EnvironmentFeatureIds.Programs or EnvironmentFeatureIds.Companions or
        EnvironmentFeatureIds.Escape);

    /// <summary>
    /// The settings with the desktop and the services that the agent's harnesses need and its definition does not mention. What it does mention
    /// is left as it is, and so is a need for which there are several and none is named <c>default</c>.
    /// </summary>
    /// <param name="settings">The agent's own.</param>
    /// <param name="needs">The features its harnesses cannot work without.</param>
    /// <param name="declared">
    /// What the environment was declared with. What is created later is never chosen: adding a desktop must not change agents that worked before.
    /// </param>
    internal static EnvironmentSettings WithNeeds(EnvironmentSettings? settings, IEnumerable<string> needs, EnvironmentFeatures declared)
    {
        var filled = settings ?? new();
        List<string> services = [];
        foreach (var need in needs)
        {
            if (declared[need] is not { } feature)
                continue;
            if (need == EnvironmentFeatureIds.Desktop)
            {
                if (filled.Desktop is null && (feature.Parts.Count == 0 ? EnvironmentPartNames.Default : Chosen(feature)) is { } desktop)
                    filled = filled with { Desktop = AgentDesktopChoice.Named(desktop) };
            }
            else if (IsService(need) && filled.Services is null && Chosen(feature) is { } service)
            {
                services.Add(service);
            }
        }

        return services.Count > 0 ? filled with { Services = [.. services] } : filled;

        static string? Chosen(EnvironmentFeature feature) =>
            feature.Parts.FirstOrDefault(static part => part.Name == EnvironmentPartNames.Default)?.Name ??
            (feature.Parts.Count == 1 ? feature.Parts[0].Name : null);
    }

    /// <summary>What an agent gets in one run, in the environment's own terms.</summary>
    /// <param name="definition">The agent's own, with what its harnesses need (<see cref="WithNeeds"/>).</param>
    /// <param name="run">What the run takes away.</param>
    internal static AgentEnvironmentSettings ForRun(EnvironmentSettings? definition, AgentRunConfig? run)
    {
        var settings = RunSections.Environment.Resolve(definition, run);
        return new AgentEnvironmentSettings
        {
            Sandbox = run?.Place is { } place ? place.Sandbox : settings.Sandbox,
            Files = settings.Files,
            // A run that takes the files away takes the commands with them. A definition that contradicts itself was refused already.
            Commands = settings.Files is { GrantsNothing: true } ? false : settings.Commands,
            Desktop = settings.Desktop,
            // Left out means none, so what a run names is nothing when the definition names nothing.
            Services = definition?.Services is null ? null : settings.Services,
            Internet = settings.Internet,
        };
    }
}

/// <summary>Writes an agent definition's <see cref="AgentConfig.Environment"/>.</summary>
public static class AgentConfigEnvironmentExtensions
{
    /// <summary>
    /// Gives the agent less of the runtime's environment than it offers, or says which desktop or service it uses when there are several. An
    /// agent without this works there with everything its tool harnesses need. What is not mentioned stays so:
    /// <c>e =&gt; e.Files(readOnly: true)</c> still lets the agent run commands, which cannot write either.
    /// </summary>
    public static AgentConfig UseEnvironment(this AgentConfig config, Action<EnvironmentAccessBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Use(config, new(), configure);
    }

    /// <summary>Puts the agent in the environment with this name (<see cref="AgentRuntimeBuilder.AddEnvironment"/>) instead of the default one.</summary>
    /// <param name="config">The agent.</param>
    /// <param name="name">The environment's name in the runtime.</param>
    /// <param name="configure">Gives it less there than the environment offers.</param>
    public static AgentConfig UseEnvironment(this AgentConfig config, string name, Action<EnvironmentAccessBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Use(config, new() { Name = name }, configure);
    }

    private static AgentConfig Use(AgentConfig config, EnvironmentSettings settings, Action<EnvironmentAccessBuilder>? configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        var builder = new EnvironmentAccessBuilder(settings);
        configure?.Invoke(builder);
        config.Environment = builder.Build();
        return config;
    }
}

/// <summary>Collects what an agent uses of its environment, in the words of the definition's <c>environment</c> section.</summary>
public sealed class EnvironmentAccessBuilder
{
    private readonly Dictionary<string, FolderAccess> _folders = new(StringComparer.Ordinal);
    private EnvironmentSettings _settings;

    internal EnvironmentAccessBuilder(EnvironmentSettings settings) => _settings = settings;

    /// <summary>Works in the sandbox with this name instead of the environment's default one.</summary>
    public EnvironmentAccessBuilder Sandbox(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return With(_settings with { Sandbox = name });
    }

    /// <summary>Uses every folder.</summary>
    public EnvironmentAccessBuilder Files(bool readOnly = false)
    {
        if (_folders.Count > 0) throw Mixed();
        return With(_settings with { Files = readOnly ? AgentFileAccess.ReadOnly : AgentFileAccess.ReadWrite });
    }

    /// <summary>Uses this folder. Call it once for each; a folder that is not named is not given.</summary>
    public EnvironmentAccessBuilder Files(string folder, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (_settings.Files is not null && _folders.Count == 0) throw Mixed();
        if (!_folders.TryAdd(folder, readOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite))
            throw new InvalidOperationException($"Folder '{folder}' is named twice.");
        return With(_settings with { Files = AgentFileAccess.For(_folders) });
    }

    /// <summary>Uses no folder, and so no commands.</summary>
    public EnvironmentAccessBuilder NoFiles()
    {
        if (_settings.Files is not null) throw Mixed();
        return With(_settings with { Files = AgentFileAccess.None });
    }

    /// <summary>Runs commands, or never does.</summary>
    public EnvironmentAccessBuilder Commands(bool allowed = true) => With(_settings with { Commands = allowed });

    /// <summary>Uses the default desktop.</summary>
    public EnvironmentAccessBuilder Desktop() => With(_settings with { Desktop = AgentDesktopChoice.Default });

    /// <summary>Uses the desktop with this name.</summary>
    public EnvironmentAccessBuilder Desktop(string name) => With(_settings with { Desktop = AgentDesktopChoice.Named(name) });

    /// <summary>
    /// Uses the services with these names, such as a database (<see cref="ServiceDefinition"/>), and no others. Only needed when a harness does not
    /// say that it needs one, or when there are several of a kind.
    /// </summary>
    public EnvironmentAccessBuilder Services(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return With(_settings with { Services = [.. _settings.Services ?? [], .. names] });
    }

    /// <summary>Blocks the internet for the agent's commands, whatever its sandbox allows.</summary>
    public EnvironmentAccessBuilder NoInternet() => With(_settings with { Internet = AgentInternetAccess.Blocked });

    internal EnvironmentSettings Build() => _settings;

    private EnvironmentAccessBuilder With(EnvironmentSettings settings)
    {
        _settings = settings;
        return this;
    }

    private static InvalidOperationException Mixed() => new("Say what files the agent uses once: every folder, some by name, or none.");
}
