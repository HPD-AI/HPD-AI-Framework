using HPDOS.ToolHarnesses.Middleware;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Agent.Middleware;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using Microsoft.Extensions.FileSystemGlobbing;

namespace HPD.Agent.ToolHarness.Coding.Tests;

internal static class TestRuntimeWorkspace
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        AgentRunConfig, EnvironmentFileAccess> Workspaces = new();

    public static LanguageServerWorkspaceKey Key(string workspace) => new(
        new TargetHandle<ExecutionUnit>(
            new TargetRoute { Kind = new TargetKind("test"), Scope = new ResourceScope("test") }, TargetHandleLifetime.LiveCapability, TargetHandleAuthority.Control),
        new EnvironmentContentIdentity(workspace));

    public static AgentRunConfig RunConfig(EnvironmentFileAccess workspace)
    {
        var runConfig = new AgentRunConfig();
        Workspaces.Add(runConfig, workspace);
        return runConfig;
    }

    public static EnvironmentFileAccess FromRunConfig(AgentRunConfig runConfig) =>
        Workspaces.TryGetValue(runConfig, out var workspace)
            ? workspace
            : Create(Directory.GetCurrentDirectory());

    public static EnvironmentFileAccess Create(params SandboxFolderRequest[] requests)
    {
        var roots = requests.Select(request => request.Root).ToArray();
        var selected = roots[0];
        var mapper = new LocalWorkspacePathMapper(requests.ToDictionary(
            request => request.Root.Id, request => PhysicalPath(request.ExecutionPath.Value)));
        return new EnvironmentFileAccess
        {
            Store = new LocalWorkspaceFileStore(roots, mapper),
            Paths = mapper,
            WorkingDirectory = new EnvironmentPath(
                selected.Id,
                string.Empty),
            Folders = roots,
            Content = selected.Content,
        };
    }

    public static EnvironmentFileAccess Create(
        string rootPath,
        AccessMode access = AccessMode.ReadWrite,
        string rootId = "root",
        bool resolveLinks = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        string fullPath = resolveLinks
            ? PhysicalPath(rootPath)
            : Path.GetFullPath(rootPath);
        var root = new EnvironmentFolder
        {
            Id = new EnvironmentFolderId(rootId),
            DisplayName = Path.GetFileName(fullPath),
            Access = access,
            DefaultExecutionPath =
                new EnvironmentPath(
                    new EnvironmentFolderId(rootId),
                    string.Empty),
            Content = new EnvironmentContentIdentity($"test:{fullPath}"),
            PathSemantics = new EnvironmentPathSemantics(
                CaseSensitive: OperatingSystem.IsLinux(),
                Symlinks: SymlinkEvaluationPolicy.DenySymlinks),
        };
        var mapper = new LocalWorkspacePathMapper(
            new Dictionary<EnvironmentFolderId, string>
            {
                [root.Id] = fullPath,
            },
            resolveLinks);
        return new EnvironmentFileAccess
        {
            Store = new LocalWorkspaceFileStore([root], mapper),
            Paths = mapper,
            WorkingDirectory = new EnvironmentPath(root.Id, string.Empty),
            Folders = [root],
            Content = root.Content,
        };
    }

    public static EnvironmentFileAccess WithMutationBeforeTextRead(
        EnvironmentFileAccess workspace,
        int readNumber,
        Action mutation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(readNumber, 1);
        ArgumentNullException.ThrowIfNull(mutation);
        return workspace with
        {
            Store = new MutatingWorkspaceFileStore(
                workspace.Store,
                infoMutationNumber: null,
                textMutationNumber: readNumber,
                mutation)
        };
    }

    public static EnvironmentFileAccess WithMutationBeforeInfo(
        EnvironmentFileAccess workspace,
        int readNumber,
        Action mutation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(readNumber, 1);
        ArgumentNullException.ThrowIfNull(mutation);
        return workspace with
        {
            Store = new MutatingWorkspaceFileStore(
                workspace.Store,
                infoMutationNumber: readNumber,
                textMutationNumber: null,
                mutation)
        };
    }

    private sealed class MutatingWorkspaceFileStore(
        IEnvironmentFileStore inner,
        int? infoMutationNumber,
        int? textMutationNumber,
        Action mutation)
        : IEnvironmentFileStore
    {
        private int _infoReadCount;
        private int _textReadCount;

        public ValueTask<EnvironmentFileInfo?> GetInfoAsync(
            EnvironmentPath path,
            CancellationToken cancellationToken = default)
        {
            if (infoMutationNumber is { } number &&
                Interlocked.Increment(ref _infoReadCount) == number)
            {
                mutation();
            }

            return inner.GetInfoAsync(path, cancellationToken);
        }

        public async ValueTask<EnvironmentTextSnapshot?> ReadTextAsync(
            EnvironmentPath path,
            EnvironmentTextReadOptions options,
            CancellationToken cancellationToken = default)
        {
            if (textMutationNumber is { } number &&
                Interlocked.Increment(ref _textReadCount) == number)
            {
                mutation();
            }

            return await inner.ReadTextAsync(
                path,
                options,
                cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<EnvironmentBinarySnapshot?> ReadBytesAsync(
            EnvironmentPath path,
            EnvironmentByteReadOptions options,
            CancellationToken cancellationToken = default)
            => inner.ReadBytesAsync(path, options, cancellationToken);

        public ValueTask<EnvironmentMutationResult> WriteTextAsync(
            EnvironmentPath path,
            string content,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
            => inner.WriteTextAsync(path, content, condition, cancellationToken);

        public ValueTask<EnvironmentMutationResult> WriteBytesAsync(
            EnvironmentPath path,
            ReadOnlyMemory<byte> content,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
            => inner.WriteBytesAsync(path, content, condition, cancellationToken);

        public ValueTask<EnvironmentMutationResult> DeleteAsync(
            EnvironmentPath path,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
            => inner.DeleteAsync(path, condition, cancellationToken);

        public ValueTask CreateDirectoryAsync(
            EnvironmentPath path,
            CancellationToken cancellationToken = default)
            => inner.CreateDirectoryAsync(path, cancellationToken);

        public ValueTask<EnvironmentListResultSet> ListAsync(
            EnvironmentPath directory,
            EnvironmentListOptions options,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(directory, options, cancellationToken);

        public ValueTask<EnvironmentSearchResultSet> SearchTextAsync(
            EnvironmentSearchRequest request,
            CancellationToken cancellationToken = default)
            => inner.SearchTextAsync(request, cancellationToken);
    }

    private sealed class LocalWorkspacePathMapper(
        IReadOnlyDictionary<EnvironmentFolderId, string> roots,
        bool resolveLinks = true)
        : IEnvironmentPathMapper
    {
        public EnvironmentExecutionPath ToExecutionPath(
            EnvironmentPath path)
        {
            string root = roots.TryGetValue(path.RootId, out string? value)
                ? value
                : throw new UnauthorizedAccessException(
                    $"Unknown workspace root '{path.RootId.Value}'.");
            return new EnvironmentExecutionPath(
                path.RelativePath.Length == 0
                    ? root
                    : Path.Combine(
                        root,
                        path.RelativePath.Replace(
                            '/',
                            Path.DirectorySeparatorChar)));
        }

        public EnvironmentPath? TryFromExecutionPath(
            EnvironmentExecutionPath path)
        {
            foreach ((EnvironmentFolderId rootId, string rootPath) in roots)
            {
                string relative = Path.GetRelativePath(
                    rootPath,
                    resolveLinks
                        ? PhysicalPath(path.Value)
                        : Path.GetFullPath(path.Value));
                if (relative == "." ||
                    (!Path.IsPathRooted(relative) &&
                     relative != ".." &&
                     !relative.StartsWith(
                         $"..{Path.DirectorySeparatorChar}",
                         StringComparison.Ordinal)))
                {
                    return new EnvironmentPath(
                        rootId,
                        relative == "."
                            ? string.Empty
                            : relative.Replace(
                                Path.DirectorySeparatorChar,
                                '/'));
                }
            }
            return null;
        }

        public Uri ToExecutionFileUri(EnvironmentPath path) =>
            new(
                ToExecutionPath(path).Value,
                UriKind.Absolute);

        public EnvironmentPath? TryFromExecutionFileUri(Uri uri)
        {
            ArgumentNullException.ThrowIfNull(uri);
            return uri.IsFile && uri.IsAbsoluteUri
                ? TryFromExecutionPath(
                    new EnvironmentExecutionPath(uri.LocalPath))
                : null;
        }
    }

    private static string PhysicalPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string root = Path.GetPathRoot(fullPath)!;
        string current = root;
        foreach (string segment in fullPath[root.Length..].Split(
                     Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : new FileInfo(current);
            if (info.LinkTarget is not null &&
                info.ResolveLinkTarget(
                    returnFinalTarget: true) is { } target)
            {
                current = target.FullName;
            }
        }
        return current;
    }

    private sealed class LocalWorkspaceFileStore(
        IReadOnlyList<EnvironmentFolder> roots,
        IEnvironmentPathMapper paths)
        : IEnvironmentFileStore
    {
        public async ValueTask<EnvironmentFileInfo?> GetInfoAsync(
            EnvironmentPath path,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = paths.ToExecutionPath(path).Value;
            FileSystemInfo info = Directory.Exists(fullPath)
                ? new DirectoryInfo(fullPath)
                : new FileInfo(fullPath);
            if (!info.Exists)
            {
                return null;
            }
            return new EnvironmentFileInfo
            {
                Path = path,
                Kind = info is DirectoryInfo
                    ? EnvironmentEntryKind.Directory
                    : EnvironmentEntryKind.File,
                Version = await VersionAsync(
                    info,
                    cancellationToken).ConfigureAwait(false),
            };
        }

        public async ValueTask<EnvironmentTextSnapshot?> ReadTextAsync(
            EnvironmentPath path,
            EnvironmentTextReadOptions options,
            CancellationToken cancellationToken = default)
        {
            string fullPath = paths.ToExecutionPath(path).Value;
            if (!File.Exists(fullPath))
            {
                return null;
            }
            string allText = await File.ReadAllTextAsync(
                fullPath,
                cancellationToken).ConfigureAwait(false);
            IReadOnlyList<(int Start, int End)> lines =
                LineRanges(allText);
            int start = Math.Clamp(
                checked((int)options.StartLine - 1),
                0,
                lines.Count);
            int selectedCount = Math.Min(
                lines.Count - start,
                options.MaxLines ?? int.MaxValue);
            int endExclusive = start + selectedCount;
            string content = selectedCount == 0
                ? string.Empty
                : allText[
                    lines[start].Start..
                    lines[endExclusive - 1].End];
            int maximumBytes = Math.Max(1, options.MaxBytes);
            bool byteTruncated = Encoding.UTF8.GetByteCount(content) >
                maximumBytes;
            if (byteTruncated)
            {
                content = Encoding.UTF8.GetString(
                    Encoding.UTF8.GetBytes(content)
                        .AsSpan(0, maximumBytes)
                        .ToArray());
            }
            EnvironmentFileInfo info =
                (await GetInfoAsync(path, cancellationToken)
                    .ConfigureAwait(false))!;
            return new EnvironmentTextSnapshot
            {
                Path = path,
                Content = content,
                Version = info.Version,
                StartLine = options.StartLine,
                EndLine = lines.Count == 0 || selectedCount == 0
                    ? 0
                    : options.StartLine + selectedCount - 1,
                TotalLines = lines.Count,
                Truncated = byteTruncated,
                HasByteOrderMark = (await ReadBytesAsync(path, new() { MaxBytes = 3 }, cancellationToken))?.Content.Span.SequenceEqual(Encoding.UTF8.Preamble) == true,
            };
        }

        public async ValueTask<EnvironmentBinarySnapshot?> ReadBytesAsync(
            EnvironmentPath path,
            EnvironmentByteReadOptions options,
            CancellationToken cancellationToken = default)
        {
            string fullPath = paths.ToExecutionPath(path).Value;
            if (!File.Exists(fullPath))
            {
                return null;
            }
            byte[] all = await File.ReadAllBytesAsync(
                fullPath,
                cancellationToken).ConfigureAwait(false);
            byte[] selected = all
                .Skip(checked((int)options.Offset))
                .Take(Math.Max(0, options.MaxBytes))
                .ToArray();
            EnvironmentFileInfo info =
                (await GetInfoAsync(path, cancellationToken)
                    .ConfigureAwait(false))!;
            return new EnvironmentBinarySnapshot
            {
                Path = path,
                Content = selected,
                Version = info.Version,
                Offset = options.Offset,
                Truncated = selected.Length <
                    all.Length - options.Offset,
            };
        }

        public async ValueTask<EnvironmentMutationResult> WriteTextAsync(
            EnvironmentPath path,
            string content,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
        {
            return await WriteBytesAsync(
                path,
                Encoding.UTF8.GetBytes(content),
                condition,
                cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<EnvironmentMutationResult> WriteBytesAsync(
            EnvironmentPath path,
            ReadOnlyMemory<byte> content,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
        {
            EnvironmentFolder root = roots.Single(candidate =>
                candidate.Id.Equals(path.RootId));
            if (root.Access != AccessMode.ReadWrite)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.AccessDenied,
                    Path = path,
                };
            }
            string fullPath = paths.ToExecutionPath(path).Value;
            EnvironmentFileInfo? before =
                await GetInfoAsync(path, cancellationToken)
                    .ConfigureAwait(false);
            if (condition.CreateOnly && before is not null)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.AlreadyExists,
                    Path = path,
                };
            }
            if (condition.ExpectedVersion is { } expected &&
                (before is null ||
                 before.Version.ContentDigest != expected.ContentDigest))
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.Stale,
                    Path = path,
                    ObservedVersion = before?.Version,
                };
            }
            Directory.CreateDirectory(
                Path.GetDirectoryName(fullPath)!);
            await File.WriteAllBytesAsync(
                fullPath,
                content.ToArray(),
                cancellationToken).ConfigureAwait(false);
            EnvironmentFileInfo after =
                (await GetInfoAsync(path, cancellationToken)
                    .ConfigureAwait(false))!;
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Succeeded,
                Path = path,
                Version = after.Version,
            };
        }

        public async ValueTask<EnvironmentMutationResult> DeleteAsync(
            EnvironmentPath path,
            EnvironmentWriteCondition condition,
            CancellationToken cancellationToken = default)
        {
            EnvironmentFolder root = roots.Single(candidate =>
                candidate.Id.Equals(path.RootId));
            if (root.Access != AccessMode.ReadWrite)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.AccessDenied,
                    Path = path,
                };
            }
            EnvironmentFileInfo? before =
                await GetInfoAsync(path, cancellationToken)
                    .ConfigureAwait(false);
            if (before is null)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.NotFound,
                    Path = path,
                };
            }
            if (condition.ExpectedVersion is { } expected &&
                before.Version.ContentDigest != expected.ContentDigest)
            {
                return new EnvironmentMutationResult
                {
                    Outcome = EnvironmentMutationOutcome.Stale,
                    Path = path,
                    ObservedVersion = before.Version,
                };
            }
            string fullPath = paths.ToExecutionPath(path).Value;
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            else if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: false);
            }
            return new EnvironmentMutationResult
            {
                Outcome = EnvironmentMutationOutcome.Succeeded,
                Path = path,
            };
        }

        public ValueTask CreateDirectoryAsync(
            EnvironmentPath path,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(
                paths.ToExecutionPath(path).Value);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<EnvironmentListResultSet>
            ListAsync(
            EnvironmentPath directory,
            EnvironmentListOptions options,
            CancellationToken cancellationToken = default)
        {
            string fullPath = paths.ToExecutionPath(directory).Value;
            if (!Directory.Exists(fullPath))
            {
                return new EnvironmentListResultSet();
            }
            var entries = new List<EnvironmentDirectoryEntry>();
            foreach (string candidate in Directory.EnumerateFileSystemEntries(
                         fullPath,
                         "*",
                         options.Recursive
                             ? SearchOption.AllDirectories
                             : SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(
                    fullPath,
                    candidate);
                string normalized = relative.Replace(
                    Path.DirectorySeparatorChar,
                    '/');
                int depth = normalized.Count(character =>
                    character == '/') + 1;
                if (options.MaxDepth is { } maxDepth &&
                    depth > maxDepth ||
                    !options.IncludeHidden &&
                    normalized.Split('/').Any(part =>
                        part.StartsWith(".", StringComparison.Ordinal)))
                {
                    continue;
                }
                if (options.GlobPattern is { } pattern)
                {
                    var matcher = new Matcher();
                    matcher.AddInclude(pattern);
                    if (!matcher.Match(normalized).HasMatches)
                    {
                        continue;
                    }
                }
                EnvironmentPath logical = new(
                    directory.RootId,
                    directory.RelativePath.Length == 0
                        ? relative.Replace(
                            Path.DirectorySeparatorChar,
                            '/')
                        : directory.RelativePath.TrimEnd('/') +
                            "/" +
                            relative.Replace(
                                Path.DirectorySeparatorChar,
                                '/'));
                EnvironmentFileInfo? info = await GetInfoAsync(
                    logical,
                    cancellationToken).ConfigureAwait(false);
                if (info is not null)
                {
                    entries.Add(new EnvironmentDirectoryEntry
                    {
                        Path = info.Path,
                        Kind = info.Kind,
                        Version = info.Version,
                    });
                }
                if (entries.Count >= options.MaxEntries)
                {
                    break;
                }
            }
            return new EnvironmentListResultSet
            {
                Entries = entries,
                Status = entries.Count >= options.MaxEntries
                    ? EnvironmentListStatus.Truncated
                    : EnvironmentListStatus.Completed,
                Message = entries.Count >= options.MaxEntries
                    ? "entry_limit"
                    : null,
            };
        }

        public async ValueTask<EnvironmentSearchResultSet>
            SearchTextAsync(
            EnvironmentSearchRequest request,
            CancellationToken cancellationToken = default)
        {
            EnvironmentListResultSet listing =
                await ListAsync(
                    request.Root,
                    new EnvironmentListOptions
                    {
                        Recursive = true,
                        MaxEntries = 20_000,
                        GlobPattern = request.GlobPattern,
                        MaxDepth = request.MaxDepth,
                        IncludeHidden = request.IncludeHidden,
                        RespectIgnoreFiles = request.RespectIgnoreFiles,
                    },
                    cancellationToken).ConfigureAwait(false);
            var results = new List<EnvironmentSearchResult>();
            var files = new HashSet<EnvironmentPath>();
            var counts = new Dictionary<EnvironmentPath, long>();
            string query = request.FixedStrings
                ? Regex.Escape(request.Query)
                : request.Query;
            if (request.WordRegexp)
            {
                query = $@"\b(?:{query})\b";
            }
            bool insensitive = request.CaseMode ==
                EnvironmentSearchCaseMode.Insensitive ||
                request.CaseMode == EnvironmentSearchCaseMode.Smart &&
                !request.Query.Any(char.IsUpper);
            var expression = new Regex(
                query,
                RegexOptions.CultureInvariant |
                (insensitive ? RegexOptions.IgnoreCase : RegexOptions.None) |
                (request.Multiline
                    ? RegexOptions.Singleline
                    : RegexOptions.None),
                TimeSpan.FromSeconds(1));
            foreach (EnvironmentDirectoryEntry entry in listing.Entries)
            {
                if (entry.Kind != EnvironmentEntryKind.File)
                {
                    continue;
                }
                string searchRoot = paths.ToExecutionPath(
                    new EnvironmentPath(
                        request.Root.RootId,
                        request.Root.RelativePath)).Value;
                string candidatePath =
                    paths.ToExecutionPath(entry.Path).Value;
                string relativeToSearch = Path.GetRelativePath(
                        searchRoot,
                        candidatePath)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (request.GlobPattern is { Length: > 0 } glob &&
                    !MatchesGlob(relativeToSearch, glob) ||
                    request.IncludeGlobs.Count > 0 &&
                    !request.IncludeGlobs.Any(include =>
                        MatchesGlob(relativeToSearch, include)) ||
                    request.ExcludeGlobs.Any(exclude =>
                        MatchesGlob(relativeToSearch, exclude)))
                {
                    continue;
                }
                EnvironmentTextSnapshot? snapshot =
                    await ReadTextAsync(
                        entry.Path,
                        new EnvironmentTextReadOptions
                        {
                            MaxLines = null,
                            MaxBytes = 1024 * 1024,
                        },
                        cancellationToken).ConfigureAwait(false);
                if (snapshot is null)
                {
                    continue;
                }
                string[] lines = snapshot.Content.Split('\n');
                if (request.Multiline)
                {
                    for (int offset = 0;
                         offset <= snapshot.Content.Length;)
                    {
                        Match match = expression.Match(
                            snapshot.Content,
                            offset);
                        if (!match.Success)
                        {
                            break;
                        }
                        long lineNumber = snapshot.Content
                            .AsSpan(0, match.Index)
                            .Count('\n') + 1L;
                        files.Add(entry.Path);
                        counts[entry.Path] =
                            counts.GetValueOrDefault(entry.Path) + 1;
                        results.Add(new EnvironmentSearchResult
                        {
                            Path = entry.Path,
                            Line = lineNumber,
                            Column = match.Index -
                                snapshot.Content.LastIndexOf(
                                    '\n',
                                    Math.Max(0, match.Index - 1)) + 1,
                            LineText = match.Value,
                        });
                        offset = match.Index +
                            Math.Max(match.Length, 1);
                    }
                    continue;
                }
                for (int line = 0; line < lines.Length; line++)
                {
                    Match match = expression.Match(lines[line]);
                    if (!match.Success)
                    {
                        continue;
                    }
                    files.Add(entry.Path);
                    counts[entry.Path] =
                        counts.GetValueOrDefault(entry.Path) + 1;
                    results.Add(new EnvironmentSearchResult
                    {
                        Path = entry.Path,
                        Line = line + 1,
                        Column = match.Index + 1,
                        LineText = lines[line],
                    });
                    if (results.Count >= request.MaxResults)
                    {
                        return new EnvironmentSearchResultSet
                        {
                            Results = results,
                            Files = files.ToArray(),
                            Counts = counts.Select(pair =>
                                new EnvironmentSearchCount
                                {
                                    Path = pair.Key,
                                    Count = pair.Value,
                                }).ToArray(),
                            Status = EnvironmentSearchStatus.Truncated,
                            IgnoredFileCount = listing.IgnoredCount,
                            Message = "result_limit",
                        };
                    }
                }
            }
            return new EnvironmentSearchResultSet
            {
                Results = results,
                Files = files.ToArray(),
                Counts = counts.Select(pair =>
                    new EnvironmentSearchCount
                    {
                        Path = pair.Key,
                        Count = pair.Value,
                    }).ToArray(),
                Status = results.Count == 0
                    ? EnvironmentSearchStatus.NoMatches
                    : EnvironmentSearchStatus.Completed,
                IgnoredFileCount = listing.IgnoredCount,
            };
        }

        private static bool MatchesGlob(
            string path,
            string pattern)
        {
            var matcher = new Matcher(StringComparison.Ordinal);
            matcher.AddInclude(pattern);
            return matcher.Match(path).HasMatches;
        }

        private static async ValueTask<EnvironmentContentVersion>
            VersionAsync(
            FileSystemInfo info,
            CancellationToken cancellationToken)
        {
            if (info is FileInfo file)
            {
                byte[] bytes = await File.ReadAllBytesAsync(
                    file.FullName,
                    cancellationToken).ConfigureAwait(false);
                return new EnvironmentContentVersion(
                    null,
                    new Digest(
                        "sha256",
                        Convert.ToHexString(
                            SHA256.HashData(bytes))
                        .ToLowerInvariant()),
                    file.LastWriteTimeUtc,
                    new ByteSize(file.Length));
            }
            return new EnvironmentContentVersion(
                null,
                null,
                info.LastWriteTimeUtc,
                new ByteSize(0));
        }

        private static IReadOnlyList<(int Start, int End)> LineRanges(
            string text)
        {
            var ranges = new List<(int Start, int End)>();
            int start = 0;
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] is not '\r' and not '\n')
                    continue;

                if (text[index] == '\r' &&
                    index + 1 < text.Length &&
                    text[index + 1] == '\n')
                {
                    index++;
                }

                ranges.Add((start, index + 1));
                start = index + 1;
            }
            if (start < text.Length)
            {
                ranges.Add((start, text.Length));
            }
            return ranges;
        }
    }
}
