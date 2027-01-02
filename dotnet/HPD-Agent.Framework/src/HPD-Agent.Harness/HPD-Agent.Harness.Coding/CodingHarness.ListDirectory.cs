using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using HPD.Agent;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;
using Microsoft.Extensions.AI;

public partial class CodingToolHarness
{
    private const int DefaultEntryLimit = 200;
    private const int MaxEntryLimit = 1000;
    private const int DefaultMaxDepth = 1;
    private const int MaxDepth = 25;
    private const int MaxRecursiveTraversalEntries = 20_000;

    /// <summary>
    /// Lists files and folders under a directory as a bounded XML fragment.
    /// </summary>
    [AIFunction(ReadOnly = true, Replay = ReplayPolicy.Idempotent)]
    [RequiresPermission]
    [Description("Lists files and folders under a directory. Use this to understand project structure before reading specific files. Directories end with '/'. Use typed parameters for common ls/find behavior: includeHidden for hidden entries, includeMetadata for size and timestamps, kind for files/directories, maxDepth for bounded recursive tree views, and sortBy/sortDirection for ordering. Prefer GlobSearch for filename patterns and Grep for content search.")]
    public async Task<string> ListDirectory(
        [Description("The directory path to list. Relative paths are resolved from the current working directory.")] string path,
        [Description("The 1-based entry number to start returning after filtering and sorting.")] int offset = 1,
        [Description("The maximum number of entries to return. Maximum: 1000.")] int limit = DefaultEntryLimit,
        [Description("Whether to recursively list descendants.")] bool recursive = false,
        [Description("The maximum directory depth to traverse when recursive is true.")] int? maxDepth = null,
        [Description("Whether to include hidden files and directories.")] bool includeHidden = false,
        [Description("Whether to respect ignore files such as .gitignore.")] bool respectIgnoreFiles = true,
        [Description("Filters entries by kind.")] DirectoryEntryKindFilter kind = DirectoryEntryKindFilter.All,
        [Description("Controls entry ordering.")] DirectorySortBy sortBy = DirectorySortBy.Name,
        [Description("Controls ascending or descending sort order.")] SortDirection sortDirection = SortDirection.Ascending,
        [Description("Whether to include size, last-write time, and symlink metadata.")] bool includeMetadata = false,
        FunctionExecutionContext context = null!)
    {
        try
        {
            var argumentError = ValidateListDirectoryArguments(path, offset, limit, recursive, maxDepth, kind, sortBy, sortDirection);
            if (argumentError != null)
                return FormatListDirectoryError(path ?? string.Empty, argumentError);

            if (!CodingWorkspacePathAccess.TryGet(context, out var workspace))
            {
                return FormatListDirectoryError(
                    path ?? string.Empty,
                    "No Environment workspace binding is available for ListDirectory.");
            }
            return await ListWorkspaceDirectoryAsync(
                workspace,
                path,
                offset,
                limit,
                recursive,
                maxDepth,
                includeHidden,
                respectIgnoreFiles,
                kind,
                sortBy,
                sortDirection,
                includeMetadata).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return FormatListDirectoryError(path ?? string.Empty, $"Unable to list directory: {ex.Message}");
        }
        catch (IOException ex)
        {
            return FormatListDirectoryError(path ?? string.Empty, $"Unable to list directory: {ex.Message}");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return FormatListDirectoryError(path ?? string.Empty, $"Unable to list directory: {ex.Message}");
        }
    }

    private static async Task<string> ListWorkspaceDirectoryAsync(
        RuntimeWorkspaceBinding workspace,
        string path,
        int offset,
        int limit,
        bool recursive,
        int? maxDepth,
        bool includeHidden,
        bool respectIgnoreFiles,
        DirectoryEntryKindFilter kind,
        DirectorySortBy sortBy,
        SortDirection sortDirection,
        bool includeMetadata)
    {
        EnvironmentPath logical =
            CodingWorkspacePathAccess.Resolve(workspace, path);
        string displayPath =
            CodingWorkspacePathAccess.Display(workspace, logical);
        EnvironmentFileInfo? info =
            await workspace.Files.GetInfoAsync(logical)
                .ConfigureAwait(false);
        if (info is null)
        {
            return FormatListDirectoryError(
                displayPath,
                BuildMissingDirectoryMessage(displayPath));
        }
        if (info.Kind != EnvironmentEntryKind.Directory)
        {
            return FormatListDirectoryError(
                displayPath,
                "Path is a file. Use ReadFile instead.");
        }

        int maxEntries = Math.Min(
            MaxRecursiveTraversalEntries,
            Math.Max(
                limit + offset,
                recursive ? MaxRecursiveTraversalEntries : limit));
        int effectiveDepth = recursive
            ? maxDepth ?? MaxDepth
            : DefaultMaxDepth;
        EnvironmentListResultSet listing =
            await workspace.Files.ListAsync(
                logical,
                new EnvironmentListOptions
                {
                    Recursive = recursive,
                    MaxDepth = effectiveDepth,
                    IncludeHidden = includeHidden,
                    RespectIgnoreFiles = respectIgnoreFiles,
                    MaxEntries = maxEntries,
                }).ConfigureAwait(false);
        IEnumerable<EnvironmentDirectoryEntry> filtered = listing.Entries
            .Where(entry =>
            {
                string relative = EntryRelativePath(
                    logical,
                    entry.Path);
                int depth = relative.Count(character =>
                    character == '/') + 1;
                return depth <= effectiveDepth;
            })
            .Where(entry =>
                includeHidden ||
                !EntryRelativePath(logical, entry.Path)
                    .Split('/')
                    .Any(part => part.StartsWith(
                        ".",
                        StringComparison.Ordinal)))
            .Where(entry => kind switch
            {
                DirectoryEntryKindFilter.Files =>
                    entry.Kind == EnvironmentEntryKind.File,
                DirectoryEntryKindFilter.Directories =>
                    entry.Kind == EnvironmentEntryKind.Directory,
                _ => true,
            });
        DirectoryEntryInfo[] entries = filtered
            .Select(entry =>
            {
                string relative =
                    EntryRelativePath(logical, entry.Path);
                DirectoryEntryKind entryKind =
                    entry.Kind == EnvironmentEntryKind.Directory
                        ? DirectoryEntryKind.Directory
                        : DirectoryEntryKind.File;
                return new DirectoryEntryInfo
                {
                    RelativePath = entryKind ==
                        DirectoryEntryKind.Directory &&
                        !relative.EndsWith(
                            "/",
                            StringComparison.Ordinal)
                            ? relative + "/"
                            : relative,
                    Kind = entryKind,
                    Size = includeMetadata
                        ? entry.Version.Size.Value
                        : null,
                    LastWriteTimeUtc = includeMetadata
                        ? entry.Version.ModifiedAt
                        : null,
                    IsSymlink =
                        entry.Kind == EnvironmentEntryKind.Symlink,
                };
            })
            .ToArray();
        DirectoryEntryInfo[] sorted =
            SortEntries(
                entries,
                sortBy,
                sortDirection).ToArray();
        DirectoryEntryInfo[] page = sorted
            .Skip(offset - 1)
            .Take(limit)
            .ToArray();
        bool hasMore =
            offset - 1 + page.Length < sorted.Length;
        bool sourceTruncated =
            listing.Status == EnvironmentListStatus.Truncated &&
            listing.Entries.Count >= maxEntries &&
            maxEntries < MaxRecursiveTraversalEntries ||
            listing.Entries.Count >= MaxRecursiveTraversalEntries ||
            listing.Status is EnvironmentListStatus.TimedOut or
                EnvironmentListStatus.Failed;
        var result = new ListDirectoryResult
        {
            Path = displayPath,
            Entries = page,
            Offset = offset,
            Limit = limit,
            Recursive = recursive,
            MaxDepth = effectiveDepth,
            IncludeHidden = includeHidden,
            RespectIgnoreFiles = respectIgnoreFiles,
            Kind = kind,
            SortBy = sortBy,
            SortDirection = sortDirection,
            IncludeMetadata = includeMetadata,
            TotalEntries = sorted.Length.ToString(
                CultureInfo.InvariantCulture),
            IgnoredCount = listing.IgnoredCount,
            Truncated = sourceTruncated || hasMore,
            TruncationReason = sourceTruncated
                ? "provider_limit"
                : hasMore
                    ? "limit"
                    : null,
            NextOffset = hasMore
                ? offset + page.Length
                : null,
        };
        return FormatDirectoryResult(result);
    }

    private static string EntryRelativePath(
        EnvironmentPath directory,
        EnvironmentPath entry)
    {
        if (directory.RelativePath.Length == 0)
        {
            return entry.RelativePath;
        }
        string prefix = directory.RelativePath.TrimEnd('/') + "/";
        return entry.RelativePath.StartsWith(
                prefix,
                StringComparison.Ordinal)
            ? entry.RelativePath[prefix.Length..]
            : entry.RelativePath;
    }

    private static string? ValidateListDirectoryArguments(
        string? path,
        int offset,
        int limit,
        bool recursive,
        int? maxDepth,
        DirectoryEntryKindFilter kind,
        DirectorySortBy sortBy,
        SortDirection sortDirection)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "Path is required.";
        if (offset < 1)
            return "Offset must be greater than or equal to 1.";
        if (limit < 1 || limit > MaxEntryLimit)
            return $"Limit must be between 1 and {MaxEntryLimit.ToString(CultureInfo.InvariantCulture)}.";
        if (maxDepth is < 0 or > MaxDepth)
            return $"MaxDepth must be between 0 and {MaxDepth.ToString(CultureInfo.InvariantCulture)}.";
        if (!recursive && maxDepth is not null and not DefaultMaxDepth)
            return "MaxDepth requires recursive mode.";
        if (!Enum.IsDefined(kind))
            return "Kind must be a valid DirectoryEntryKindFilter value.";
        if (!Enum.IsDefined(sortBy))
            return "SortBy must be a valid DirectorySortBy value.";
        if (!Enum.IsDefined(sortDirection))
            return "SortDirection must be a valid SortDirection value.";

        return null;
    }

    private static IReadOnlyList<DirectoryEntryInfo> SortEntries(
        IReadOnlyList<DirectoryEntryInfo> entries,
        DirectorySortBy sortBy,
        SortDirection sortDirection)
    {
        IOrderedEnumerable<DirectoryEntryInfo> ordered = sortBy switch
        {
            DirectorySortBy.ModifiedTime => sortDirection == SortDirection.Descending
                ? entries.OrderByDescending(entry => entry.LastWriteTimeUtc)
                : entries.OrderBy(entry => entry.LastWriteTimeUtc),
            DirectorySortBy.Size => sortDirection == SortDirection.Descending
                ? entries.OrderByDescending(entry => entry.Size ?? 0)
                : entries.OrderBy(entry => entry.Size ?? 0),
            DirectorySortBy.Kind => sortDirection == SortDirection.Descending
                ? entries.OrderByDescending(entry => KindSortRank(entry.Kind))
                : entries.OrderBy(entry => KindSortRank(entry.Kind)),
            _ => sortDirection == SortDirection.Descending
                ? entries.OrderByDescending(entry => entry.RelativePath, GetPathComparer())
                : entries.OrderBy(entry => entry.Kind == DirectoryEntryKind.Directory ? 0 : 1)
                    .ThenBy(entry => entry.RelativePath, GetPathComparer())
        };

        if (sortBy != DirectorySortBy.Name)
            ordered = ordered.ThenBy(entry => entry.RelativePath, GetPathComparer());

        return ordered.ToArray();
    }

    private static int KindSortRank(DirectoryEntryKind kind)
        => kind switch
        {
            DirectoryEntryKind.Directory => 0,
            DirectoryEntryKind.File => 1,
            _ => 2
        };

    private static string FormatDirectoryResult(ListDirectoryResult result)
    {
        var builder = new StringBuilder();
        using var writer = CreateCodingToolHarnessXmlWriter(builder);

        writer.WriteStartElement("directory");
        writer.WriteAttributeString("path", result.Path);
        writer.WriteAttributeString("recursive", FormatBool(result.Recursive));
        if (result.Recursive)
            writer.WriteAttributeString("max_depth", result.MaxDepth?.ToString(CultureInfo.InvariantCulture) ?? MaxDepth.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("offset", result.Offset.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("entries_read", result.Entries.Count.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("total_entries", result.TotalEntries);
        writer.WriteAttributeString("ignored_count", result.IgnoredCount.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("include_hidden", FormatBool(result.IncludeHidden));
        writer.WriteAttributeString("respect_ignore_files", FormatBool(result.RespectIgnoreFiles));
        writer.WriteAttributeString("kind", FormatEnum(result.Kind));
        writer.WriteAttributeString("sort_by", FormatEnum(result.SortBy));
        writer.WriteAttributeString("sort_direction", FormatEnum(result.SortDirection));
        writer.WriteAttributeString("include_metadata", FormatBool(result.IncludeMetadata));
        writer.WriteAttributeString("truncated", FormatBool(result.Truncated));
        if (!string.IsNullOrEmpty(result.TruncationReason))
            writer.WriteAttributeString("truncation_reason", result.TruncationReason);

        if (result.Entries.Count == 0 && result.TotalEntries == "0")
        {
            writer.WriteStartElement("empty_directory");
            writer.WriteEndElement();
        }
        else if (result.Entries.Count == 0)
        {
            writer.WriteStartElement("no_content");
            writer.WriteAttributeString("reason", "offset_beyond_end");
            writer.WriteEndElement();
        }
        else
        {
            foreach (var entry in result.Entries)
                WriteEntry(writer, entry, result.IncludeMetadata);
        }

        if (result.NextOffset.HasValue)
        {
            writer.WriteStartElement("next_list");
            writer.WriteAttributeString("offset", result.NextOffset.Value.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("limit", result.Limit.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("recursive", FormatBool(result.Recursive));
            if (result.Recursive)
                writer.WriteAttributeString("max_depth", result.MaxDepth?.ToString(CultureInfo.InvariantCulture) ?? MaxDepth.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("include_hidden", FormatBool(result.IncludeHidden));
            writer.WriteAttributeString("respect_ignore_files", FormatBool(result.RespectIgnoreFiles));
            writer.WriteAttributeString("kind", FormatEnum(result.Kind));
            writer.WriteAttributeString("sort_by", FormatEnum(result.SortBy));
            writer.WriteAttributeString("sort_direction", FormatEnum(result.SortDirection));
            writer.WriteAttributeString("include_metadata", FormatBool(result.IncludeMetadata));
            writer.WriteAttributeString("reason", result.TruncationReason == "timeout" ? "partial_results_timeout" : "more_entries_available");
            writer.WriteEndElement();
        }

        if (result.Recursive && result.Truncated)
        {
            writer.WriteStartElement("truncation_hint");
            writer.WriteString(result.TruncationReason == "timeout"
                ? "Traversal timed out. Prefer ListDirectory on a specific subdirectory or rerun with a smaller maxDepth."
                : "For large recursive listings, prefer ListDirectory on a specific subdirectory or rerun with a smaller maxDepth.");
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        writer.Flush();
        return builder.ToString();
    }

    private static void WriteEntry(XmlWriter writer, DirectoryEntryInfo entry, bool includeMetadata)
    {
        writer.WriteStartElement("entry");
        writer.WriteAttributeString("kind", FormatEnum(entry.Kind));
        writer.WriteAttributeString("path", entry.RelativePath);

        if (includeMetadata)
        {
            if (entry.Size.HasValue)
                writer.WriteAttributeString("size", entry.Size.Value.ToString(CultureInfo.InvariantCulture));
            if (entry.LastWriteTimeUtc.HasValue)
                writer.WriteAttributeString("last_write_time_utc", entry.LastWriteTimeUtc.Value.ToString("O", CultureInfo.InvariantCulture));
            if (entry.IsSymlink)
                writer.WriteAttributeString("symlink", "true");
        }

        writer.WriteEndElement();
    }

    private static string FormatListDirectoryError(string path, string message)
    {
        var builder = new StringBuilder();
        using var writer = CreateCodingToolHarnessXmlWriter(builder);

        writer.WriteStartElement("error");
        writer.WriteAttributeString("tool", "ListDirectory");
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
internal sealed record DirectoryListingRequest
{
    public required string FullPath { get; init; }
    public required int Offset { get; init; }
    public required int Limit { get; init; }
    public required bool Recursive { get; init; }
    public int? MaxDepth { get; init; }
    public required bool IncludeHidden { get; init; }
    public required bool RespectIgnoreFiles { get; init; }
    public required DirectoryEntryKindFilter Kind { get; init; }
    public required DirectorySortBy SortBy { get; init; }
    public required SortDirection SortDirection { get; init; }
    public required bool IncludeMetadata { get; init; }
}

internal sealed record DirectoryListingSourceResult
{
    public required string FullPath { get; init; }
    public required IReadOnlyList<DirectoryEntryInfo> Entries { get; init; }
    public required string TotalEntries { get; init; }
    public required int IgnoredCount { get; init; }
    public required bool Truncated { get; init; }
    public string? TruncationReason { get; init; }
}

public enum DirectoryEntryKind
{
    Directory,
    File,
    Other
}

public sealed record DirectoryEntryInfo
{
    public required string RelativePath { get; init; }

    public required DirectoryEntryKind Kind { get; init; }

    public long? Size { get; init; }

    public DateTimeOffset? LastWriteTimeUtc { get; init; }

    public bool IsSymlink { get; init; }
}

internal sealed record ListDirectoryResult
{
    public required string Path { get; init; }

    public required IReadOnlyList<DirectoryEntryInfo> Entries { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }

    public required bool Recursive { get; init; }

    public int? MaxDepth { get; init; }

    public required bool IncludeHidden { get; init; }

    public required bool RespectIgnoreFiles { get; init; }

    public required DirectoryEntryKindFilter Kind { get; init; }

    public required DirectorySortBy SortBy { get; init; }

    public required SortDirection SortDirection { get; init; }

    public required bool IncludeMetadata { get; init; }

    public required string TotalEntries { get; init; }

    public required int IgnoredCount { get; init; }

    public required bool Truncated { get; init; }

    public string? TruncationReason { get; init; }

    public int? NextOffset { get; init; }
}
}

public enum DirectoryEntryKindFilter
{
    All,
    Files,
    Directories
}

public enum DirectorySortBy
{
    Name,
    ModifiedTime,
    Size,
    Kind
}

public enum SortDirection
{
    Ascending,
    Descending
}
