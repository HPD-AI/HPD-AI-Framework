// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Collections.Immutable;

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
}

/// <summary>A section backed by one settings record held on <see cref="AgentRunConfig"/>.</summary>
internal sealed class RunSection<T> : RunSection where T : class, ISettings<T>, new()
{
    private readonly Func<AgentRunConfig, T?> _get;
    private readonly Action<AgentRunConfig, T?> _set;

    internal RunSection(string name, Func<AgentRunConfig, T?> get, Action<AgentRunConfig, T?> set) : base(name) { _get = get; _set = set; }

    private string Path => "run." + Name;
    private string ResetPrefix => "/" + Name;
    private const string ResetLocation = "run.resets";

    internal T? Get(AgentRunConfig run) => _get(run);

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
        new("toolOutputs", static run => run.ToolOutputs, static (run, value) => run.ToolOutputs = value);

    /// <summary>The voice section; its nested groups (<c>/voice/turn/completeSilence</c>) are reset by multi-segment pointers.</summary>
    internal static RunSection<VoiceSettings> Voice { get; } =
        new("voice", static run => run.Voice, static (run, value) => run.Voice = value);

    /// <summary>The compaction section.</summary>
    internal static RunSection<CompactionSettings> Compaction { get; } =
        new("compaction", static run => run.Compaction, static (run, value) => run.Compaction = value);

    /// <summary>The collapsing section.</summary>
    internal static RunSection<CollapsingSettings> Collapsing { get; } =
        new("collapsing", static run => run.Collapsing, static (run, value) => run.Collapsing = value);

    /// <summary>The provider client families; each family is a nested group, so <c>/clients/chat/temperature</c> and <c>/clients/chat</c> are reset pointers.</summary>
    internal static RunSection<ClientsSettings> Clients { get; } =
        new("clients", static run => run.Clients, static (run, value) => run.Clients = value ?? new ClientsSettings());

    /// <summary>The system-instruction section (<c>/systemInstructions/text</c>, <c>/systemInstructions/append</c>).</summary>
    internal static RunSection<SystemInstructionsSettings> SystemInstructions { get; } =
        new("systemInstructions", static run => run.SystemInstructions, static (run, value) => run.SystemInstructions = value);

    /// <summary>The tool section.</summary>
    internal static RunSection<AgentToolsSettings> Tools { get; } =
        new("tools", static run => run.Tools, static (run, value) => run.Tools = value);

    /// <summary>The run context section. Run-only: the agent definition has none.</summary>
    internal static RunSection<AgentContextSettings> Context { get; } =
        new("context", static run => run.Context, static (run, value) => run.Context = value);

    /// <summary>The streaming section.</summary>
    internal static RunSection<StreamingSettings> Streaming { get; } =
        new("streaming", static run => run.Streaming, static (run, value) => run.Streaming = value);

    /// <summary>The security section; the sandbox is a nested group (<c>/security/sandbox/escape</c>). Narrowing members cannot be reset below a lower layer.</summary>
    internal static RunSection<AgentSecuritySettings> Security { get; } =
        new("security", static run => run.Security, static (run, value) => run.Security = value);

    /// <summary>The Goal section; the policy keys are a nested group (<c>/goals/policies/completion</c>).</summary>
    internal static RunSection<Goals.GoalSettings> Goals { get; } =
        new("goals", static run => run.Goals, static (run, value) => run.Goals = value);

    /// <summary>The ToolGraph section.</summary>
    internal static RunSection<ToolGraphSettings> ToolGraph { get; } =
        new("toolGraph", static run => run.ToolGraph, static (run, value) => run.ToolGraph = value);

    /// <summary>Every registered section, looked up by name. A later setting adds one entry here.</summary>
    internal static IReadOnlyList<RunSection> All { get; } =
        [ToolOutputs, Voice, Compaction, Collapsing, Clients, SystemInstructions, Tools, Context, Streaming, Security, Goals, ToolGraph];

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
