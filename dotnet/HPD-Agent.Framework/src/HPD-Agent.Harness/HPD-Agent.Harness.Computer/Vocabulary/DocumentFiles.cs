using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>Where apps can save.</summary>
/// <param name="In">The directories to look in, most likely first.</param>
/// <param name="Except">Directories below them that nothing can be written to.</param>
internal sealed record DocumentPlaces(IReadOnlyList<string> In, IReadOnlySet<string> Except);

/// <summary>
/// Finds the file a window's title names among the directories an app can write, by name and time (physical-vocabulary.yaml
/// <c>act.saves</c>). Where a name was found is remembered, so a later look at the same document reads one file's time.
/// </summary>
/// <param name="scope">Outside it no file is looked at, wherever its path came from.</param>
/// <param name="places">Where to look, read again for each walk: mounts come and go.</param>
/// <param name="opened">The files a process was started with; null when the OS does not say.</param>
/// <param name="extensionsHidden">Whether titles leave a file's extension out, so "report" may be report.docx; null for never.</param>
internal sealed class DocumentFiles(DocumentScope scope, Func<DocumentPlaces> places, Func<int, IReadOnlyList<string>>? opened = null, Func<bool>? extensionsHidden = null) : IDocumentFiles
{
    /// <summary>A file system stamps a write with the time of its last clock tick, a little before the write.</summary>
    private static readonly TimeSpan ClockTick = TimeSpan.FromMilliseconds(10);

    /// <summary>What can stand right before a file name in a title, and right after it.</summary>
    private const string Before = " /\\\"'([“‘«" + SaveRules.UnsavedMarks, After = " \"')]”’»,:" + SaveRules.UnsavedMarks;

    private const int MaxTitle = 300, MaxNames = 4000, MaxPlaces = 64;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, bool>> _places = new(PathComparer);

    /// <summary>The last walk that found nothing written: what it looked for, and when it ended.</summary>
    private (IReadOnlySet<string> Names, long EndedAt, string? Reason)? _walked;

    internal static StringComparer PathComparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var from = DateTime.UtcNow - since - ClockTick;
        return new(Task.Run(() => Look(processId, titles, from, deadline, cancellationToken), cancellationToken));
    }

    private DocumentWrites Look(int processId, IReadOnlyList<string> titles, DateTime from, Deadline deadline, CancellationToken ct)
    {
        var names = titles.SelectMany(Names).ToHashSet(PathComparer);
        if (names.Count == 0) return new([], true, null);
        var bare = extensionsHidden?.Invoke() == true;
        foreach (var path in opened?.Invoke(processId) ?? [])
            if ((names.Contains(Path.GetFileName(path)) || (bare && names.Contains(Path.GetFileNameWithoutExtension(path)))) && scope.Contains(path)) Remember(path, bare);
        foreach (var path in titles.SelectMany(Paths).Take(MaxPlaces))
            if (scope.Contains(path) && File.Exists(path)) Remember(path, bare);
        var known = Written(names.SelectMany(n => _places.TryGetValue(n, out var at) ? at.Keys : []), from, scope);
        if (known.Count > 0) return new(known, true, null);
        // A file already found is looked at every time; only one that is new under its name needs another walk, so walks take turns with a rest.
        if (_walked is { } last && names.IsSubsetOf(last.Names) && System.Environment.TickCount64 - last.EndedAt < SaveRules.SearchMs) return new([], last.Reason is null, last.Reason);
        var (found, reason) = Walk(names, bare, from, deadline, ct);
        var written = Written(found, from, scope);
        _walked = written.Count == 0 ? (names, System.Environment.TickCount64, reason) : null;
        return new(written, reason is null, reason);
    }

    /// <summary>
    /// Every directory below the roots, nearest first and hidden ones last, for files of these names. It ends early once a
    /// file with an extension was found written: a word of the title that is not a file name has none.
    /// </summary>
    private (IReadOnlyList<string> Found, string? Reason) Walk(HashSet<string> names, bool bare, DateTime from, Deadline deadline, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var found = new List<string>();
        var (roots, except) = places();
        var visited = new HashSet<string>(except, PathComparer);
        Queue<string> next = new(roots), hidden = new();
        var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        var inHidden = false;
        while (true)
        {
            if (!next.TryDequeue(out var directory))
            {
                if (!hidden.TryDequeue(out directory)) break;
                inHidden = true; // and all below it
            }
            ct.ThrowIfCancellationRequested();
            if (clock.ElapsedMilliseconds > SaveRules.SearchMs || deadline.Expired) return (found, $"looking took longer than {SaveRules.SearchMs} ms, so not every directory was looked at");
            if (!visited.Add(directory)) continue;
            try
            {
                // Apps keep files named like themselves in their own, hidden directories: there only the full name counts.
                var stems = bare && !inHidden;
                var entries = new FileSystemEnumerable<(string Path, bool IsDirectory, FileAttributes Attributes)>(directory, (ref FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory, e.IsDirectory ? e.Attributes : default), Options)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory || lookup.Contains(e.FileName) || (stems && lookup.Contains(Path.GetFileNameWithoutExtension(e.FileName))),
                };
                foreach (var (path, isDirectory, attributes) in entries)
                {
                    if (isDirectory)
                    {
                        // A link is not followed: what it points to is found where it is, and a cycle is not walked. A directory a
                        // cloud service keeps in step carries the same attribute and is no link.
                        if ((attributes & FileAttributes.ReparsePoint) != 0 && new DirectoryInfo(path).LinkTarget is not null) continue;
                        (Path.GetFileName(path).StartsWith('.') || (attributes & FileAttributes.Hidden) != 0 ? hidden : next).Enqueue(path);
                        continue;
                    }
                    Remember(path, bare);
                    found.Add(path);
                    if (Path.GetExtension(path).Length > 1 && scope.Contains(path) && WrittenAt(path) >= from) return (found, null);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gone, or not this user's: not where its app saves
        }
        return (found, null);
    }

    private static readonly EnumerationOptions Options = new() { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };

    private void Remember(string path, bool bare)
    {
        Remember(Path.GetFileName(path), path);
        if (bare) Remember(Path.GetFileNameWithoutExtension(path), path);
    }

    private void Remember(string name, string path)
    {
        var at = _places.GetOrAdd(name, _ => new(PathComparer));
        if (at.Count < MaxPlaces) at[path] = true;
    }

    internal static List<DocumentWrite> Written(IEnumerable<string> paths, DateTime from, DocumentScope scope)
    {
        var now = DateTime.UtcNow;
        return [.. paths.Distinct(PathComparer).Where(scope.Contains).Select(p => (Path: p, At: WrittenAt(p) ?? DateTime.MinValue))
            .Where(f => f.At >= from && f.At <= now + ClockTick)
            .OrderByDescending(f => Path.GetFileName(f.Path).Length).ThenByDescending(f => f.At)
            .Select(f => new DocumentWrite(f.Path, now > f.At ? now - f.At : TimeSpan.Zero))];
    }

    private static DateTime? WrittenAt(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is { } link && link.StartsWith(@"\\", StringComparison.Ordinal)) return null; // another machine
            if (file.LinkTarget is not null && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target) file = target;
            return file.Exists ? file.LastWriteTimeUtc : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A full path on this machine. Never a network share: only asking whether one exists signs in to the machine it names.</summary>
    internal static bool IsLocal(string path) => OperatingSystem.IsWindows()
        ? path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
        : path is ['/', not '/', ..];

    /// <summary>The full paths a title shows, longest first.</summary>
    internal static IEnumerable<string> Paths(string title)
    {
        var t = title.Length > MaxTitle ? title[..MaxTitle] : title;
        return Enumerable.Range(0, t.Length).Where(s => (s == 0 || Before.Contains(t[s - 1])) && IsLocal(t[s..]))
            .SelectMany(s => Enumerable.Range(s + 1, t.Length - s).Reverse().Where(e => (e == t.Length || After.Contains(t[e])) && t[e - 1] != ' ').Select(e => t[s..e]));
    }

    /// <summary>What in a title can be a file's name: every run of it that starts and ends where a name can.</summary>
    internal static IEnumerable<string> Names(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var t = title.Length > MaxTitle ? title[..MaxTitle] : title;
        var ends = Enumerable.Range(1, t.Length).Where(e => (e == t.Length || After.Contains(t[e])) && t[e - 1] != ' ').ToList();
        return Enumerable.Range(0, t.Length).Where(s => (s == 0 || Before.Contains(t[s - 1])) && t[s] != ' ')
            .SelectMany(s => ends.Where(e => e > s).Select(e => t[s..e]))
            .Where(n => n is not ("." or "..") && n.IndexOfAny(['/', '\\', '\0']) < 0).Take(MaxNames);
    }
}
