using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPDOS.ToolHarnesses.Middleware;

/// <summary>Portable, deeply immutable settings for the complete coding capability.</summary>
[AgentConfig(Section = "coding")]
public sealed partial record CodingHarnessConfig : IConfigValidator
{
    public partial ExecuteCommandOptions Commands { get; init; } = new();
    public partial GlobSearchOptions Glob { get; init; } = new();
    public partial EditFileConfig EditFile { get; init; } = new();
    public partial FileMutationConfig Files { get; init; } = new();

    public void Validate()
    {
        if (Glob.MaxTraversalEntries < 1 || Glob.TraversalTimeoutMilliseconds < 1)
            throw new AgentRunConfigurationException("CodingGlobSettingsInvalid", "config.glob", "Traversal limits must be positive.");
        if (Commands.DefaultTimeout <= TimeSpan.Zero || Commands.MaxTimeout < Commands.DefaultTimeout ||
            Commands.MaxActiveBackgroundCommands < 1 || Commands.MaxInlineCommandOutputChars < 1 ||
            Commands.MaxPersistedOutputBytes < 1 || Commands.MaxOutputChunkEventChars < 1 ||
            Commands.MaxOutputChunkEventsPerSecond < 1 || Commands.MaxOutputChunkEventsPerCommand < 1 ||
            Commands.MaxReadOutputDelay < TimeSpan.Zero || Commands.BackgroundStartSettleDelay < TimeSpan.Zero ||
            Commands.ProgressAfter < TimeSpan.Zero || Commands.AutoBackgroundAfter < TimeSpan.Zero || Commands.InactivityTimeout < TimeSpan.Zero)
            throw new AgentRunConfigurationException("CodingCommandSettingsInvalid", "config.commands", "Invalid command timeout or output limit.");

        if (EditFile is null || Files is null)
            throw new AgentRunConfigurationException("CodingFileMutationSettingsInvalid", "config", "Edit and file mutation settings are required.");

        EditFile.Validate();
        Files.Validate();
    }
}

/// <summary>Limits and deterministic recovery policy for EditFile.</summary>
[AgentConfig(Section = "editFile")]
public sealed partial record EditFileConfig
{
    [RunConfig(Combine.Replace)] public partial int MaxEdits { get; init; } = 20;
    [RunConfig(Combine.Replace)] public partial int MaxNormalizationNotes { get; init; } = 50;
    [RunConfig(Combine.Replace)] public partial int MinRecoveryOldStringChars { get; init; } = 10;
    [RunConfig(Combine.Replace)] public partial int MaxRecoveryCandidates { get; init; } = 20;
    [RunConfig(Combine.Replace)] public partial int MaxReplacementCandidates { get; init; } = 20_000;
    public partial EditRecoveryConfig Recovery { get; init; } = new();

    public void Validate()
    {
        if (MaxEdits < 1 ||
            MaxNormalizationNotes < 1 ||
            MinRecoveryOldStringChars < 10 ||
            MaxRecoveryCandidates < 1 ||
            MaxReplacementCandidates < 1)
        {
            throw new AgentRunConfigurationException(
                "CodingEditSettingsInvalid",
                "config.editFile",
                "Edit limits must be positive and recovery minimum characters cannot be less than 10.");
        }

        Recovery?.Validate();
    }
}

/// <summary>Enabled deterministic recovery strategies and protocol token map.</summary>
[AgentConfig(Section = "recovery")]
public sealed partial record EditRecoveryConfig
{
    public static ImmutableDictionary<string, string> DefaultDesanitizationMap { get; } =
        CreateDefaultDesanitizationMap();

    [RunConfig(Combine.Replace)] public partial bool QuoteNormalization { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial bool Desanitization { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial bool EscapedStringNormalization { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial bool TrimmedBoundary { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial bool IndentationOnlyBlock { get; init; } = true;
    [RunConfig(Combine.Replace)] public partial ImmutableDictionary<string, string>? DesanitizationMap { get; init; } =
        DefaultDesanitizationMap;

    public void Validate()
    {
        if (DesanitizationMap is null ||
            DesanitizationMap.Any(pair =>
                string.IsNullOrEmpty(pair.Key) ||
                string.IsNullOrEmpty(pair.Value)))
        {
            throw new AgentRunConfigurationException(
                "CodingEditRecoverySettingsInvalid",
                "config.editFile.recovery",
                "Desanitization entries must have non-empty keys and values.");
        }
    }

    private static ImmutableDictionary<string, string> CreateDefaultDesanitizationMap()
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string>(
            StringComparer.Ordinal);
        builder["<fnr>"] = "<function_results>";
        builder["< META_START >"] = "<META_START>";
        builder["< META_END >"] = "<META_END>";
        builder["< EOT >"] = "<EOT>";
        builder["< META >"] = "<META>";
        builder["< SOS >"] = "<SOS>";
        return builder.ToImmutable();
    }
}

/// <summary>Shared limits for EditFile and WriteFile mutations and events.</summary>
[AgentConfig(Section = "files")]
public sealed partial record FileMutationConfig
{
    [RunConfig(Combine.Replace)] public partial long MaxMutableFileBytes { get; init; } = 50L * 1024 * 1024;
    [RunConfig(Combine.Replace)] public partial int MaxEventSnapshotChars { get; init; } = 500_000;
    [RunConfig(Combine.Replace)] public partial int MaxEventTextEditChars { get; init; } = 100_000;
    [RunConfig(Combine.Replace)] public partial int MaxEventHunks { get; init; } = 200;
    [RunConfig(Combine.Replace)] public partial int DiffContextLines { get; init; } = 3;
    [RunConfig(Combine.Replace)] public partial int MaxEventNotes { get; init; } = 50;

    public void Validate()
    {
        if (MaxMutableFileBytes is < 1 or > int.MaxValue ||
            MaxEventSnapshotChars < 1 ||
            MaxEventTextEditChars < 1 ||
            MaxEventHunks < 1 ||
            DiffContextLines < 0 ||
            MaxEventNotes < 1)
        {
            throw new AgentRunConfigurationException(
                "CodingFileMutationSettingsInvalid",
                "config.files",
                "File mutation limits must be positive, context must be non-negative, and mutable files must fit the workspace read contract.");
        }
    }
}

/// <summary>Settings only. Provider implementations remain in the language-server registry.</summary>
[AgentConfig(Section = "languageServer")]
public sealed partial record LanguageServerSettings
{
    public partial bool Enabled { get; init; } = true;
    public partial ImmutableArray<string> EnabledServers { get; init; } = [];
    public partial ImmutableArray<string> DisabledServers { get; init; } = [];
    public partial ImmutableArray<string> EnabledExperimentalServers { get; init; } = [];
    public partial LanguageServerFeedbackOptions Feedback { get; init; } = new();
    public partial ImmutableArray<string> WorkspaceFolders { get; init; } = [];
    public partial ImmutableDictionary<string, object>? WorkspaceConfiguration { get; init; }
    public partial int ConfigVersion { get; init; }

    public LanguageServerOptions ToRuntime()
    {
        // Values arrive from JSON as JsonElement; a code-built value of another type is written to JSON first.
        var workspace = (WorkspaceConfiguration ?? ImmutableDictionary<string, object>.Empty)
            .ToDictionary(pair => pair.Key, pair => pair.Value is JsonElement element ? element : JsonSerializer.SerializeToElement(pair.Value), StringComparer.Ordinal);
        var configurationIdentity = workspace.Count == 0 ? null : Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n",
                workspace.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + ":" + pair.Value.GetRawText())))));
        return new LanguageServerOptions
        {
            Enabled = Enabled, EnabledServers = EnabledServers.ToImmutableHashSet(StringComparer.Ordinal),
            DisabledServers = DisabledServers.ToImmutableHashSet(StringComparer.Ordinal),
            EnabledExperimentalServers = EnabledExperimentalServers.ToImmutableHashSet(StringComparer.Ordinal),
            Feedback = Feedback, WorkspaceFolders = WorkspaceFolders,
            WorkspaceConfiguration = workspace.ToDictionary(pair => pair.Key, pair => (object?)pair.Value.Clone(), StringComparer.Ordinal),
            WorkspaceConfigurationIdentity = configurationIdentity, ConfigVersion = ConfigVersion
        };
    }
}
