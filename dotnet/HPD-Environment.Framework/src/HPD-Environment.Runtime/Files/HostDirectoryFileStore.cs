namespace HPD.Environment.Runtime.Files;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Environment.Contracts;
using Microsoft.Extensions.FileSystemGlobbing;

/// <summary>
/// Root-scoped file operations over a host workspace. Every logical path is
/// canonicalized below the configured root, symlinks are denied, and all
/// model-facing results retain logical paths.
/// </summary>
public sealed class HostDirectoryFileStore
    : IEnvironmentFileStore,
      IEnvironmentPathMapper,
      IAsyncDisposable
{
    private readonly EnvironmentFolderId _rootId;
    private readonly string _rootPath;
    private readonly AccessMode _access;
    private readonly EnvironmentPathSemantics _semantics;
    private readonly IRipgrepExecutor? _ripgrepExecutor;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private bool _disposed;

    public HostDirectoryFileStore(
        EnvironmentFolderId rootId,
        string rootPath,
        AccessMode access,
        EnvironmentPathSemantics semantics)
        : this(
            rootId,
            rootPath,
            access,
            semantics,
            ripgrepExecutor: null)
    {
    }

    internal HostDirectoryFileStore(
        EnvironmentFolderId rootId,
        string rootPath,
        AccessMode access,
        EnvironmentPathSemantics semantics,
        IRipgrepExecutor? ripgrepExecutor)
    {
        _rootId = rootId;
        _rootPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(rootPath));
        _access = access;
        _semantics = semantics;
        _ripgrepExecutor = ripgrepExecutor;
    }

    public ValueTask<EnvironmentFileInfo?> GetInfoAsync(
        EnvironmentPath path,
        CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = Resolve(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return ValueTask.FromResult<EnvironmentFileInfo?>(null);
        }

        return GetInfoCoreAsync(path, fullPath, cancellationToken);
    }

    public async ValueTask<EnvironmentTextSnapshot?> ReadTextAsync(
        EnvironmentPath path,
        EnvironmentTextReadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();
        if (options.StartLine < 1 ||
            options.MaxLines is <= 0 ||
            options.MaxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Text read bounds must be positive.");
        }
        string fullPath = Resolve(path);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        EnvironmentContentVersion version =
            await ComputeVersionAsync(fullPath, cancellationToken)
                .ConfigureAwait(false);
        if (version.Size.Value >
            Utf8TextLineReader.MaxSourceBytes)
        {
            throw new IOException(
                $"Text reads are limited to {Utf8TextLineReader.MaxSourceBytes.ToString(CultureInfo.InvariantCulture)} source bytes.");
        }
        byte[] source =
            await File.ReadAllBytesAsync(fullPath, cancellationToken)
                .ConfigureAwait(false);
        Utf8TextReadResult read =
            Utf8TextLineReader.Read(source, options);
        return new EnvironmentTextSnapshot
        {
            Path = path,
            Content = read.Content,
            Version = version,
            StartLine = read.StartLine,
            EndLine = read.EndLine,
            TotalLines = read.TotalLines,
            Truncated = read.Truncated,
            HasByteOrderMark = read.Marked,
        };
    }

    public async ValueTask<EnvironmentBinarySnapshot?> ReadBytesAsync(
        EnvironmentPath path,
        EnvironmentByteReadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();
        if (options.Offset < 0 || options.MaxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Binary read bounds must be positive.");
        }
        string fullPath = Resolve(path);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        EnvironmentContentVersion version =
            await ComputeVersionAsync(fullPath, cancellationToken)
                .ConfigureAwait(false);
        byte[] content;
        bool truncated;
        await using (FileStream stream = OpenRead(fullPath))
        {
            if (options.Offset > stream.Length)
            {
                content = [];
                truncated = false;
            }
            else
            {
                stream.Position = options.Offset;
                int count = (int)Math.Min(
                    options.MaxBytes,
                    stream.Length - options.Offset);
                content = new byte[count];
                int read = await stream.ReadAsync(
                    content,
                    cancellationToken).ConfigureAwait(false);
                if (read != content.Length)
                {
                    Array.Resize(ref content, read);
                }
                truncated = options.Offset + content.Length < stream.Length;
            }
        }

        return new EnvironmentBinarySnapshot
        {
            Path = path,
            Content = content,
            Version = version,
            Offset = options.Offset,
            Truncated = truncated,
        };
    }

    public ValueTask<EnvironmentMutationResult> WriteTextAsync(
        EnvironmentPath path,
        string content,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return WriteBytesAsync(
            path,
            Encoding.UTF8.GetBytes(content),
            condition,
            cancellationToken);
    }

    public async ValueTask<EnvironmentMutationResult> WriteBytesAsync(
        EnvironmentPath path,
        ReadOnlyMemory<byte> content,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        EnsureOpen();
        if (_access is AccessMode.ReadOnly)
        {
            return Denied(path, "The folder is read-only.");
        }

        string fullPath = Resolve(path);
        await _mutationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            EnvironmentMutationResult? conditionFailure =
                await ValidateWriteConditionAsync(
                    path,
                    condition,
                    cancellationToken).ConfigureAwait(false);
            if (conditionFailure is not null)
            {
                return conditionFailure;
            }

            string? directory = Path.GetDirectoryName(fullPath);
            if (directory is not null)
            {
                EnsureBeneathRoot(directory);
                Directory.CreateDirectory(directory);
            }

            if (condition.CreateOnly)
            {
                await using FileStream created = new(
                    fullPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    useAsync: true);
                await created.WriteAsync(content, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (!OperatingSystem.IsWindows() && System.Environment.IsPrivilegedProcess && File.Exists(fullPath))
            {
                // A new file would be root's, and whose file it is could no longer read it when it is private. So root writes into the old one.
                await using FileStream existing = new(fullPath, FileMode.Truncate, FileAccess.Write, FileShare.Read, bufferSize: 64 * 1024, useAsync: true);
                await existing.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                string temporaryPath =
                    fullPath + $".hpd-{Guid.NewGuid():N}.tmp";
                try
                {
                    // The new file takes the old one's rights: a script can still be started, and what was private never is open to others.
                    UnixFileMode? rights = !OperatingSystem.IsWindows() && File.Exists(fullPath)
                        ? File.GetUnixFileMode(fullPath) & OrdinaryRights
                        : null;
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
                    if (!OperatingSystem.IsWindows() && rights is not null)
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    await using (var created = new FileStream(temporaryPath, options))
                        await created.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                    if (!OperatingSystem.IsWindows() && rights is { } kept)
                        File.SetUnixFileMode(temporaryPath, kept);
                    File.Move(temporaryPath, fullPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
            }

            EnvironmentContentVersion version =
                await ComputeVersionAsync(fullPath, cancellationToken)
                    .ConfigureAwait(false);
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Succeeded,
                Path = path,
                Version = version,
            };
        }
        catch (UnauthorizedAccessException exception)
        {
            return Denied(path, exception.Message);
        }
        catch (IOException exception)
        {
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Failed,
                Path = path,
                Message = exception.Message,
            };
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async ValueTask<EnvironmentMutationResult> DeleteAsync(
        EnvironmentPath path,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        EnsureOpen();
        if (_access is AccessMode.ReadOnly)
        {
            return Denied(path, "The folder is read-only.");
        }

        string fullPath = Resolve(path);
        if (string.Equals(fullPath, _rootPath, PathComparison))
        {
            return Denied(path, "The folder cannot be deleted.");
        }

        await _mutationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            EnvironmentMutationResult? conditionFailure =
                await ValidateWriteConditionAsync(
                    path,
                    condition,
                    cancellationToken).ConfigureAwait(false);
            if (conditionFailure is not null)
            {
                return conditionFailure;
            }

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            else if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: false);
            }
            else
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.NotFound,
                    Path = path,
                };
            }
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Succeeded,
                Path = path,
            };
        }
        catch (UnauthorizedAccessException exception)
        {
            return Denied(path, exception.Message);
        }
        catch (IOException exception)
        {
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Failed,
                Path = path,
                Message = exception.Message,
            };
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public ValueTask CreateDirectoryAsync(
        EnvironmentPath path,
        CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        if (_access is AccessMode.ReadOnly)
        {
            throw new UnauthorizedAccessException(
                "The folder is read-only.");
        }
        string fullPath = Resolve(path);
        Directory.CreateDirectory(fullPath);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<EnvironmentListResultSet>
        ListAsync(
            EnvironmentPath directory,
            EnvironmentListOptions options,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();
        if (options.MaxEntries <= 0 ||
            options.MaxDepth is <= 0 ||
            options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Listing bounds must be positive.");
        }
        string fullDirectory = Resolve(directory);
        if (!Directory.Exists(fullDirectory))
        {
            return new EnvironmentListResultSet();
        }

        var entries = new List<EnvironmentDirectoryEntry>(
            Math.Min(options.MaxEntries, 256));
        int ignoredCount = 0;
        EnvironmentListStatus status = EnvironmentListStatus.Completed;
        string? message = null;
        using var timeout = new CancellationTokenSource(options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((fullDirectory, 0));
        try
        {
            while (pending.Count > 0)
            {
                linked.Token.ThrowIfCancellationRequested();
                (string current, int depth) = pending.Pop();
                foreach (string fullPath in Directory.EnumerateFileSystemEntries(
                             current))
                {
                    linked.Token.ThrowIfCancellationRequested();
                    FileAttributes attributes = File.GetAttributes(fullPath);
                    bool isDirectory =
                        (attributes & FileAttributes.Directory) != 0;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink '{fullPath}' is denied by policy.");
                    }

                    string relative = RelativeFromRoot(fullPath);
                    string relativeToDirectory = Path.GetRelativePath(
                            fullDirectory,
                            fullPath)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    if (!options.IncludeHidden &&
                        IsHiddenRelativePath(relativeToDirectory))
                    {
                        ignoredCount++;
                        continue;
                    }
                    if (options.RespectIgnoreFiles &&
                        IsIgnored(fullPath, isDirectory))
                    {
                        ignoredCount++;
                        continue;
                    }
                    if (options.MaxDepth is { } maxDepth &&
                        depth + 1 > maxDepth)
                    {
                        ignoredCount++;
                        continue;
                    }
                    if (isDirectory &&
                        options.Recursive &&
                        (options.MaxDepth is null ||
                         depth + 1 < options.MaxDepth))
                    {
                        pending.Push((fullPath, depth + 1));
                    }
                    if (options.GlobPattern is { Length: > 0 } pattern &&
                        !MatchesGlob(relativeToDirectory, pattern))
                    {
                        continue;
                    }
                    if (entries.Count >= options.MaxEntries)
                    {
                        status = EnvironmentListStatus.Truncated;
                        message = "entry_limit";
                        break;
                    }

                    EnvironmentPath logical = Logical(relative);
                    EnvironmentFileInfo info = await GetInfoCoreAsync(
                            logical,
                            fullPath,
                            linked.Token)
                        .ConfigureAwait(false) ??
                        throw new IOException(
                            $"Entry '{logical}' disappeared during listing.");
                    entries.Add(new EnvironmentDirectoryEntry
                    {
                        Path = info.Path,
                        Kind = info.Kind,
                        Version = info.Version,
                    });
                }
                if (status == EnvironmentListStatus.Truncated)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            status = EnvironmentListStatus.TimedOut;
            message = "timeout";
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            status = EnvironmentListStatus.Cancelled;
            message = "cancelled";
        }
        catch (Exception exception) when (
            entries.Count > 0 &&
            exception is IOException or
                UnauthorizedAccessException or
                RegexMatchTimeoutException)
        {
            status = EnvironmentListStatus.Failed;
            message = exception.Message;
        }

        return new EnvironmentListResultSet
        {
            Entries = entries,
            Status = status,
            IgnoredCount = ignoredCount,
            Message = message,
        };
    }

    public async ValueTask<EnvironmentSearchResultSet>
        SearchTextAsync(
            EnvironmentSearchRequest request,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureOpen();
        if (request.Query.Length == 0 ||
            request.MaxResults <= 0 ||
            request.BeforeContext < 0 ||
            request.AfterContext < 0 ||
            request.MaxMatchesPerFile is <= 0 ||
            request.MaxDepth is <= 0 ||
            request.MaxColumns is <= 0 ||
            request.MaxFileSizeBytes is <= 0 ||
            request.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Search query and bounds must be valid.");
        }
        string searchRoot = Resolve(request.Root);
        if (!Directory.Exists(searchRoot) && !File.Exists(searchRoot))
        {
            return new EnvironmentSearchResultSet
            {
                Status = EnvironmentSearchStatus.NoMatches,
            };
        }

        EnvironmentSearchResultSet? accelerated =
            await TrySearchWithRipgrepAsync(
                request,
                searchRoot,
                cancellationToken).ConfigureAwait(false);
        if (accelerated is not null)
        {
            return accelerated;
        }
        return await SearchTextNativeAsync(
            request,
            searchRoot,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<EnvironmentSearchResultSet?>
        TrySearchWithRipgrepAsync(
            EnvironmentSearchRequest request,
            string searchRoot,
            CancellationToken cancellationToken)
    {
        // One file is as quickly read here.
        if (_ripgrepExecutor is null || !Directory.Exists(searchRoot))
        {
            return null;
        }
        EnvironmentSearchResultSet? result =
            await _ripgrepExecutor.ExecuteAsync(
                    _rootId,
                    request,
                    cancellationToken)
                .ConfigureAwait(false);
        return result is
            {
                Status: EnvironmentSearchStatus.Failed,
                Results.Count: 0,
            }
            ? null
            : result;
    }

    private async ValueTask<EnvironmentSearchResultSet>
        SearchTextNativeAsync(
            EnvironmentSearchRequest request,
            string searchRoot,
            CancellationToken cancellationToken)
    {
        Regex expression = CreateSearchRegex(request);
        using var timeout =
            new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var results = new List<EnvironmentSearchResult>();
        var matchingFiles = new HashSet<EnvironmentPath>();
        var counts = new Dictionary<EnvironmentPath, long>();
        int ignored = 0;
        EnvironmentSearchStatus status = EnvironmentSearchStatus.Completed;
        string? message = null;
        try
        {
            WorkspaceSearchEnumeration enumeration =
                EnumerateSearchFiles(
                    searchRoot,
                    request,
                    linked.Token);
            ignored = enumeration.IgnoredCount;
            foreach (string fullPath in enumeration.Files)
            {
                linked.Token.ThrowIfCancellationRequested();
                string relativeToRoot = RelativeFromRoot(fullPath);
                EnvironmentPath logical = Logical(relativeToRoot);
                string content = await File.ReadAllTextAsync(
                        fullPath,
                        linked.Token)
                    .ConfigureAwait(false);
                string[] lines = SplitLinesForSearch(content);
                int matchesInFile = 0;
                var matchedLines = new HashSet<long>();
                for (int offset = 0; offset <= content.Length;)
                {
                    Match match = expression.Match(content, offset);
                    if (!match.Success)
                    {
                        break;
                    }
                    long line = CountLinesBefore(content, match.Index);
                    if ((!request.Multiline && !matchedLines.Add(line)) ||
                        request.MaxMatchesPerFile is { } perFile &&
                        matchesInFile >= perFile)
                    {
                        offset = NextSearchOffset(match);
                        continue;
                    }
                    int outputCount = request.OutputMode switch
                    {
                        EnvironmentSearchOutputMode.Matches =>
                            results.Count,
                        EnvironmentSearchOutputMode.FilesWithMatches =>
                            matchingFiles.Count,
                        _ => counts.Count,
                    };
                    bool alreadyMatched =
                        request.OutputMode ==
                            EnvironmentSearchOutputMode.FilesWithMatches &&
                        matchingFiles.Contains(logical);
                    if (!alreadyMatched &&
                        outputCount >= request.MaxResults)
                    {
                        status = EnvironmentSearchStatus.Truncated;
                        message = "result_limit";
                        break;
                    }

                    if (request.OutputMode ==
                        EnvironmentSearchOutputMode.FilesWithMatches)
                    {
                        matchingFiles.Add(logical);
                        matchesInFile++;
                        offset = NextSearchOffset(match);
                        continue;
                    }
                    if (request.OutputMode ==
                        EnvironmentSearchOutputMode.Count)
                    {
                        counts[logical] =
                            counts.GetValueOrDefault(logical) + 1;
                        matchesInFile++;
                        offset = NextSearchOffset(match);
                        continue;
                    }

                    int lineStart = match.Index;
                    while (lineStart > 0 &&
                           content[lineStart - 1] != '\n')
                    {
                        lineStart--;
                    }
                    long lineIndex = checked((int)line - 1);
                    int column = match.Index - lineStart + 1;
                    string lineText = request.Multiline
                        ? match.Value
                        : lineIndex >= 0 && lineIndex < lines.Length
                            ? lines[lineIndex]
                            : string.Empty;
                    if (request.MaxColumns is { } maxColumns &&
                        lineText.Length > maxColumns)
                    {
                        offset = NextSearchOffset(match);
                        continue;
                    }
                    var result = new EnvironmentSearchResult
                    {
                        Path = logical,
                        Line = line,
                        Column = column,
                        LineText = lineText,
                    };
                    if (request.BeforeContext > 0 ||
                        request.AfterContext > 0)
                    {
                        result = result with
                        {
                            ContextLines = CreateContextLines(
                                lines,
                                line,
                                request.BeforeContext,
                                request.AfterContext),
                        };
                    }
                    results.Add(result);
                    matchesInFile++;
                    offset = NextSearchOffset(match);
                }
                if (status == EnvironmentSearchStatus.Truncated)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            status = EnvironmentSearchStatus.TimedOut;
            message = "timeout";
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            status = EnvironmentSearchStatus.Cancelled;
            message = "cancelled";
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                RegexMatchTimeoutException or
                DecoderFallbackException)
        {
            status = EnvironmentSearchStatus.Failed;
            message = exception.Message;
        }

        if (status == EnvironmentSearchStatus.Completed &&
            results.Count == 0 &&
            matchingFiles.Count == 0 &&
            counts.Count == 0)
        {
            status = EnvironmentSearchStatus.NoMatches;
        }
        return new EnvironmentSearchResultSet
        {
            Results = results,
            Files = matchingFiles
                .OrderBy(
                    path => path.RelativePath,
                    StringComparer.Ordinal)
                .ToArray(),
            Counts = counts
                .OrderBy(
                    pair => pair.Key.RelativePath,
                    StringComparer.Ordinal)
                .Select(pair => new EnvironmentSearchCount
                {
                    Path = pair.Key,
                    Count = pair.Value,
                })
                .ToArray(),
            Status = status,
            IgnoredFileCount = ignored,
            Message = message,
        };
    }

    private WorkspaceSearchEnumeration EnumerateSearchFiles(
        string root,
        EnvironmentSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (File.Exists(root))
        {
            return new WorkspaceSearchEnumeration(
                MatchesSearchPath(root, root, request)
                    ? [root]
                    : [],
                0);
        }

        var files = new List<string>();
        int ignoredCount = 0;
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string directory, int depth) = pending.Pop();
            foreach (string fullPath in Directory.EnumerateFileSystemEntries(
                         directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink '{fullPath}' is denied by policy.");
                }
                bool isDirectory =
                    (attributes & FileAttributes.Directory) != 0;
                string relativeToSearch = Path.GetRelativePath(
                        root,
                        fullPath)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (!request.IncludeHidden &&
                    IsHiddenRelativePath(relativeToSearch) ||
                    request.RespectIgnoreFiles &&
                    IsIgnored(fullPath, isDirectory))
                {
                    ignoredCount++;
                    continue;
                }
                if (request.MaxDepth is { } maxDepth &&
                    depth + 1 > maxDepth)
                {
                    ignoredCount++;
                    continue;
                }
                if (isDirectory)
                {
                    pending.Push((fullPath, depth + 1));
                    continue;
                }
                if (!MatchesSearchPath(
                        root,
                        fullPath,
                        request) ||
                    request.MaxFileSizeBytes is { } maxFileSize &&
                    new FileInfo(fullPath).Length > maxFileSize)
                {
                    ignoredCount++;
                    continue;
                }
                files.Add(fullPath);
            }
        }
        return new WorkspaceSearchEnumeration(files, ignoredCount);
    }

    private static bool MatchesSearchPath(
        string searchRoot,
        string fullPath,
        EnvironmentSearchRequest request)
    {
        string relative = Directory.Exists(searchRoot)
            ? Path.GetRelativePath(searchRoot, fullPath)
                .Replace(Path.DirectorySeparatorChar, '/')
            : Path.GetFileName(fullPath);
        if (request.GlobPattern is { Length: > 0 } glob &&
            !MatchesGlob(relative, glob))
        {
            return false;
        }
        if (request.IncludeGlobs.Count > 0 &&
            !request.IncludeGlobs.Any(glob => MatchesGlob(relative, glob)))
        {
            return false;
        }
        return !request.ExcludeGlobs.Any(glob =>
            MatchesGlob(relative, glob));
    }

    private Regex CreateSearchRegex(EnvironmentSearchRequest request)
    {
        string pattern = request.FixedStrings
            ? Regex.Escape(request.Query)
            : request.Query;
        if (request.WordRegexp)
        {
            pattern = $@"\b(?:{pattern})\b";
        }
        RegexOptions options = RegexOptions.CultureInvariant;
        bool insensitive = request.CaseMode switch
        {
            EnvironmentSearchCaseMode.Insensitive => true,
            EnvironmentSearchCaseMode.Sensitive => false,
            EnvironmentSearchCaseMode.Smart =>
                !request.Query.Any(char.IsUpper),
            _ => throw new ArgumentOutOfRangeException(
                nameof(request.CaseMode)),
        };
        if (insensitive)
        {
            options |= RegexOptions.IgnoreCase;
        }
        if (request.Multiline)
        {
            options |= RegexOptions.Singleline;
        }
        return new Regex(
            pattern,
            options,
            TimeSpan.FromMilliseconds(
                Math.Max(
                    1,
                    Math.Min(
                        request.Timeout.TotalMilliseconds,
                        int.MaxValue))));
    }

    private static int NextSearchOffset(Match match) =>
        match.Index + Math.Max(match.Length, 1);

    private static string[] SplitLinesForSearch(string content) =>
        content.Length == 0
            ? []
            : content.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n');

    private static long CountLinesBefore(string content, int index)
    {
        long line = 1;
        for (int position = 0; position < index; position++)
        {
            if (content[position] == '\n')
            {
                line++;
            }
        }
        return line;
    }

    private static IReadOnlyList<EnvironmentSearchContextLine>
        CreateContextLines(
            IReadOnlyList<string> lines,
            long matchLine,
            int before,
            int after)
    {
        long first = Math.Max(1, matchLine - before);
        long last = Math.Min(lines.Count, matchLine + after);
        var context = new List<EnvironmentSearchContextLine>();
        for (long line = first; line <= last; line++)
        {
            if (line == matchLine)
            {
                continue;
            }
            context.Add(new EnvironmentSearchContextLine
            {
                Line = line,
                Text = lines[checked((int)line - 1)],
            });
        }
        return context;
    }

    private static bool IsHiddenRelativePath(string relativePath) =>
        relativePath.Split('/').Any(part =>
            part.StartsWith(".", StringComparison.Ordinal));

    private bool IsIgnored(string fullPath, bool isDirectory)
    {
        string relative = RelativeFromRoot(fullPath);
        var directories = new List<string>();
        string? current = Path.GetDirectoryName(fullPath);
        while (current is not null && IsBeneathRoot(current))
        {
            directories.Add(current);
            if (string.Equals(
                    current,
                    _rootPath,
                    PathComparison))
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }
        directories.Reverse();
        bool ignored = false;
        foreach (string directory in directories)
        {
            foreach (string ignoreFile in new[]
                     {
                         ".gitignore",
                         ".ignore",
                         ".rgignore",
                     })
            {
                string ignorePath = Path.Combine(directory, ignoreFile);
                if (!File.Exists(ignorePath))
                {
                    continue;
                }
                string baseRelative = Path.GetRelativePath(
                        _rootPath,
                        directory)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (baseRelative == ".")
                {
                    baseRelative = string.Empty;
                }
                foreach (string rawLine in File.ReadLines(ignorePath))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 ||
                        line.StartsWith('#'))
                    {
                        continue;
                    }
                    bool negated = line.StartsWith('!');
                    if (negated)
                    {
                        line = line[1..];
                    }
                    bool directoryOnly = line.EndsWith('/');
                    if (directoryOnly)
                    {
                        line = line.TrimEnd('/');
                    }
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    string candidate = baseRelative.Length == 0
                        ? relative
                        : relative.StartsWith(
                                baseRelative + "/",
                                StringComparison.Ordinal)
                            ? relative[(baseRelative.Length + 1)..]
                            : relative;
                    string pattern = line.TrimStart('/');
                    bool matches = MatchesGlob(candidate, pattern);
                    if (!matches &&
                        !line.Contains('/', StringComparison.Ordinal))
                    {
                        string[] segments = candidate.Split('/');
                        matches = (directoryOnly
                                ? segments.Take(
                                    Math.Max(0, segments.Length - 1))
                                : segments)
                            .Any(segment =>
                                MatchesGlob(segment, pattern));
                    }
                    bool matchesDirectoryAncestor =
                        directoryOnly && !isDirectory &&
                        candidate.Split('/')
                            .Take(Math.Max(
                                0,
                                candidate.Split('/').Length - 1))
                            .Any(segment =>
                                MatchesGlob(segment, pattern));
                    if (matches &&
                        (!directoryOnly ||
                         isDirectory ||
                         matchesDirectoryAncestor))
                    {
                        ignored = !negated;
                    }
                }
            }
        }
        foreach (string ignorePath in GlobalIgnorePaths())
        {
            if (!File.Exists(ignorePath))
            {
                continue;
            }
            foreach (string rawLine in File.ReadLines(ignorePath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }
                bool negated = line.StartsWith('!');
                if (negated)
                {
                    line = line[1..];
                }
                bool directoryOnly = line.EndsWith('/');
                if (directoryOnly)
                {
                    line = line.TrimEnd('/');
                }
                if (line.Length == 0)
                {
                    continue;
                }
                string pattern = line.TrimStart('/');
                string candidate = relative;
                bool matches = MatchesGlob(candidate, pattern);
                if (!matches &&
                    !line.Contains('/', StringComparison.Ordinal))
                {
                    matches = candidate.Split('/')
                        .Any(segment =>
                            MatchesGlob(segment, pattern));
                }
                string[] segments = candidate.Split('/');
                bool matchesDirectoryAncestor =
                    directoryOnly && !isDirectory &&
                    segments
                        .Take(Math.Max(0, segments.Length - 1))
                        .Any(segment =>
                            MatchesGlob(segment, pattern));
                if (matches &&
                    (!directoryOnly ||
                     isDirectory ||
                     matchesDirectoryAncestor))
                {
                    ignored = !negated;
                }
            }
        }
        return ignored;
    }

    private static IEnumerable<string> GlobalIgnorePaths()
    {
        string? configured =
            System.Environment.GetEnvironmentVariable(
                "GIT_GLOBAL_EXCLUDES");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return configured;
        }
        string? xdg = System.Environment.GetEnvironmentVariable(
            "XDG_CONFIG_HOME");
        string? home = System.Environment.GetEnvironmentVariable(
            "HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            yield return Path.Combine(xdg, "git", "ignore");
        }
        else if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(
                home,
                ".config",
                "git",
                "ignore");
        }
        if (!string.IsNullOrWhiteSpace(home))
        {
            yield return Path.Combine(
                home,
                ".gitignore_global");
        }
    }

    // Without those that run a program as its owner.
    private const UnixFileMode OrdinaryRights = (UnixFileMode)0b111_111_111;

    private sealed record WorkspaceSearchEnumeration(
        IReadOnlyList<string> Files,
        int IgnoredCount);

    public EnvironmentExecutionPath ToExecutionPath(EnvironmentPath path)
    {
        EnsureOpen();
        return new EnvironmentExecutionPath(Resolve(path));
    }

    public EnvironmentPath? TryFromExecutionPath(
        EnvironmentExecutionPath path)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(path.Value))
        {
            return null;
        }
        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(path.Value));
        }
        catch (Exception exception)
            when (exception is ArgumentException or
                NotSupportedException or
                PathTooLongException)
        {
            return null;
        }
        if (!IsBeneathRoot(fullPath))
        {
            return null;
        }
        return Logical(RelativeFromRoot(fullPath));
    }

    public Uri ToExecutionFileUri(EnvironmentPath path)
    {
        string executionPath = ToExecutionPath(path).Value;
        return new UriBuilder
        {
            Scheme = Uri.UriSchemeFile,
            Host = string.Empty,
            Path = executionPath,
        }.Uri;
    }

    public EnvironmentPath? TryFromExecutionFileUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureOpen();
        if (!uri.IsAbsoluteUri ||
            !string.Equals(
                uri.Scheme,
                Uri.UriSchemeFile,
                StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Length > 0)
        {
            return null;
        }
        return TryFromExecutionPath(
            new EnvironmentExecutionPath(
                Uri.UnescapeDataString(uri.AbsolutePath)));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;
        _mutationGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async ValueTask<EnvironmentFileInfo?> GetInfoCoreAsync(
        EnvironmentPath logicalPath,
        string fullPath,
        CancellationToken cancellationToken)
    {
        FileAttributes attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException(
                $"Symlink '{logicalPath}' is denied by policy.");
        }
        if ((attributes & FileAttributes.Directory) != 0)
        {
            return new EnvironmentFileInfo
            {
                Path = logicalPath,
                Kind = EnvironmentEntryKind.Directory,
                Version = new EnvironmentContentVersion(
                    BackendRevision: null,
                    ContentDigest: null,
                    ModifiedAt: Directory.GetLastWriteTimeUtc(fullPath),
                    Size: default),
            };
        }
        return new EnvironmentFileInfo
        {
            Path = logicalPath,
            Kind = EnvironmentEntryKind.File,
            Version = await ComputeVersionAsync(
                    fullPath,
                    cancellationToken)
                .ConfigureAwait(false),
        };
    }

    private async ValueTask<EnvironmentContentVersion> ComputeVersionAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = OpenRead(fullPath);
        byte[] hash = await SHA256.HashDataAsync(
            stream,
            cancellationToken).ConfigureAwait(false);
        return new EnvironmentContentVersion(
            BackendRevision: null,
            ContentDigest: new Digest(
                "sha256",
                Convert.ToHexString(hash).ToLowerInvariant()),
            ModifiedAt: File.GetLastWriteTimeUtc(fullPath),
            Size: new ByteSize(stream.Length));
    }

    private async ValueTask<EnvironmentMutationResult?>
        ValidateWriteConditionAsync(
            EnvironmentPath logicalPath,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken)
    {
        EnvironmentFileInfo? observed = await GetInfoAsync(
            logicalPath,
            cancellationToken).ConfigureAwait(false);
        if (condition.CreateOnly && observed is not null)
        {
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.AlreadyExists,
                Path = logicalPath,
                ObservedVersion = observed.Version,
                Message = "Create-only mutation target already exists.",
            };
        }
        if (condition.ExpectedVersion is { } expected)
        {
            if (observed is null)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.NotFound,
                    Path = logicalPath,
                    Message = "Expected mutation target does not exist.",
                };
            }
            if (!VersionsMatch(expected, observed.Version))
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.Stale,
                    Path = logicalPath,
                    ObservedVersion = observed.Version,
                    Message =
                        "The content changed after the supplied version was observed.",
                };
            }
        }
        if (observed is null && !condition.AllowCreate)
        {
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.NotFound,
                Path = logicalPath,
                Message = "Mutation target does not exist and creation is disabled.",
            };
        }
        return null;
    }

    private static bool VersionsMatch(
        EnvironmentContentVersion expected,
        EnvironmentContentVersion observed)
    {
        if (expected.ContentDigest is { } expectedDigest)
        {
            return observed.ContentDigest is { } observedDigest &&
                string.Equals(
                    expectedDigest.Algorithm,
                    observedDigest.Algorithm,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    expectedDigest.Value,
                    observedDigest.Value,
                    StringComparison.OrdinalIgnoreCase);
        }
        if (expected.BackendRevision is { } expectedRevision)
        {
            return observed.BackendRevision == expectedRevision;
        }
        return false;
    }

    private IEnumerable<string> EnumerateEntries(
        string root,
        bool recursive,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            foreach (string path in Directory.EnumerateFileSystemEntries(
                         directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(
                        $"Symlink '{path}' is denied by policy.");
                }
                yield return path;
                if (recursive &&
                    (attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                }
            }
        }
    }

    private IEnumerable<string> EnumerateFiles(
        string root,
        CancellationToken cancellationToken)
    {
        if (File.Exists(root))
        {
            yield return root;
            yield break;
        }
        foreach (string path in EnumerateEntries(
                     root,
                     recursive: true,
                     cancellationToken))
        {
            if (File.Exists(path))
            {
                yield return path;
            }
        }
    }

    private string Resolve(EnvironmentPath path)
    {
        EnsureOpen();
        if (!path.RootId.Equals(_rootId))
        {
            throw new UnauthorizedAccessException(
                $"Folder '{path.RootId.Value}' is not available in this store.");
        }
        string relative = NormalizeRelative(path.RelativePath);
        string fullPath = relative.Length == 0
            ? _rootPath
            : Path.GetFullPath(
                Path.Combine(
                    _rootPath,
                    relative.Replace(
                        '/',
                        Path.DirectorySeparatorChar)));
        EnsureBeneathRoot(fullPath);
        RejectSymlinkComponents(fullPath);
        return fullPath;
    }

    private void RejectSymlinkComponents(string fullPath)
    {
        string relative = Path.GetRelativePath(_rootPath, fullPath);
        string current = _rootPath;
        if (relative == ".")
        {
            return;
        }
        foreach (string segment in relative.Split(
                     Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current)
                    ? new FileInfo(current)
                    : null;
            if (info is not null &&
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Symlink '{info.FullName}' is denied by policy.");
            }
        }
    }

    private static string NormalizeRelative(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (relativePath.IndexOf('\0') >= 0 ||
            Path.IsPathRooted(relativePath) ||
            relativePath.Contains('\\', StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                "Paths must be relative POSIX paths.");
        }
        var segments = new List<string>();
        foreach (string segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(
                    "Path traversal is denied.");
            }
            segments.Add(segment);
        }
        return string.Join('/', segments);
    }

    private void EnsureBeneathRoot(string fullPath)
    {
        if (!IsBeneathRoot(fullPath))
        {
            throw new UnauthorizedAccessException(
                $"Path '{fullPath}' escapes '{_rootPath}'.");
        }
    }

    private bool IsBeneathRoot(string fullPath)
    {
        string normalized = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(fullPath));
        return string.Equals(
                normalized,
                _rootPath,
                PathComparison) ||
            normalized.StartsWith(
                _rootPath + Path.DirectorySeparatorChar,
                PathComparison);
    }

    private string RelativeFromRoot(string fullPath) =>
        Path.GetRelativePath(_rootPath, fullPath)
            .Replace(Path.DirectorySeparatorChar, '/');

    private EnvironmentPath Logical(string relativePath) =>
        new(_rootId, relativePath);

    private StringComparison PathComparison =>
        _semantics.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

    private static bool MatchesGlob(string path, string pattern)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude(
            pattern.TrimStart('/').Replace('\\', '/'));
        return matcher.Match(path).HasMatches;
    }

    private static int FindColumn(
        string line,
        string query,
        Regex? regex,
        StringComparison comparison)
    {
        if (regex is not null)
        {
            Match match = regex.Match(line);
            return match.Success ? match.Index : -1;
        }
        return line.IndexOf(query, comparison);
    }

    private static FileStream OpenRead(string fullPath) =>
        new(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            useAsync: true);

    private static EnvironmentMutationResult Denied(
        EnvironmentPath path,
        string message) =>
        new()
        {
            Outcome = EnvironmentMutationOutcome.AccessDenied,
            Path = path,
            Message = message,
        };

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
