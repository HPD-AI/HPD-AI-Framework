namespace HPD.ML.Runtime;

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public enum FeedbackKind
{
    /// <summary>Rows that were asked about, without their true answers.</summary>
    Asked,
    /// <summary>Rows with their true answers, to learn from.</summary>
    Labelled
}

/// <summary>
/// Rows that are kept for learning. They are what callers sent: in many uses, personal data. Rows that a store gave are
/// disposed by whoever asked for them.
/// </summary>
/// <param name="Id">The id of the call, or of the examples given.</param>
/// <param name="At">When they were first kept.</param>
/// <param name="Rows">The rows.</param>
/// <param name="Places">For labelled rows of a call, the place of each among the rows of the call.</param>
public sealed record FeedbackRows(string Id, DateTimeOffset At, IDataHandle Rows, IReadOnlyList<int>? Places = null) : IDisposable
{
    public void Dispose() => (Rows as IDisposable)?.Dispose();
}

/// <summary>Keeps rows for learning, by model and kind. It is used by several threads at once.</summary>
public interface IFeedbackStore
{
    /// <summary>
    /// Keeps rows under their id, in the place of those of the same id and kind. The rows given are the caller's, who
    /// disposes them afterwards: keep a copy.
    /// </summary>
    Task SaveAsync(string model, FeedbackKind kind, FeedbackRows rows, CancellationToken ct = default);

    Task<FeedbackRows?> FindAsync(string model, FeedbackKind kind, string id, CancellationToken ct = default);

    /// <summary>All of a kind, those kept first first. The caller disposes each.</summary>
    IAsyncEnumerable<FeedbackRows> ReadAsync(string model, FeedbackKind kind, CancellationToken ct = default);

    /// <summary>Removes the rows of an id, of both kinds.</summary>
    /// <returns>False if there were none.</returns>
    Task<bool> RemoveAsync(string model, string id, CancellationToken ct = default);

    /// <summary>Removes what was kept before a time, and then the oldest while there are more rows than may be.</summary>
    Task PruneAsync(string model, FeedbackKind kind, DateTimeOffset before, int maxRows, CancellationToken ct = default);
}

/// <summary>The ids of one model and kind, those kept first first, with what each holds.</summary>
internal sealed class Kept<T>
{
    private readonly LinkedList<(string Id, DateTimeOffset At, long Rows, T Value)> _order = new();
    private readonly Dictionary<string, LinkedListNode<(string Id, DateTimeOffset At, long Rows, T Value)>> _ids =
        new(StringComparer.Ordinal);
    private long _rows;

    public void Set(string id, DateTimeOffset at, long rows, T value)
    {
        if (_ids.TryGetValue(id, out var node))
        {
            _rows += rows - node.Value.Rows;
            node.Value = (id, at, rows, value);
            return;
        }

        // New ones are the newest, so this goes to the end, or near it.
        var after = _order.Last;
        while (after is not null && after.Value.At > at)
            after = after.Previous;
        var made = after is null ? _order.AddFirst((id, at, rows, value)) : _order.AddAfter(after, (id, at, rows, value));
        _ids[id] = made;
        _rows += rows;
    }

    public bool TryGet(string id, out T value)
    {
        bool there = _ids.TryGetValue(id, out var node);
        value = there ? node!.Value.Value : default!;
        return there;
    }

    public bool Remove(string id)
    {
        if (!_ids.Remove(id, out var node))
            return false;
        _rows -= node.Value.Rows;
        _order.Remove(node);
        return true;
    }

    public List<(string Id, T Value)> All() => [.. _order.Select(e => (e.Id, e.Value))];

    public List<string> Prune(DateTimeOffset before, int maxRows)
    {
        var gone = new List<string>();
        while (_order.First is { } first && (first.Value.At < before || _rows > maxRows))
        {
            gone.Add(first.Value.Id);
            Remove(first.Value.Id);
        }

        return gone;
    }
}

/// <summary>Keeps the rows in memory, written as the files of a <see cref="FileFeedbackStore"/> are. They are lost when the process ends.</summary>
public sealed class MemoryFeedbackStore : IFeedbackStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string, FeedbackKind), Kept<byte[]>> _kept = [];

    private Kept<byte[]> Of(string model, FeedbackKind kind)
        => _kept.TryGetValue((model, kind), out var kept) ? kept : _kept[(model, kind)] = new();

    public Task SaveAsync(string model, FeedbackKind kind, FeedbackRows rows, CancellationToken ct = default)
    {
        var bytes = new MemoryStream();
        long count;
        using (var writer = new BinaryWriter(bytes))
            count = RowFile.Write(writer, rows);
        lock (_lock)
            Of(model, kind).Set(rows.Id, rows.At, count, bytes.ToArray());
        return Task.CompletedTask;
    }

    public Task<FeedbackRows?> FindAsync(string model, FeedbackKind kind, string id, CancellationToken ct = default)
    {
        byte[]? bytes;
        lock (_lock)
            bytes = Of(model, kind).TryGet(id, out var there) ? there : null;
        return Task.FromResult(bytes is null ? null : Read(bytes));
    }

    public async IAsyncEnumerable<FeedbackRows> ReadAsync(
        string model, FeedbackKind kind, [EnumeratorCancellation] CancellationToken ct = default)
    {
        List<(string Id, byte[] Value)> all;
        lock (_lock)
            all = Of(model, kind).All();
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var (_, bytes) in all)
        {
            ct.ThrowIfCancellationRequested();
            yield return Read(bytes);
        }
    }

    public Task<bool> RemoveAsync(string model, string id, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(Of(model, FeedbackKind.Asked).Remove(id) | Of(model, FeedbackKind.Labelled).Remove(id));
    }

    public Task PruneAsync(
        string model, FeedbackKind kind, DateTimeOffset before, int maxRows, CancellationToken ct = default)
    {
        lock (_lock)
            Of(model, kind).Prune(before, maxRows);
        return Task.CompletedTask;
    }

    private static FeedbackRows Read(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        return RowFile.Read(reader);
    }
}

/// <summary>
/// Keeps the rows in files, one for each id, so that answers that come after a restart still find their rows. One
/// runtime uses a folder at a time.
/// </summary>
public sealed class FileFeedbackStore : IFeedbackStore
{
    private readonly string _folder;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Dictionary<(string, FeedbackKind), Kept<string>> _kept = [];

    public FileFeedbackStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Path.GetFullPath(folder);
    }

    // Names and ids are what callers choose, so no file is named by them as they are.
    private static string Safe(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The ids of a model and kind, read from the folder the first time. The turn is held.</summary>
    private Kept<string> Of(string model, FeedbackKind kind)
    {
        if (_kept.TryGetValue((model, kind), out var kept))
            return kept;
        kept = new();
        var folder = Path.Combine(_folder, Safe(model), kind.ToString());
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateFiles(folder, "*.rows"))
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                var (id, at, rows) = RowFile.ReadHeader(reader);
                kept.Set(id, at, rows, path);
            }

        return _kept[(model, kind)] = kept;
    }

    private async Task<T> Turn<T>(Func<T> run, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return run();
        }
        finally
        {
            _turn.Release();
        }
    }

    public Task SaveAsync(string model, FeedbackKind kind, FeedbackRows rows, CancellationToken ct = default)
        => Turn(() =>
        {
            var kept = Of(model, kind);
            var folder = Path.Combine(_folder, Safe(model), kind.ToString());
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Safe(rows.Id) + ".rows");
            var partial = path + ".partial";
            long count;
            using (var writer = new BinaryWriter(File.Create(partial)))
                count = RowFile.Write(writer, rows);
            File.Move(partial, path, overwrite: true);
            kept.Set(rows.Id, rows.At, count, path);
            return true;
        }, ct);

    public Task<FeedbackRows?> FindAsync(string model, FeedbackKind kind, string id, CancellationToken ct = default)
        => Turn(() => Of(model, kind).TryGet(id, out var path) ? Read(path) : null, ct);

    public async IAsyncEnumerable<FeedbackRows> ReadAsync(
        string model, FeedbackKind kind, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var all = await Turn(() => Of(model, kind).All(), ct).ConfigureAwait(false);
        foreach (var (id, _) in all)
            if (await FindAsync(model, kind, id, ct).ConfigureAwait(false) is { } rows)
                yield return rows;
    }

    public Task<bool> RemoveAsync(string model, string id, CancellationToken ct = default)
        => Turn(() =>
        {
            bool any = false;
            foreach (var kind in new[] { FeedbackKind.Asked, FeedbackKind.Labelled })
            {
                var kept = Of(model, kind);
                if (!kept.TryGet(id, out var path))
                    continue;
                File.Delete(path);
                any |= kept.Remove(id);
            }

            return any;
        }, ct);

    public Task PruneAsync(
        string model, FeedbackKind kind, DateTimeOffset before, int maxRows, CancellationToken ct = default)
        => Turn(() =>
        {
            foreach (var id in Of(model, kind).Prune(before, maxRows))
                File.Delete(Path.Combine(_folder, Safe(model), kind.ToString(), Safe(id) + ".rows"));
            return true;
        }, ct);

    private static FeedbackRows Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        return RowFile.Read(reader);
    }
}
