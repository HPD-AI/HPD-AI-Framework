using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>
/// One setting section declared in a library outside core: a settings record kept under its section name on the agent definition, on a
/// run and on sub-agent defaults, read and written as the member of that name beside the core sections. A section that has any
/// <see cref="RunConfigAttribute"/> member is also a <see cref="RunSection"/>, so layering, resets, workflows and sub-agent defaults treat it
/// exactly as they treat a core section.
/// </summary>
internal abstract class ExtensionSection
{
    private protected ExtensionSection(string name, Type type) { Name = name; SettingsType = type; }

    /// <summary>Gets the wire name and key.</summary>
    internal string Name { get; }

    /// <summary>Gets the settings record type.</summary>
    internal Type SettingsType { get; }

    /// <summary>Gets whether any member may be set in a run.</summary>
    internal abstract bool RunSettable { get; }

    /// <summary>Reads the section strictly; a run refuses a definition-only member.</summary>
    internal abstract object Read(JsonElement json, bool run);

    /// <summary>Writes the set members of a value.</summary>
    internal abstract JsonElement Write(object value);

    /// <summary>Lists the process-local members the value sets, by <c>section.member</c> path.</summary>
    internal abstract IReadOnlyList<ProcessLocalValue> Local(object value);

    /// <summary>Returns the value without its process-local members.</summary>
    internal abstract object ClearLocal(object value);

    /// <summary>Describes the wire shape.</summary>
    internal abstract JsonObject Schema();
}

internal sealed class ExtensionSection<T> : ExtensionSection where T : class, ISettings<T>, new()
{
    internal ExtensionSection(string name) : base(name, typeof(T))
    {
        RunSettable = T.Members.Any(static member => member.RunSettable);
        if (RunSettable)
            Run = new RunSection<T>(name,
                get: run => run.ExtensionSettings.TryGet(name, out var value) ? (T)value : null,
                set: (run, value) => run.ExtensionSettings = value is null ? run.ExtensionSettings.Without(name) : run.ExtensionSettings.With(name, value),
                getDefaults: defaults => defaults.ExtensionSettings.TryGet(name, out var value) ? (T)value : null,
                setDefaults: (defaults, value) => defaults.ExtensionSettings = value is null ? defaults.ExtensionSettings.Without(name) : defaults.ExtensionSettings.With(name, value));
    }

    internal override bool RunSettable { get; }

    /// <summary>Gets the run section; null when no member may be set in a run.</summary>
    internal RunSection<T>? Run { get; }

    internal override object Read(JsonElement json, bool run) => Settings.FromJson<T>(json, Name, run);

    internal override JsonElement Write(object value) => Settings.ToJson((T)value);

    internal override IReadOnlyList<ProcessLocalValue> Local(object value) => Settings.ProcessLocalValues((T)value, Name);

    internal override object ClearLocal(object value) => Settings.ClearProcessLocal((T)value);

    internal override JsonObject Schema() => Settings.JsonSchema<T>();
}

/// <summary>The sections registered by libraries outside core, looked up by wire name.</summary>
internal static class ExtensionSections
{
    private static readonly object Gate = new();
    private static volatile ImmutableDictionary<string, ExtensionSection> s_sections = ImmutableDictionary<string, ExtensionSection>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>
    /// The wire names core itself uses on a definition, a run or sub-agent defaults. A library cannot take one: it would be read as the core member
    /// and written twice. A test keeps this list equal to the members the JSON contracts declare.
    /// </summary>
    internal static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "allowUserQuestions", "capabilitySources", "clients", "collapsing", "compaction", "context", "enableAsyncValidation", "enableParentCommunication", "environment",
        "errorHandling", "functions", "goals", "handoffCompaction", "harnesses", "imageHandling", "includeReasoningInModelHistory", "maxAgenticIterations",
        "maxSubAgentDepth", "mcp", "mcpOptions", "messages", "middlewares", "name", "observability", "operationRetention", "planMode", "privacy",
        "providerProfiles", "resets", "resilience", "runtimeMiddleware", "security", "shutdown", "skills", "streaming", "structuredOutput",
        "systemInstructions", "toolGraph", "toolHarnesses", "toolInputs", "toolOutputs", "tools", "uploadStrategy", "validation", "voice", "whenBusy", "workspace",
        "agenticLoop", "descendantDefaults", "evaluations", "featureRunConfigs", "providerDefaults",
    };

    internal static ExtensionSection? TryGet(string name) => s_sections.TryGetValue(name, out var section) ? section : null;

    internal static IReadOnlyCollection<ExtensionSection> All => s_sections.Values.ToArray();

    internal static ExtensionSection Get(string name) => TryGet(name)
        ?? throw new InvalidOperationException($"The setting section '{name}' is not registered.");

    /// <summary>Registers the section <typeparamref name="T"/> declares; registering the same type again does nothing.</summary>
    internal static ExtensionSection<T> Register<T>() where T : class, ISettings<T>, new()
    {
        var name = T.Section;
        if (!IsValidName(name))
            throw new InvalidOperationException(
                $"'{typeof(T).FullName}' declares the section name '{name}', which is not a valid setting section name: use a camelCase name of letters and digits such as 'browser' in [AgentConfig(Section = \"browser\", AgentSection = true)].");
        lock (Gate)
        {
            if (s_sections.TryGetValue(name, out var existing))
            {
                if (existing.SettingsType == typeof(T)) return (ExtensionSection<T>)existing;
                throw new InvalidOperationException(
                    $"The setting section name '{name}' is declared by both '{existing.SettingsType.FullName}' and '{typeof(T).FullName}'. Section names must be unique across every loaded library: rename one.");
            }
            if (Reserved.Contains(name))
                throw new InvalidOperationException(
                    $"'{typeof(T).FullName}' declares the section name '{name}', which core already uses as a member of an agent definition or a run. Choose another name.");
            var section = new ExtensionSection<T>(name);
            s_sections = s_sections.Add(name, section);
            if (section.Run is { } run) RunSections.AddExtension(run);
            return section;
        }
    }

    private static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsAsciiLetterLower(name[0])) return false;
        foreach (var character in name) if (!char.IsAsciiLetterOrDigit(character)) return false;
        return true;
    }
}
