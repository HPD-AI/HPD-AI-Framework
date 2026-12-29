// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Collections.Immutable;
using HPD.Agent.Providers;

namespace HPD.Agent;

/// <summary>
/// One setting section of a run (<c>toolOutputs</c>). A run stores its section as an <c>[AgentConfig]</c> record and its resets as
/// absolute pointers (<c>/toolOutputs/maxInlineResultBytes</c>); the section's name is the first pointer segment and the rest is the
/// member pointer the settings runtime resolves. Registering a section in <see cref="RunSections"/> is all a later slice does to make a
/// setting resettable, layerable and validated for a run.
/// </summary>
internal abstract class RunSection
{
    private protected RunSection(string name) => Name = name;

    /// <summary>Gets the first pointer segment and the JSON member name of the section.</summary>
    internal string Name { get; }

    /// <summary>Refuses a section that sets a definition-only member or carries a bad reset.</summary>
    internal abstract void Validate(AgentRunConfig run, ImmutableArray<string> local);

    /// <summary>Layers <paramref name="layer"/>'s section (and its resets) over <paramref name="result"/>'s, in place.</summary>
    internal abstract void Compose(AgentRunConfig result, ref ImmutableArray<string> resultLocal, AgentRunConfig layer, ImmutableArray<string> layerLocal);

    /// <summary>Carries this section of <paramref name="from"/> to <paramref name="to"/> as it is.</summary>
    internal abstract void Copy(AgentRunConfig from, AgentRunConfig to);

    /// <summary>Checks the section's own rules, then rewrites it in <paramref name="run"/> as the run's immutable capture.</summary>
    internal abstract void Capture(AgentRunConfig run, ProviderComposition? composition);

    /// <summary>Gets whether sub-agent defaults carry this section, so descendants can be given it.</summary>
    internal abstract bool InDefaults { get; }

    /// <summary>Carries this section of sub-agent defaults to a run; a no-op for a section the defaults do not carry.</summary>
    internal abstract void FromDefaults(SubAgentRunDefaults defaults, AgentRunConfig run);

    /// <summary>Carries this section of a run to sub-agent defaults; a no-op for a section the defaults do not carry.</summary>
    internal abstract void ToDefaults(AgentRunConfig run, SubAgentRunDefaults defaults);

    /// <summary>Names the first member of this section that <paramref name="defaults"/> sets and only code can, or null.</summary>
    internal abstract string? LocalSetInDefaults(SubAgentRunDefaults defaults);

    /// <summary>Lists the members of this section that <paramref name="run"/> sets and only code can (process-local or code-only), by <c>section.member</c> path.</summary>
    internal abstract IReadOnlyList<ProcessLocalValue> LocalSet(AgentRunConfig run);
}

/// <summary>A section backed by one settings record held on <see cref="AgentRunConfig"/>.</summary>
internal sealed class RunSection<T> : RunSection where T : class, ISettings<T>, new()
{
    private readonly Func<AgentRunConfig, T?> _get;
    private readonly Action<AgentRunConfig, T?> _set;
    private readonly Func<SubAgentRunDefaults, T?>? _getDefaults;
    private readonly Action<SubAgentRunDefaults, T?>? _setDefaults;
    private readonly Func<T, ProviderComposition?, T>? _snapshot;
    private readonly Func<T, IEnumerable<string>>? _check;

    /// <param name="name">The first pointer segment and JSON member name.</param>
    /// <param name="get">Reads the section from a run.</param>
    /// <param name="set">Writes the section to a run.</param>
    /// <param name="getDefaults">Reads the section from sub-agent defaults; null when the defaults do not carry it.</param>
    /// <param name="setDefaults">Writes the section to sub-agent defaults.</param>
    /// <param name="snapshot">Rewrites the parts of a captured value a later change to its source could reach; omitted when a value is already immutable.</param>
    /// <param name="check">Names the semantic errors of a run's value beyond the member rules.</param>
    internal RunSection(string name, Func<AgentRunConfig, T?> get, Action<AgentRunConfig, T?> set,
        Func<SubAgentRunDefaults, T?>? getDefaults = null, Action<SubAgentRunDefaults, T?>? setDefaults = null,
        Func<T, ProviderComposition?, T>? snapshot = null, Func<T, IEnumerable<string>>? check = null) : base(name)
    {
        _get = get; _set = set; _getDefaults = getDefaults; _setDefaults = setDefaults; _snapshot = snapshot; _check = check;
    }

    internal override bool InDefaults => _getDefaults is not null;

    internal override void Copy(AgentRunConfig from, AgentRunConfig to) => _set(to, _get(from));

    internal override void FromDefaults(SubAgentRunDefaults defaults, AgentRunConfig run)
    {
        if (_getDefaults is not null) _set(run, _getDefaults(defaults));
    }

    internal override void ToDefaults(AgentRunConfig run, SubAgentRunDefaults defaults)
    {
        if (_setDefaults is not null) _setDefaults(defaults, _get(run));
    }

    internal override string? LocalSetInDefaults(SubAgentRunDefaults defaults)
        => _getDefaults?.Invoke(defaults) is { } value
            ? Settings.FirstProcessLocalSet(value) ?? Settings.CodeOnlyValues(value, Name).Select(local => local.Path[(Name.Length + 1)..]).FirstOrDefault() : null;

    internal override IReadOnlyList<ProcessLocalValue> LocalSet(AgentRunConfig run)
        => _get(run) is { } value ? [.. Settings.ProcessLocalValues(value, Name), .. Settings.CodeOnlyValues(value, Name)] : [];

    internal override void Capture(AgentRunConfig run, ProviderComposition? composition)
    {
        if (_get(run) is not { } value) return;
        if (_check is not null && _check(value).ToArray() is { Length: > 0 } errors)
            throw new InvalidOperationException(string.Join(" ", errors));
        if (_snapshot is not null) _set(run, _snapshot(value, composition));
    }

    private string Path => "run." + Name;
    private string ResetPrefix => "/" + Name;
    private const string ResetLocation = "run.resets";

    internal T? Get(AgentRunConfig run) => _get(run);

    internal void Set(AgentRunConfig run, T? value) => _set(run, value);

    internal override void Validate(AgentRunConfig run, ImmutableArray<string> local)
    {
        if (_get(run) is { } value) Settings.ValidateRun(value, Path);
        foreach (var pointer in local) Settings.ParseReset<T>(pointer, Path, ResetPrefix, ResetLocation);
    }

    /// <summary>The effective settings: the definition layered with the run's section value, after the run's resets.</summary>
    internal T Resolve(T? definition, AgentRunConfig? run)
    {
        definition ??= new T();
        if (run is null) return definition;
        var value = _get(run);
        var local = RunSections.LocalResets(run, Name);
        if (value is null && local.IsDefaultOrEmpty) return definition;
        return Settings.Resolve(definition, [new SettingsLayer<T>(value ?? new T(), local, Path, ResetPrefix, ResetLocation)]);
    }

    internal override void Compose(AgentRunConfig result, ref ImmutableArray<string> resultLocal, AgentRunConfig layer, ImmutableArray<string> layerLocal)
    {
        var higher = _get(layer);
        if (higher is null && layerLocal.IsDefaultOrEmpty) return;
        var (value, resets) = Settings.Compose(_get(result) ?? new T(), resultLocal, higher ?? new T(), layerLocal, Path, ResetPrefix, ResetLocation);
        _set(result, value);
        resultLocal = resets;
    }
}

/// <summary>The sections a run may reset, and the shared handling of <see cref="AgentRunConfig.Resets"/>.</summary>
internal static class RunSections
{
    /// <summary>The tool-output section.</summary>
    internal static RunSection<ToolOutputSettings> ToolOutputs { get; } =
        new("toolOutputs", static run => run.ToolOutputs, static (run, value) => run.ToolOutputs = value,
            static defaults => defaults.ToolOutputs, static (defaults, value) => defaults.ToolOutputs = value,
            check: static value => value.Validate("ToolOutputs"));

    /// <summary>The tool-input section: how much of each tool's input schema the model is sent.</summary>
    internal static RunSection<ToolInputSettings> ToolInputs { get; } =
        new("toolInputs", static run => run.ToolInputs, static (run, value) => run.ToolInputs = value,
            static defaults => defaults.ToolInputs, static (defaults, value) => defaults.ToolInputs = value,
            check: static value => value.Validate("ToolInputs"));

    /// <summary>The voice section; its nested groups (<c>/voice/turn/completeSilence</c>) are reset by multi-segment pointers.</summary>
    internal static RunSection<VoiceSettings> Voice { get; } =
        new("voice", static run => run.Voice, static (run, value) => run.Voice = value,
            static defaults => defaults.Voice, static (defaults, value) => defaults.Voice = value,
            check: static value => value.Validate("Voice", onlySet: true));

    /// <summary>The compaction section.</summary>
    internal static RunSection<CompactionSettings> Compaction { get; } =
        new("compaction", static run => run.Compaction, static (run, value) => run.Compaction = value,
            static defaults => defaults.Compaction, static (defaults, value) => defaults.Compaction = value,
            snapshot: static (value, composition) => AgentRunConfigSnapshot.CloneCompaction(value, composition)!);

    /// <summary>The collapsing section.</summary>
    internal static RunSection<CollapsingSettings> Collapsing { get; } =
        new("collapsing", static run => run.Collapsing, static (run, value) => run.Collapsing = value,
            static defaults => defaults.Collapsing, static (defaults, value) => defaults.Collapsing = value);

    /// <summary>
    /// The provider client families; each family is a nested group, so <c>/clients/chat/temperature</c> and <c>/clients/chat</c> are reset pointers.
    /// Sub-agent defaults do not carry it: what a descendant inherits from a client selection is decided by propagation scopes and client inheritance.
    /// </summary>
    internal static RunSection<ClientsSettings> Clients { get; } =
        new("clients", static run => run.Clients, static (run, value) => run.Clients = value ?? new ClientsSettings(),
            snapshot: static (value, composition) => AgentRunConfigSnapshot.SnapshotProviderPayloads(SubAgentClientSelections.CloneClients(value), composition));

    /// <summary>The system-instruction section (<c>/systemInstructions/text</c>, <c>/systemInstructions/append</c>).</summary>
    internal static RunSection<SystemInstructionsSettings> SystemInstructions { get; } =
        new("systemInstructions", static run => run.SystemInstructions, static (run, value) => run.SystemInstructions = value,
            static defaults => defaults.SystemInstructions, static (defaults, value) => defaults.SystemInstructions = value);

    /// <summary>The tool section.</summary>
    internal static RunSection<AgentToolsSettings> Tools { get; } =
        new("tools", static run => run.Tools, static (run, value) => run.Tools = value,
            static defaults => defaults.Tools, static (defaults, value) => defaults.Tools = value);

    /// <summary>The run context section. Run-only: the agent definition has none.</summary>
    internal static RunSection<AgentContextSettings> Context { get; } =
        new("context", static run => run.Context, static (run, value) => run.Context = value,
            static defaults => defaults.Context, static (defaults, value) => defaults.Context = value,
            snapshot: static (value, _) => AgentContextSnapshot.Capture(value)!);

    /// <summary>The streaming section.</summary>
    internal static RunSection<StreamingSettings> Streaming { get; } =
        new("streaming", static run => run.Streaming, static (run, value) => run.Streaming = value,
            static defaults => defaults.Streaming, static (defaults, value) => defaults.Streaming = value);

    /// <summary>The security section; the sandbox is a nested group (<c>/security/sandbox/escape</c>). Narrowing members cannot be reset below a lower layer.</summary>
    internal static RunSection<AgentSecuritySettings> Security { get; } =
        new("security", static run => run.Security, static (run, value) => run.Security = value,
            static defaults => defaults.Security, static (defaults, value) => defaults.Security = value);

    /// <summary>The Goal section; the policy keys are a nested group (<c>/goals/policies/completion</c>).</summary>
    internal static RunSection<Goals.GoalSettings> Goals { get; } =
        new("goals", static run => run.Goals, static (run, value) => run.Goals = value,
            static defaults => defaults.Goals, static (defaults, value) => defaults.Goals = value);

    /// <summary>The ToolGraph section.</summary>
    internal static RunSection<ToolGraphSettings> ToolGraph { get; } =
        new("toolGraph", static run => run.ToolGraph, static (run, value) => run.ToolGraph = value,
            static defaults => defaults.ToolGraph, static (defaults, value) => defaults.ToolGraph = value,
            check: static value => value.Validate("ToolGraph"));

    /// <summary>Where a run works, and what it takes away from the agent's access there.</summary>
    internal static RunSection<EnvironmentSettings> Environment { get; } =
        new("environment", static run => run.Environment, static (run, value) => run.Environment = value,
            static defaults => defaults.Environment, static (defaults, value) => defaults.Environment = value);

    private static readonly object ExtensionGate = new();
    private static volatile IReadOnlyList<RunSection> s_all =
        [ToolOutputs, ToolInputs, Voice, Compaction, Collapsing, Clients, SystemInstructions, Tools, Context, Streaming, Security, Goals, ToolGraph, Environment];

    /// <summary>Every registered section, looked up by name: the core sections, then each run-settable section a library outside core registered.</summary>
    internal static IReadOnlyList<RunSection> All => s_all;

    /// <summary>Registers a run section declared outside core; <see cref="ExtensionSections"/> guarantees its name is unique.</summary>
    internal static void AddExtension(RunSection section)
    {
        lock (ExtensionGate) s_all = [.. s_all, section];
    }

    /// <summary>Carries every section of a run, and the resets that name them, to another run as they are.</summary>
    internal static void CopyAll(AgentRunConfig from, AgentRunConfig to)
    {
        foreach (var section in All) section.Copy(from, to);
        to.Resets = from.Resets?.ToList();
    }

    /// <summary>Checks and rewrites every section of a run as its immutable capture.</summary>
    internal static void CaptureAll(AgentRunConfig run, ProviderComposition? composition)
    {
        foreach (var section in All) section.Capture(run, composition);
    }

    /// <summary>The sections sub-agent defaults carry, as a run: the form layering works on.</summary>
    internal static AgentRunConfig FromDefaults(SubAgentRunDefaults defaults)
    {
        var run = new AgentRunConfig { Resets = defaults.Resets?.ToList() };
        foreach (var section in All) section.FromDefaults(defaults, run);
        return run;
    }

    /// <summary>Refuses defaults that set a definition-only member, one only code can set, or a reset the defaults cannot carry.</summary>
    internal static void ValidateDefaults(SubAgentRunDefaults defaults)
    {
        const string location = "descendantDefaults.resets";
        foreach (var pointer in defaults.Resets ?? [])
        {
            var (name, _) = SplitPointer(pointer);
            if (!All.First(section => section.Name == name).InDefaults)
                throw Settings.Error("override_reset_unknown", location, $"{location}: '{pointer}' names a section that descendant defaults do not carry.");
        }
        Validate(FromDefaults(defaults));
        foreach (var section in All)
            if (section.LocalSetInDefaults(defaults) is { } local)
                throw Settings.Error("override_not_portable", "descendantDefaults." + section.Name + "." + local,
                    $"descendantDefaults.{section.Name}.{local} can only be set in code for a run and has no wire form, so descendant defaults cannot carry it.");
    }

    /// <summary>Writes the sections of a run that sub-agent defaults carry, and the resets that name them, to the defaults.</summary>
    internal static void ToDefaults(AgentRunConfig run, SubAgentRunDefaults defaults)
    {
        foreach (var section in All) section.ToDefaults(run, defaults);
        var carried = All.Where(static section => section.InDefaults).Select(static section => section.Name).ToHashSet(StringComparer.Ordinal);
        var resets = Split(run.Resets).Where(pair => carried.Contains(pair.Key))
            .SelectMany(static pair => pair.Value.Select(local => "/" + pair.Key.Replace("~", "~0").Replace("/", "~1") + local)).ToList();
        defaults.Resets = resets.Count == 0 ? null : resets;
    }

    /// <summary>Splits absolute reset pointers by section; an unregistered first segment is an <c>override_reset_unknown</c> error.</summary>
    internal static Dictionary<string, ImmutableArray<string>> Split(IEnumerable<string>? resets)
    {
        var groups = new Dictionary<string, ImmutableArray<string>.Builder>(StringComparer.Ordinal);
        foreach (var pointer in resets ?? [])
        {
            var (name, local) = SplitPointer(pointer);
            if (!groups.TryGetValue(name, out var builder)) groups[name] = builder = ImmutableArray.CreateBuilder<string>();
            builder.Add(local);
        }
        return groups.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToImmutable(), StringComparer.Ordinal);
    }

    private static (string Section, string Local) SplitPointer(string? pointer)
    {
        const string location = "run.resets";
        if (string.IsNullOrEmpty(pointer))
            throw Settings.Error("override_reset_invalid", location, $"{location}: the root pointer is not a valid reset; name a section and a member.");
        if (pointer[0] != '/')
            throw Settings.Error("override_reset_invalid", location, $"{location}: '{pointer}' is not an RFC 6901 pointer.");
        var slash = pointer.IndexOf('/', 1);
        var section = (slash < 0 ? pointer.Substring(1) : pointer.Substring(1, slash - 1)).Replace("~1", "/").Replace("~0", "~");
        if (!All.Any(candidate => string.Equals(candidate.Name, section, StringComparison.Ordinal)))
            throw Settings.Error("override_reset_unknown", location, $"{location}: '{pointer}' does not name a resettable section; known sections are {string.Join(", ", All.Select(static candidate => candidate.Name))}.");
        if (slash < 0 || slash == pointer.Length - 1)
            throw Settings.Error("override_reset_invalid", location, $"{location}: '{pointer}' names a whole section; name a member to reset.");
        return (section, pointer.Substring(slash));
    }

    /// <summary>The member pointers (relative to the section) a run's resets name for one section.</summary>
    internal static ImmutableArray<string> LocalResets(AgentRunConfig run, string section)
        => run.Resets is not { Count: > 0 } ? ImmutableArray<string>.Empty : Split(run.Resets).TryGetValue(section, out var local) ? local : ImmutableArray<string>.Empty;

    /// <summary>Checks every section's value and every reset pointer of a run.</summary>
    internal static void Validate(AgentRunConfig run)
    {
        var groups = Split(run.Resets);
        foreach (var section in All)
            section.Validate(run, groups.TryGetValue(section.Name, out var local) ? local : ImmutableArray<string>.Empty);
    }

    /// <summary>Layers one run over another, section by section, and rewrites <see cref="AgentRunConfig.Resets"/> to the combined list.</summary>
    internal static void Compose(AgentRunConfig result, AgentRunConfig layer)
    {
        var lower = Split(result.Resets); var higher = Split(layer.Resets);
        var combined = ImmutableArray.CreateBuilder<string>();
        foreach (var section in All)
        {
            var resultLocal = lower.TryGetValue(section.Name, out var a) ? a : ImmutableArray<string>.Empty;
            var layerLocal = higher.TryGetValue(section.Name, out var b) ? b : ImmutableArray<string>.Empty;
            section.Compose(result, ref resultLocal, layer, layerLocal);
            foreach (var pointer in resultLocal) combined.Add("/" + section.Name.Replace("~", "~0").Replace("/", "~1") + pointer);
        }
        result.Resets = combined.Count == 0 ? null : [.. combined];
    }
}

/// <summary>Resolves the tool-output settings a run actually uses.</summary>
internal static class ToolOutputResolution
{
    /// <summary>The agent's tool-output settings with the run's tool-output layer and resets applied.</summary>
    internal static ToolOutputSettings Resolve(ToolOutputSettings? definition, AgentRunConfig? run)
        => RunSections.ToolOutputs.Resolve(definition, run);
}
