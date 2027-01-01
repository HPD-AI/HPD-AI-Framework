namespace HPD.Agent.ToolHarness.Coding.Debugging;

public enum DebugAdapterSelectionKind
{
    Available,
    Unavailable,
    NoMatch,
    Ambiguous
}

public enum DebugAdapterSelectionOperation
{
    Launch,
    Attach
}

public sealed record DebugAdapterSelectionPolicy
{
    public IReadOnlySet<string> EnabledAdapters { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> DisabledAdapters { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> EnabledExperimentalAdapters { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

public sealed record DebugAdapterSelectionContext
{
    public DebugAdapterSelectionOperation Operation { get; init; }
    public string? ExplicitAdapterId { get; init; }
    public string? Language { get; init; }
    public string? RuntimeLanguageHint { get; init; }
    public string? FileExtension { get; init; }
    public required DebugTargetKind TargetKind { get; init; }
    public IReadOnlySet<string> MatchedRootMarkers { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public required string ProjectMarkerFingerprint { get; init; }
    public required DebugAdapterResolutionContext Resolution { get; init; }
    public DebugAdapterSelectionPolicy Policy { get; init; } = new();
    public int MaxReportedCandidates { get; init; } = 8;
}

public sealed record DebugAdapterSelectionCandidate(
    string AdapterId,
    DebugAdapterAvailability Availability,
    int Score)
{
    /// <summary>The programs the adapter is started with, one of which is needed.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];
    /// <summary>Where one of them is, when it is only out of the sandbox's sight.</summary>
    internal string? HiddenAt { get; init; }
}

public sealed record DebugAdapterSelectionResult
{
    public required DebugAdapterSelectionKind Kind { get; init; }
    public DebugAdapterCatalogEntry? Entry { get; init; }
    public IDebugAdapterFactory? Factory { get; init; }
    public IReadOnlyList<DebugAdapterSelectionCandidate> Candidates { get; init; } = [];
    /// <summary>Matching adapters the settings turn off.</summary>
    public IReadOnlyList<string> TurnedOff { get; init; } = [];
    /// <summary>Matching adapters that are used only when they are named or turned on in the settings.</summary>
    public IReadOnlyList<string> OnlyByName { get; init; } = [];

    /// <summary>The selected adapter; what is missing or turned off, in words, when there is none.</summary>
    internal (DebugAdapterDescriptor Descriptor, IDebugAdapterFactory Factory) Require() => Kind switch
    {
        DebugAdapterSelectionKind.Available when Entry is not null && Factory is not null => (Entry.Descriptor, Factory),
        DebugAdapterSelectionKind.NoMatch when TurnedOff.Count + OnlyByName.Count > 0 => throw new DebugStartPlanningException(
            "adapter_turned_off",
            "No debugger is turned on for this target." +
            (TurnedOff.Count > 0 ? $" Turned off in the settings: {string.Join(", ", TurnedOff)}." : "") +
            (OnlyByName.Count > 0 ? $" Used only when named as the adapter: {string.Join(", ", OnlyByName)}." : "")),
        DebugAdapterSelectionKind.NoMatch => throw new DebugStartPlanningException(
            "adapter_not_found", "There is no debugger for this target."),
        DebugAdapterSelectionKind.Unavailable => throw new DebugStartPlanningException(
            "adapter_unavailable",
            "No debugger for this target can be used where the agent works. " + string.Join(" ", Candidates.Select(Explain))),
        DebugAdapterSelectionKind.Ambiguous => throw new DebugStartPlanningException(
            "adapter_ambiguous",
            $"Several debuggers fit this target. Name one as the adapter: {string.Join(", ", Candidates.Select(static candidate => candidate.AdapterId))}."),
        _ => throw new DebugStartPlanningException("adapter_unavailable", "Debug adapter selection failed.")
    };

    private static string Explain(DebugAdapterSelectionCandidate candidate)
    {
        var commands = string.Join(" or ", candidate.Commands.Select(static command => $"'{command}'"));
        return candidate.AdapterId + ": " + candidate.Availability.SafeReasonCode switch
        {
            "ADAPTER_COMMAND_NOT_AVAILABLE" when candidate.HiddenAt is { } path => EnvironmentPrograms.Hidden(path),
            "ADAPTER_COMMAND_NOT_AVAILABLE" or "ADAPTER_DOES_NOT_START" when candidate.AdapterId == "debugpy" =>
                $"{commands} is missing or does not have the package debugpy, in the project's virtual environment and on the PATH.",
            "ADAPTER_COMMAND_NOT_AVAILABLE" or "ADAPTER_DOES_NOT_START" when candidate.AdapterId == "gdb" =>
                $"{commands} was not found or was built without Python.",
            StandardDebugAdapterFactory.CannotSeeProcesses =>
                $"{commands} cannot see the processes here. A sandbox in a container needs Linux 6.12 or later, with Landlock, for it.",
            StandardDebugAdapterFactory.OpenToOthers =>
                $"{commands} listens on a port, and here other programs of this machine could use it to run code as the agent. " +
                "It needs a container, or on Linux a sandbox without all of the internet.",
            StandardDebugAdapterFactory.CannotMakePipes =>
                $"{commands} makes named pipes, which programs may not do in a sandbox on Windows. It needs a container.",
            StandardDebugAdapterFactory.CannotOpenPorts =>
                $"{commands} needs a port for itself, which programs may not open here. It needs a container.",
            StandardDebugAdapterFactory.CannotUseSockets =>
                $"{commands} needs Unix sockets, which programs may not use here.",
            "ADAPTER_DOES_NOT_START" =>
                $"{commands} does not start: its file is missing or broken.",
            "ADAPTER_COMMAND_NOT_AVAILABLE" =>
                $"{commands} was not found or does not start, in the project ({EnvironmentPrograms.Places}) and on the PATH.",
            "ADAPTER_DID_NOT_ANSWER" =>
                $"{commands} started and did not answer in {EnvironmentDebugAdapterToolResolver.ProbeTimeout.TotalSeconds:0} seconds. It may be faster the next time.",
            "ADAPTER_PROBE_DENIED_BY_ENVIRONMENT_POLICY" => $"the environment's limits do not let {commands} start.",
            "PROCESS_EXECUTION_BINDING_UNAVAILABLE" => "the environment does not run programs.",
            _ => "it is not trusted here."
        };
    }
}

public sealed class DebugAdapterSelector(
    DebugAdapterCatalog catalog,
    IDebugAdapterAvailabilityCache availabilityCache,
    IDebugAdapterTrustPolicy trustPolicy,
    IDebugWorkspaceCanonicalizer workspaceCanonicalizer)
{
    public async ValueTask<DebugAdapterSelectionResult> SelectAsync(
        DebugAdapterSelectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var explicitSelection = !string.IsNullOrWhiteSpace(context.ExplicitAdapterId);
        var canonicalWorkspace = workspaceCanonicalizer.Canonicalize(
            context.Resolution.ProjectDirectory ?? context.Resolution.WorkspaceRoot,
            context.Resolution.TargetPlatform);
        DebugAdapterCatalogEntry[] entries = explicitSelection
            ? catalog.TryGet(context.ExplicitAdapterId!, out var explicitEntry) &&
                IsMetadataMatch(explicitEntry.Descriptor, context, applyClassifier: false)
                ? [explicitEntry]
                : []
            : catalog.Entries.Where(entry => IsMetadataMatch(entry.Descriptor, context)).ToArray();
        if (entries.Length == 0)
            return new() { Kind = DebugAdapterSelectionKind.NoMatch };

        var turnedOff = new List<string>();
        var onlyByName = new List<string>();
        var candidates = new List<(DebugAdapterCatalogEntry Entry, IDebugAdapterFactory Factory, DebugAdapterAvailability Availability, int Score)>();
        foreach (var entry in entries)
        {
            if (!IsEnabled(entry.Descriptor, context.Policy, explicitSelection))
            {
                (context.Policy.DisabledAdapters.Contains(entry.Descriptor.Id) ? turnedOff : onlyByName).Add(entry.Descriptor.Id);
                continue;
            }
            var factory = catalog.GetFactory(entry.Descriptor.Id);
            var trustDecision = trustPolicy.Evaluate(entry.Descriptor);
            var effectiveResolution = context.Resolution with { TrustDecision = trustDecision };
            if (trustDecision.TrustLevel != DebugAdapterTrustLevel.Trusted)
            {
                candidates.Add((
                    entry,
                    factory,
                    new DebugAdapterAvailability(
                        DebugAdapterAvailabilityKind.Unavailable,
                        SafeReasonCode: trustDecision.ReasonCode),
                    Score(entry.Descriptor, context)));
                continue;
            }
            var key = new DebugAdapterAvailabilityCacheKey(
                entry.Descriptor.Id,
                entry.Descriptor.Provenance.PackageId,
                context.Resolution.EnvironmentId,
                context.Resolution.EnvironmentRevision,
                context.Resolution.TargetPlatform,
                canonicalWorkspace,
                context.ProjectMarkerFingerprint,
                effectiveResolution.PolicyRevision,
                trustDecision.PolicyRevision,
                context.Resolution.ProcessSandbox.Mode,
                context.Resolution.ProcessSandbox.Network.Mode);
            var availability = await availabilityCache.GetOrProbeAsync(
                key,
                token => factory.ProbeAsync(entry.Descriptor, effectiveResolution, token),
                cancellationToken).ConfigureAwait(false);
            candidates.Add((entry, factory, availability, Score(entry.Descriptor, context)));
        }
        if (candidates.Count == 0)
            return new() { Kind = DebugAdapterSelectionKind.NoMatch, TurnedOff = turnedOff, OnlyByName = onlyByName };

        var ordered = candidates.OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Entry.Descriptor.Id, StringComparer.Ordinal).ToArray();
        var available = ordered.Where(candidate => candidate.Availability.Kind == DebugAdapterAvailabilityKind.Available).ToArray();
        if (available.Length == 0)
            {
            var result = Result(DebugAdapterSelectionKind.Unavailable, ordered, context.MaxReportedCandidates);
            return result with
            {
                Candidates = [.. result.Candidates.Select(candidate =>
                    candidate with { HiddenAt = EnvironmentPrograms.HiddenFrom(context.Resolution.ProcessExecution, candidate.Commands) })],
            };
        }
        if (explicitSelection)
            return Result(DebugAdapterSelectionKind.Available, available, context.MaxReportedCandidates, available[0]);

        var topScore = available[0].Score;
        var top = available.Where(candidate => candidate.Score == topScore).ToArray();
        return top.Length == 1
            ? Result(DebugAdapterSelectionKind.Available, ordered, context.MaxReportedCandidates, top[0])
            : Result(DebugAdapterSelectionKind.Ambiguous, top, context.MaxReportedCandidates);
    }

    private static bool IsMetadataMatch(
        DebugAdapterDescriptor descriptor,
        DebugAdapterSelectionContext context,
        bool applyClassifier = true)
    {
        const DebugTargetKind attachKinds = DebugTargetKind.Process;
        if (context.Operation == DebugAdapterSelectionOperation.Attach && (context.TargetKind & attachKinds) == 0)
            return false;
        if (context.Operation == DebugAdapterSelectionOperation.Launch && (context.TargetKind & ~attachKinds) == 0)
            return false;
        if ((descriptor.TargetKinds & context.TargetKind) == 0)
            return false;
        if (context.Operation == DebugAdapterSelectionOperation.Attach &&
            context.RuntimeLanguageHint is not null &&
            !descriptor.Languages.Contains(context.RuntimeLanguageHint, StringComparer.OrdinalIgnoreCase))
            return false;
        if (!applyClassifier)
            return true;
        var hasClassifier = !string.IsNullOrWhiteSpace(context.Language) || !string.IsNullOrWhiteSpace(context.FileExtension);
        if (!hasClassifier)
            return true;
        return context.Language is not null && descriptor.Languages.Contains(context.Language, StringComparer.OrdinalIgnoreCase) ||
            context.FileExtension is not null && descriptor.FileExtensions.Contains(context.FileExtension, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsEnabled(DebugAdapterDescriptor descriptor, DebugAdapterSelectionPolicy policy, bool explicitSelection)
    {
        if (policy.DisabledAdapters.Contains(descriptor.Id))
            return false;
        var enabled = descriptor.EnabledByDefault || policy.EnabledAdapters.Contains(descriptor.Id) || explicitSelection;
        return enabled && (!descriptor.Experimental || policy.EnabledExperimentalAdapters.Contains(descriptor.Id) || explicitSelection);
    }

    private static int Score(DebugAdapterDescriptor descriptor, DebugAdapterSelectionContext context)
    {
        var score = descriptor.Priority * 100;
        if (context.Language is not null && descriptor.Languages.Contains(context.Language, StringComparer.OrdinalIgnoreCase)) score += 20;
        if (context.RuntimeLanguageHint is not null && descriptor.Languages.Contains(context.RuntimeLanguageHint, StringComparer.OrdinalIgnoreCase)) score += 15;
        if (context.FileExtension is not null && descriptor.FileExtensions.Contains(context.FileExtension, StringComparer.OrdinalIgnoreCase)) score += 10;
        score += descriptor.RootMarkers.Count(context.MatchedRootMarkers.Contains);
        return score;
    }

    private static DebugAdapterSelectionResult Result(
        DebugAdapterSelectionKind kind,
        IReadOnlyList<(DebugAdapterCatalogEntry Entry, IDebugAdapterFactory Factory, DebugAdapterAvailability Availability, int Score)> candidates,
        int limit,
        (DebugAdapterCatalogEntry Entry, IDebugAdapterFactory Factory, DebugAdapterAvailability Availability, int Score)? selected = null) => new()
    {
        Kind = kind,
        Entry = selected?.Entry,
        Factory = selected?.Factory,
        Candidates = candidates.Take(Math.Clamp(limit, 1, 32))
            .Select(candidate => new DebugAdapterSelectionCandidate(candidate.Entry.Descriptor.Id, candidate.Availability, candidate.Score)
                { Commands = candidate.Entry.Descriptor.CommandHints }).ToArray()
    };
}
