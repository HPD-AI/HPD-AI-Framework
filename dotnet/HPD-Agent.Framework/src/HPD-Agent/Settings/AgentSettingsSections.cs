using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>Describes one setting section registered by a library outside core, for schema export.</summary>
/// <param name="Name">The wire name, the member the section is read from beside the core sections.</param>
/// <param name="TypeName">The full name of the settings record.</param>
/// <param name="RunSettable">Whether a run may set any member; a run-side schema lists the section only then.</param>
/// <param name="Schema">The JSON schema of the record: camel-case names, with each member's <c>x-runSettable</c> and <c>x-combine</c> flags.</param>
public sealed record AgentSectionDescription(string Name, string TypeName, bool RunSettable, JsonObject Schema);

/// <summary>
/// The entry points a library outside core uses, through the code its source generator writes, to give an <c>[AgentConfig]</c> record
/// a section of its own on <see cref="AgentConfig"/> and <see cref="AgentRunConfig"/>. A library author does not call them: declare
/// <c>[AgentConfig(Section = "browser", AgentSection = true)]</c> and the generator writes <c>config.Browser</c> and
/// <c>config.WithBrowser(...)</c>, and registers the section when the library's module loads.
/// </summary>
/// <remarks>
/// A section is stored under its name in an immutable keyed store on the definition, the run and the sub-agent defaults. It is read and
/// written as the member of that name beside the core sections, layered and reset by its <see cref="Combine"/> rules, and refused when
/// it holds a process-local member where a portable copy is needed. Nothing here uses reflection.
/// </remarks>
public static class AgentSettingsSections
{
    /// <summary>
    /// Registers the section <typeparamref name="T"/> declares so documents can name it. Registering the same type again does nothing.
    /// The generator's module initializer calls this when the declaring library loads; call it yourself only for a section whose
    /// library is otherwise not touched before a document naming it is read.
    /// </summary>
    /// <exception cref="InvalidOperationException">The section name is invalid, core uses it, or another type registered it.</exception>
    public static void Register<T>() where T : class, ISettings<T>, new() => ExtensionSections.Register<T>();

    /// <summary>Describes every section registered so far, by name, so a schema exporter can list the sections a host loaded.</summary>
    public static IReadOnlyList<AgentSectionDescription> Describe() =>
        [.. ExtensionSections.All.OrderBy(static section => section.Name, StringComparer.Ordinal)
            .Select(static section => new AgentSectionDescription(section.Name, section.SettingsType.FullName ?? section.SettingsType.Name, section.RunSettable, section.Schema()))];

    /// <summary>Gets the section's value on a definition; the defaults when it was never set.</summary>
    public static T Get<T>(AgentConfig config) where T : class, ISettings<T>, new()
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.ExtensionSettings.TryGet(T.Section, out var value) ? (T)value : new T();
    }

    /// <summary>Sets the section's value on a definition and returns the same definition.</summary>
    public static AgentConfig Set<T>(AgentConfig config, T value) where T : class, ISettings<T>, new()
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(value);
        ExtensionSections.Register<T>();
        config.ExtensionSettings = config.ExtensionSettings.With(T.Section, value);
        return config;
    }

    /// <summary>Gets the section's value on a run; null when the run does not set the section.</summary>
    public static T? Get<T>(AgentRunConfig run) where T : class, ISettings<T>, new()
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.ExtensionSettings.TryGet(T.Section, out var value) ? (T)value : null;
    }

    /// <summary>Sets the section's value on a run (null removes it) and returns the same run.</summary>
    /// <exception cref="InvalidOperationException">The record has no <see cref="RunConfigAttribute"/> member, so a run cannot set it.</exception>
    public static AgentRunConfig Set<T>(AgentRunConfig run, T? value) where T : class, ISettings<T>, new()
    {
        ArgumentNullException.ThrowIfNull(run);
        var section = ExtensionSections.Register<T>();
        if (section.Run is null)
            throw new InvalidOperationException($"'{typeof(T).FullName}' has no [RunConfig] member, so a run cannot set its section '{T.Section}'.");
        section.Run.Set(run, value);
        return run;
    }

    /// <summary>
    /// Gets the settings a run actually uses: the definition's value layered with the run's section value and the run's resets. With no run,
    /// or a record that no run may change, it is the definition's value.
    /// </summary>
    public static T Resolve<T>(AgentConfig definition, AgentRunConfig? run) where T : class, ISettings<T>, new()
    {
        ArgumentNullException.ThrowIfNull(definition);
        var value = Get<T>(definition);
        return run is not null && ExtensionSections.Register<T>().Run is { } section ? section.Resolve(value, run) : value;
    }
}
