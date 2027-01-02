using HPD.Agent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.FileSystemGlobbing;

public partial class CodingToolHarness
{
    private const int DefaultMatchLimit = 200;
    private const int MaxMatchLimit = 1000;
    private const int MaxGlobTraversalEntries = 50_000;

    private static readonly TimeSpan RecentMatchWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// Finds files or directories whose paths match a glob pattern as a bounded XML fragment.
    /// </summary>
    [AIFunction(ReadOnly = true, Replay = ReplayPolicy.Idempotent)]
    [RequiresPermission]
    [Description("Finds files or directories whose paths match a glob pattern. Use this when you know a filename or path shape such as **/*.cs, src/**/*.json, or **/*Tests.cs. Use ListDirectory to inspect a known folder, Grep to search file contents, and ReadFile to read a specific file. When exploring and several filename shapes are plausible, run multiple useful GlobSearch calls in parallel rather than serially guessing one pattern at a time.")]
    public async Task<string> GlobSearch(
        [Description("The glob pattern to match. It may be relative to path or absolute. Bare filenames search recursively.")] string pattern,
        [Description("The search root. Relative paths are resolved from the current working directory.")] string path = ".",
        [Description("The 1-based match number to start returning after filtering and sorting.")] int offset = 1,
        [Description("The maximum number of matches to return. Maximum: 1000.")] int limit = DefaultMatchLimit,
        [Description("Whether glob matching should be case-sensitive.")] bool caseSensitive = false,
        [Description("Whether to include hidden files and directories.")] bool includeHidden = false,
        [Description("Whether to respect ignore files such as .gitignore.")] bool respectIgnoreFiles = true,
        [Description("Filters matches by kind.")] GlobEntryKindFilter kind = GlobEntryKindFilter.Files,
        [Description("Controls match ordering.")] GlobSortBy sortBy = GlobSortBy.Path,
        [Description("Controls ascending or descending sort order.")] SortDirection sortDirection = SortDirection.Ascending,
        FunctionExecutionContext context = null!)
    {
        try
        {
            var argumentError = ValidateGlobSearchArguments(pattern, path, offset, limit, kind, sortBy, sortDirection);
            if (argumentError != null)
                return FormatGlobSearchError(path ?? string.Empty, argumentError);

            if (!CodingWorkspacePathAccess.TryGet(context, out var workspace))
            {
                return FormatGlobSearchError(
                    path ?? string.Empty,
                    "No Environment workspace binding is available for GlobSearch.");
            }
            return await GlobWorkspaceSearchAsync(
                workspace,
                path,
                pattern,
                offset,
                limit,
                caseSensitive,
                includeHidden,
                respectIgnoreFiles,
                kind,
                sortBy,
                sortDirection).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return FormatGlobSearchError(path ?? string.Empty, $"Unable to search files: {ex.Message}");
        }
        catch (IOException ex)
        {
            return FormatGlobSearchError(path ?? string.Empty, $"Unable to search files: {ex.Message}");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return FormatGlobSearchError(path ?? string.Empty, $"Unable to search files: {ex.Message}");
        }
    }

    private static async Task<string> GlobWorkspaceSearchAsync(
        RuntimeWorkspaceBinding workspace,
        string path,
        string pattern,
        int offset,
        int limit,
        bool caseSensitive,
        bool includeHidden,
        bool respectIgnoreFiles,
        GlobEntryKindFilter kind,
        GlobSortBy sortBy,
        SortDirection sortDirection)
    {
        EnvironmentPath root =
            CodingWorkspacePathAccess.Resolve(workspace, path);
        string displayPath =
            CodingWorkspacePathAccess.Display(workspace, root);
        EnvironmentFileInfo? rootInfo =
            await workspace.Files.GetInfoAsync(root)
                .ConfigureAwait(false);
        if (rootInfo is null)
        {
            return FormatGlobSearchError(
                displayPath,
                BuildMissingDirectoryMessage(displayPath));
        }
        if (rootInfo.Kind != EnvironmentEntryKind.Directory)
        {
            return FormatGlobSearchError(
                displayPath,
                "Path is a file. Use ReadFile instead.");
        }

        string effectivePattern =
            NormalizeModelFriendlyPattern(pattern);
        var matcher = new Matcher(
            caseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(effectivePattern);
        EnvironmentListResultSet listing =
            await workspace.Files.ListAsync(
                root,
                new EnvironmentListOptions
                {
                    Recursive = true,
                    GlobPattern = effectivePattern,
                    IncludeHidden = includeHidden,
                    RespectIgnoreFiles = respectIgnoreFiles,
                    MaxEntries = MaxGlobTraversalEntries,
                }).ConfigureAwait(false);
        var candidates = new List<GlobMatchInfo>();
        foreach (EnvironmentDirectoryEntry entry in listing.Entries)
        {
            string relative = EntryRelativePath(root, entry.Path);
            if (!includeHidden &&
                relative.Split('/').Any(part =>
                    part.StartsWith(
                        ".",
                        StringComparison.Ordinal)))
            {
                continue;
            }
            GlobEntryKind entryKind =
                entry.Kind == EnvironmentEntryKind.Directory
                    ? GlobEntryKind.Directory
                    : GlobEntryKind.File;
            if (kind == GlobEntryKindFilter.Files &&
                entryKind != GlobEntryKind.File ||
                kind == GlobEntryKindFilter.Directories &&
                entryKind != GlobEntryKind.Directory)
            {
                continue;
            }
            if (!matcher.Match(relative).HasMatches)
            {
                continue;
            }
            candidates.Add(new GlobMatchInfo
            {
                RelativePath = EnsureGlobDirectorySuffix(
                    relative,
                    entryKind),
                Kind = entryKind,
                Size = entry.Version.Size.Value,
                LastWriteTimeUtc =
                    entry.Version.ModifiedAt,
                IsSymlink =
                    entry.Kind == EnvironmentEntryKind.Symlink,
            });
        }

        IReadOnlyList<GlobMatchInfo> sorted =
            SortGlobMatches(
                candidates,
                sortBy,
                sortDirection);
        GlobMatchInfo[] page = sorted
            .Skip(offset - 1)
            .Take(limit)
            .ToArray();
        bool hasMore =
            offset - 1 + page.Length < sorted.Count;
        bool providerTruncated =
            listing.Status == EnvironmentListStatus.Truncated ||
            listing.Entries.Count >= MaxGlobTraversalEntries;
        return FormatGlobSearchResult(new GlobSearchResult
        {
            Path = displayPath,
            EffectivePath = displayPath,
            OriginalPattern = pattern,
            EffectivePattern = effectivePattern,
            Matches = page,
            Offset = offset,
            Limit = limit,
            CaseSensitive = caseSensitive,
            IncludeHidden = includeHidden,
            RespectIgnoreFiles = respectIgnoreFiles,
            Kind = kind,
            SortBy = sortBy,
            SortDirection = sortDirection,
            TotalMatches = sorted.Count.ToString(
                CultureInfo.InvariantCulture),
            IgnoredCount = listing.IgnoredCount,
            Truncated = providerTruncated || hasMore,
            TruncationReason = providerTruncated
                ? "provider_limit"
                : hasMore
                    ? "limit"
                    : null,
            NextOffset = hasMore
                ? offset + page.Length
                : null,
        });
    }

    private static string? ValidateGlobSearchArguments(
        string? pattern,
        string? path,
        int offset,
        int limit,
        GlobEntryKindFilter kind,
        GlobSortBy sortBy,
        SortDirection sortDirection)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Pattern is required.";
        if (string.IsNullOrWhiteSpace(path))
            return "Path is required.";
        if (offset < 1)
            return "Offset must be greater than or equal to 1.";
        if (limit < 1 || limit > MaxMatchLimit)
            return $"Limit must be between 1 and {MaxMatchLimit.ToString(CultureInfo.InvariantCulture)}.";
        if (!Enum.IsDefined(kind))
            return "Kind must be a valid GlobEntryKindFilter value.";
        if (!Enum.IsDefined(sortBy))
            return "SortBy must be a valid GlobSortBy value.";
        if (!Enum.IsDefined(sortDirection))
            return "SortDirection must be a valid SortDirection value.";

        return null;
    }

    private static string NormalizeModelFriendlyPattern(string pattern)
    {
        var normalized = NormalizePatternSeparators(pattern.Trim());
        if (IsTrailingDirectoryPattern(normalized))
            return normalized.TrimEnd('/', '\\') + "/**";

        if (!Path.IsPathFullyQualified(normalized) &&
            !ContainsGlobSpecialCharacter(normalized) &&
            !normalized.Contains('/', StringComparison.Ordinal))
        {
            return "**/" + normalized;
        }

        return normalized;
    }

    private static IReadOnlyList<GlobMatchInfo> SortGlobMatches(
        IReadOnlyList<GlobMatchInfo> matches,
        GlobSortBy sortBy,
        SortDirection sortDirection)
    {
        var now = DateTimeOffset.UtcNow;

        IOrderedEnumerable<GlobMatchInfo> ordered = sortBy switch
        {
            GlobSortBy.ModifiedTime => sortDirection == SortDirection.Descending
                ? matches.OrderByDescending(match => match.LastWriteTimeUtc)
                : matches.OrderBy(match => match.LastWriteTimeUtc),
            GlobSortBy.Recency => SortByRecency(matches, now, sortDirection),
            GlobSortBy.Size => sortDirection == SortDirection.Descending
                ? matches.OrderByDescending(match => match.Size ?? 0)
                : matches.OrderBy(match => match.Size ?? 0),
            GlobSortBy.Kind => sortDirection == SortDirection.Descending
                ? matches.OrderByDescending(match => GlobKindSortRank(match.Kind))
                : matches.OrderBy(match => GlobKindSortRank(match.Kind)),
            _ => sortDirection == SortDirection.Descending
                ? matches.OrderByDescending(match => match.RelativePath, GetPathComparer())
                : matches.OrderBy(match => match.RelativePath, GetPathComparer())
        };

        if (sortBy != GlobSortBy.Path && sortBy != GlobSortBy.Recency)
            ordered = ordered.ThenBy(match => match.RelativePath, GetPathComparer());

        return ordered.ToArray();
    }

    private static IOrderedEnumerable<GlobMatchInfo> SortByRecency(
        IReadOnlyList<GlobMatchInfo> matches,
        DateTimeOffset now,
        SortDirection sortDirection)
    {
        var recentCutoff = now - RecentMatchWindow;
        return sortDirection == SortDirection.Descending
            ? matches
                .OrderByDescending(match => match.LastWriteTimeUtc >= recentCutoff ? 0 : 1)
                .ThenBy(match => match.LastWriteTimeUtc >= recentCutoff ? match.LastWriteTimeUtc : DateTimeOffset.MaxValue)
                .ThenBy(match => match.RelativePath, GetPathComparer())
            : matches
                .OrderBy(match => match.LastWriteTimeUtc >= recentCutoff ? 0 : 1)
                .ThenByDescending(match => match.LastWriteTimeUtc >= recentCutoff ? match.LastWriteTimeUtc : DateTimeOffset.MinValue)
                .ThenBy(match => match.RelativePath, GetPathComparer());
    }

    private static int GlobKindSortRank(GlobEntryKind kind)
        => kind switch
        {
            GlobEntryKind.Directory => 0,
            GlobEntryKind.File => 1,
            _ => 2
        };

    private static bool IsTrailingDirectoryPattern(string pattern)
        => pattern.EndsWith("/", StringComparison.Ordinal) ||
           pattern.EndsWith("\\", StringComparison.Ordinal);

    private static bool ContainsGlobSpecialCharacter(string value)
        => IndexOfFirstGlobSpecialCharacter(value) >= 0;

    private static int IndexOfFirstGlobSpecialCharacter(string value)
    {
        var index = -1;
        foreach (var ch in new[] { '*', '?', '[', '{' })
        {
            var candidate = value.IndexOf(ch, StringComparison.Ordinal);
            if (candidate >= 0 && (index < 0 || candidate < index))
                index = candidate;
        }

        return index;
    }

    private static string EnsureGlobDirectorySuffix(string relativePath, GlobEntryKind kind)
        => kind == GlobEntryKind.Directory && !relativePath.EndsWith("/", StringComparison.Ordinal)
            ? relativePath + "/"
            : relativePath;

    private static string FormatGlobSearchResult(GlobSearchResult result)
    {
        var builder = new StringBuilder();
        using var writer = CreateCodingToolHarnessXmlWriter(builder);

        writer.WriteStartElement("glob");
        writer.WriteAttributeString("path", result.Path);
        writer.WriteAttributeString("effective_path", result.EffectivePath);
        writer.WriteAttributeString("pattern", result.EffectivePattern);
        writer.WriteAttributeString("original_pattern", result.OriginalPattern);
        writer.WriteAttributeString("offset", result.Offset.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("matches_read", result.Matches.Count.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("total_matches", result.TotalMatches);
        writer.WriteAttributeString("ignored_count", result.IgnoredCount.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("truncated", FormatBool(result.Truncated));
        if (!string.IsNullOrEmpty(result.TruncationReason))
            writer.WriteAttributeString("truncation_reason", result.TruncationReason);
        writer.WriteAttributeString("case_sensitive", FormatBool(result.CaseSensitive));
        writer.WriteAttributeString("include_hidden", FormatBool(result.IncludeHidden));
        writer.WriteAttributeString("respect_ignore_files", FormatBool(result.RespectIgnoreFiles));
        writer.WriteAttributeString("kind", FormatEnum(result.Kind));
        writer.WriteAttributeString("sort_by", FormatEnum(result.SortBy));
        writer.WriteAttributeString("sort_direction", FormatEnum(result.SortDirection));

        if (result.Matches.Count == 0)
        {
            writer.WriteStartElement("no_matches");
            writer.WriteEndElement();
        }
        else
        {
            foreach (var match in result.Matches)
                WriteGlobMatch(writer, match);
        }

        if (result.NextOffset.HasValue)
        {
            writer.WriteStartElement("next_glob");
            writer.WriteAttributeString("offset", result.NextOffset.Value.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("limit", result.Limit.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("reason", result.TruncationReason == "timeout" ? "partial_results_timeout" : "more_matches_available");
            writer.WriteEndElement();
        }

        if (result.Truncated)
        {
            writer.WriteStartElement("truncation_hint");
            writer.WriteString(result.TruncationReason == "timeout"
                ? "Traversal timed out. Use a more specific path or pattern."
                : "Use a more specific path or pattern.");
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        writer.Flush();
        return builder.ToString();
    }

    private static void WriteGlobMatch(XmlWriter writer, GlobMatchInfo match)
    {
        writer.WriteStartElement("match");
        writer.WriteAttributeString("kind", FormatEnum(match.Kind));
        writer.WriteAttributeString("path", match.RelativePath);
        writer.WriteEndElement();
    }

    private static string FormatGlobSearchError(string path, string message)
    {
        var builder = new StringBuilder();
        using var writer = CreateCodingToolHarnessXmlWriter(builder);

        writer.WriteStartElement("error");
        writer.WriteAttributeString("tool", "GlobSearch");
        if (!string.IsNullOrEmpty(path))
            writer.WriteAttributeString("path", path);
        writer.WriteString(message);
        writer.WriteEndElement();
        writer.Flush();
        return builder.ToString();
    }

}

namespace HPDOS.ToolHarnesses.Middleware
{
/// <summary>
/// Tunable filesystem traversal limits for GlobSearch.
/// </summary>
[AgentConfig(Section = "glob")]
public sealed partial record GlobSearchOptions
{
    /// <summary>
    /// Default production traversal limits.
    /// </summary>
    public static GlobSearchOptions Default { get; } = new();

    /// <summary>
    /// Maximum number of filesystem entries to collect before returning partial output.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int MaxTraversalEntries { get; init; } = 50_000;

    /// <summary>
    /// Maximum traversal duration in milliseconds before returning partial output.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int TraversalTimeoutMilliseconds { get; init; } = 10_000;
}

public sealed record ResolvedGlobSearch(
    string InputPath,
    string OriginalPattern,
    string FullPath,
    string EffectiveFullPath,
    string EffectivePattern,
    string? LiteralFullPath = null);

internal sealed record GlobSearchRequest
{
    public required GlobSearchOptions Options { get; init; }
    public required string FullPath { get; init; }

    public required string EffectiveFullPath { get; init; }

    public required string OriginalPattern { get; init; }

    public required string EffectivePattern { get; init; }

    public string? LiteralFullPath { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }

    public required bool CaseSensitive { get; init; }

    public required bool IncludeHidden { get; init; }

    public required bool RespectIgnoreFiles { get; init; }

    public required GlobEntryKindFilter Kind { get; init; }

    public required GlobSortBy SortBy { get; init; }

    public required SortDirection SortDirection { get; init; }
}

internal sealed record GlobMatchInfo
{
    public required string RelativePath { get; init; }

    public required GlobEntryKind Kind { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? LastWriteTimeUtc { get; init; }

    public bool IsSymlink { get; init; }
}

internal enum GlobEntryKind
{
    Directory,
    File,
    Other
}

internal sealed record GlobSearchResult
{
    public required string Path { get; init; }

    public required string EffectivePath { get; init; }

    public required string OriginalPattern { get; init; }

    public required string EffectivePattern { get; init; }

    public required IReadOnlyList<GlobMatchInfo> Matches { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }

    public required bool CaseSensitive { get; init; }

    public required bool IncludeHidden { get; init; }

    public required bool RespectIgnoreFiles { get; init; }

    public required GlobEntryKindFilter Kind { get; init; }

    public required GlobSortBy SortBy { get; init; }

    public required SortDirection SortDirection { get; init; }

    public required string TotalMatches { get; init; }

    public required int IgnoredCount { get; init; }

    public required bool Truncated { get; init; }

    public string? TruncationReason { get; init; }

    public int? NextOffset { get; init; }
}
}

public enum GlobEntryKindFilter
{
    Files,
    Directories,
    All
}

public enum GlobSortBy
{
    Path,
    ModifiedTime,
    Recency,
    Size,
    Kind
}
