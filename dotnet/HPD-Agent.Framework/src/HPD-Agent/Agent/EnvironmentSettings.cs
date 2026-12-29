using System.Text.Json.Serialization;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// Where an agent works and what it takes from there: the <c>environment</c> section of a definition. It never says which kind of environment
/// that is, so the same definition works in every runtime whose environment has what it asks for.
/// </summary>
/// <remarks>
/// A member left out means "as offered" for files, commands and internet, and "not used" for a desktop and other parts. A run
/// (<see cref="AgentRunConfig.Environment"/>) may choose another place, in code, and of what the agent uses it can only take away
/// (<see cref="Combine.Limit"/>).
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

    /// <summary>The desktop the agent may use, with everything on it. A run can only take it away.</summary>
    [RunConfig(Combine.Limit)] public partial AgentPartChoice? Desktop { get; init; }

    /// <summary>The names of the environment's other parts the agent's tools may use, such as a database; null is none.</summary>
    [RunConfig(Combine.Limit)] public partial AgentPartNames? Parts { get; init; }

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
        Parts is { Count: > 0 };

    /// <summary>Whether the settings give the agent this feature of its environment.</summary>
    internal bool Grants(string feature, EnvironmentFeatures offered) => feature switch
    {
        EnvironmentFeatureIds.Files => Files is not { GrantsNothing: true },
        EnvironmentFeatureIds.Commands => Commands ?? Files is not { GrantsNothing: true },
        EnvironmentFeatureIds.Desktop => Desktop?.Name is not null,
        EnvironmentFeatureIds.Internet => Internet != AgentInternetAccess.Blocked,
        // What a part of the application's own is.
        _ => offered[feature]?.Parts is not { Count: > 0 } parts || parts.Any(part => Parts?.Contains(part.Name) == true),
    };

    /// <summary>What an agent gets in one run, in the environment's own terms.</summary>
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
            Parts = definition?.Parts is null ? null : settings.Parts,
            Internet = settings.Internet,
        };
    }
}

/// <summary>Writes an agent definition's <see cref="AgentConfig.Environment"/>.</summary>
public static class AgentConfigEnvironmentExtensions
{
    /// <summary>
    /// Says where the agent works and what it uses there. What is not mentioned stays as the environment offers it for files, commands and
    /// internet, and unused for a desktop and other parts: <c>e =&gt; e.Files(readOnly: true)</c> still lets the agent run commands, which cannot
    /// write either. A tool harness gives the agent the tools; this gives it the permission.
    /// </summary>
    public static AgentConfig UseEnvironment(this AgentConfig config, Action<EnvironmentAccessBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new EnvironmentAccessBuilder();
        configure(builder);
        config.Environment = builder.Build();
        return config;
    }
}

/// <summary>Collects where an agent works and what it uses there.</summary>
public sealed class EnvironmentAccessBuilder
{
    private readonly Dictionary<string, FolderAccess> _folders = new(StringComparer.Ordinal);
    private EnvironmentSettings _settings = new();

    internal EnvironmentAccessBuilder() { }

    /// <summary>Works in the environment with this name (<see cref="AgentRuntimeBuilder.AddEnvironment"/>) instead of the default one.</summary>
    public EnvironmentAccessBuilder On(string environment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environment);
        return With(_settings with { Name = environment });
    }

    /// <summary>Works in the sandbox with this name instead of the environment's default one.</summary>
    public EnvironmentAccessBuilder In(string sandbox)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandbox);
        return With(_settings with { Sandbox = sandbox });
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
    public EnvironmentAccessBuilder Desktop() => With(_settings with { Desktop = AgentPartChoice.Default });

    /// <summary>Uses the desktop with this name.</summary>
    public EnvironmentAccessBuilder Desktop(string name) => With(_settings with { Desktop = AgentPartChoice.Named(name) });

    /// <summary>Uses the parts of the application's own with these names, such as a database (<see cref="CustomPartDefinition"/>).</summary>
    public EnvironmentAccessBuilder Use(params string[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return With(_settings with { Parts = [.. _settings.Parts ?? [], .. parts] });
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
