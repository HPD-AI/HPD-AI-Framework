using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Core.Journal;

/// <summary>
/// Keeps journals as JSON-lines files, one directory per execution. An append is one write of whole lines, flushed to
/// disk before it returns; a line a crash left half written is dropped. Values larger than
/// <see cref="InlineValueLimitBytes"/> are kept in content files under their SHA-256, and the entry holds the reference.
/// </summary>
public sealed class JsonGraphJournalStore : IGraphJournalStore
{
    private const string JournalFile = "journal.jsonl";
    private const string ClaimFile = "claim.json";
    private const string LockFile = "lock";
    private const string ContentDirectory = "content";

    private readonly string _root;
    private readonly TimeProvider _time;

    public JsonGraphJournalStore(string rootDirectory, int inlineValueLimitBytes = 64 * 1024, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inlineValueLimitBytes);
        _root = rootDirectory;
        InlineValueLimitBytes = inlineValueLimitBytes;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The largest value, in UTF-8 JSON bytes, an entry holds itself.</summary>
    public int InlineValueLimitBytes { get; }

    public GraphJournalPersistence PersistenceCapability => GraphJournalPersistence.Durable;

    public async Task AppendAsync(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentNullException.ThrowIfNull(entries);
        var directory = Directory(executionId);
        System.IO.Directory.CreateDirectory(directory);
        using var held = await LockAsync(directory, ct).ConfigureAwait(false);

        var path = Path.Combine(directory, JournalFile);
        var (length, last) = Scan(path, cutHalfWrittenLine: true);
        if (length != expectedSequence)
            throw new GraphJournalConflictException(executionId, expectedSequence, length);
        GraphJournalEntries.ValidateAppend(executionId, expectedSequence, entries, last is null ? null : [last]);
        if (entries.Count == 0)
            return;

        var buffer = new MemoryStream();
        foreach (var entry in entries)
        {
            var stored = GraphJournalEntries.Transform(entry, value => Externalize(directory, value));
            JsonSerializer.Serialize(buffer, stored, GraphJournalJsonSerializerContext.Default.GraphJournalEntry);
            buffer.WriteByte((byte)'\n');
        }

        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        await stream.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), ct).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    public async Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(
        string executionId,
        long fromSequence = 0,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentOutOfRangeException.ThrowIfNegative(fromSequence);
        var directory = Directory(executionId);
        var path = Path.Combine(directory, JournalFile);
        if (!File.Exists(path))
            return [];
        var entries = new List<GraphJournalEntry>();
        foreach (var line in await ReadLinesAsync(path, ct).ConfigureAwait(false))
        {
            var entry = JsonSerializer.Deserialize(line, GraphJournalJsonSerializerContext.Default.GraphJournalEntry)
                ?? throw new InvalidDataException($"Journal of '{executionId}' has an empty entry.");
            if (entry.Sequence < fromSequence)
                continue;
            entries.Add(GraphJournalEntries.Transform(entry, value => Resolve(directory, value)));
        }

        return entries;
    }

    public async Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        var directory = Directory(executionId);
        System.IO.Directory.CreateDirectory(directory);
        using var held = await LockAsync(directory, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (ReadClaim(directory) is { } current && current.ExpiresAt > now && current.Owner != owner)
            return null;
        var claim = new GraphJournalClaim
        {
            ExecutionId = executionId, Owner = owner, Token = Guid.NewGuid().ToString("N"), ExpiresAt = now + lease
        };
        WriteClaim(directory, claim);
        return claim;
    }

    public async Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var directory = Directory(claim.ExecutionId);
        if (!System.IO.Directory.Exists(directory))
            return null;
        using var held = await LockAsync(directory, ct).ConfigureAwait(false);
        if (ReadClaim(directory) is not { } current || current.Token != claim.Token)
            return null;
        var renewed = current with { ExpiresAt = _time.GetUtcNow() + lease };
        WriteClaim(directory, renewed);
        return renewed;
    }

    public async Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var directory = Directory(claim.ExecutionId);
        if (!System.IO.Directory.Exists(directory))
            return;
        using var held = await LockAsync(directory, ct).ConfigureAwait(false);
        if (ReadClaim(directory) is { } current && current.Token == claim.Token)
            File.Delete(Path.Combine(directory, ClaimFile));
    }

    public async Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default)
    {
        var executions = new List<GraphJournalExecution>();
        if (!System.IO.Directory.Exists(_root))
            return executions;
        foreach (var directory in System.IO.Directory.EnumerateDirectories(_root))
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, JournalFile);
            if (!File.Exists(path))
                continue;
            var (length, last) = Scan(path, cutHalfWrittenLine: false);
            if (length == 0 || last is ExecutionEndedEntry || await FirstAsync(path, ct).ConfigureAwait(false) is not { } started)
                continue;
            if (ownerKey is not null && started.OwnerKey != ownerKey)
                continue;
            executions.Add(new GraphJournalExecution
            {
                ExecutionId = Uri.UnescapeDataString(Path.GetFileName(directory)),
                Started = (ExecutionStartedEntry)GraphJournalEntries.Transform(started, value => Resolve(directory, value)),
                Length = length
            });
        }

        return executions.OrderBy(execution => execution.StartedAt).ToList();
    }

    public Task DeleteAsync(string executionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        DeleteDirectory(Directory(executionId));
        return Task.CompletedTask;
    }

    public async Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        if (!System.IO.Directory.Exists(_root))
            return;
        foreach (var directory in System.IO.Directory.EnumerateDirectories(_root).ToList())
        {
            var path = Path.Combine(directory, JournalFile);
            if (File.Exists(path) && await FirstAsync(path, ct).ConfigureAwait(false) is { } started &&
                started.OwnerKey == ownerKey)
                DeleteDirectory(directory);
        }
    }

    private string Directory(string executionId) => Path.Combine(_root, Uri.EscapeDataString(executionId));

    private static void DeleteDirectory(string directory)
    {
        if (System.IO.Directory.Exists(directory))
            System.IO.Directory.Delete(directory, recursive: true);
    }

    private GraphJournalValue Externalize(string directory, GraphJournalValue value)
    {
        if (value.ContentReference is not null)
            return value;
        var json = value.ToJson();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(json, GraphJournalJsonSerializerContext.Default.JsonElement);
        if (bytes.Length <= InlineValueLimitBytes)
            return GraphJournalValue.FromJson(json);
        var reference = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var content = Path.Combine(directory, ContentDirectory);
        System.IO.Directory.CreateDirectory(content);
        var path = Path.Combine(content, $"{reference}.json");
        if (!File.Exists(path))
        {
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }

        return GraphJournalValue.FromReference(reference);
    }

    private static GraphJournalValue Resolve(string directory, GraphJournalValue value)
    {
        if (value.ContentReference is not { } reference)
            return value;
        var path = Path.Combine(directory, ContentDirectory, $"{reference}.json");
        var bytes = File.ReadAllBytes(path);
        using var document = JsonDocument.Parse(bytes);
        return GraphJournalValue.FromJson(document.RootElement);
    }

    // Lets a running execution append while the file is read: on Windows a reader that does not share writing cannot open
    // a file that is being appended to, and keeps the append from opening it.
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static async Task<ExecutionStartedEntry?> FirstAsync(string path, CancellationToken ct)
    {
        using var reader = new StreamReader(OpenShared(path));
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(line)
            ? null
            : JsonSerializer.Deserialize(line, GraphJournalJsonSerializerContext.Default.GraphJournalEntry) as ExecutionStartedEntry;
    }

    // Whole lines only: a line without its newline is being written, or is what a crash left, and the next append replaces it.
    private static async Task<List<string>> ReadLinesAsync(string path, CancellationToken ct)
    {
        using var reader = new StreamReader(OpenShared(path), Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        var end = text.LastIndexOf('\n');
        return end < 0
            ? []
            : text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    // Counts whole lines and reads the last. Only an append, which holds the lock, may cut off a half-written line: to
    // anyone else it can be a line that is being written.
    private static (long Length, GraphJournalEntry? Last) Scan(string path, bool cutHalfWrittenLine)
    {
        if (!File.Exists(path))
            return (0, null);
        byte[] bytes;
        using (var stream = OpenShared(path))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }

        var end = Array.LastIndexOf(bytes, (byte)'\n');
        if (cutHalfWrittenLine && end + 1 < bytes.Length)
        {
            using var truncating = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            truncating.SetLength(end + 1);
        }

        if (end < 0)
            return (0, null);
        long length = 0;
        for (var index = 0; index <= end; index++)
        {
            if (bytes[index] == (byte)'\n')
                length++;
        }

        var start = end == 0 ? 0 : Array.LastIndexOf(bytes, (byte)'\n', end - 1) + 1;
        var last = JsonSerializer.Deserialize(
            bytes.AsSpan(start, end - start), GraphJournalJsonSerializerContext.Default.GraphJournalEntry);
        return (length, last);
    }

    private static GraphJournalClaim? ReadClaim(string directory)
    {
        var path = Path.Combine(directory, ClaimFile);
        return File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), GraphJournalJsonSerializerContext.Default.GraphJournalClaim)
            : null;
    }

    private static void WriteClaim(string directory, GraphJournalClaim claim)
    {
        var path = Path.Combine(directory, ClaimFile);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(claim, GraphJournalJsonSerializerContext.Default.GraphJournalClaim));
        File.Move(temporary, path, overwrite: true);
    }

    // Held across processes: the lock file is opened for exclusive use.
    private static async Task<IDisposable> LockAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, LockFile);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waiting.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }
    }
}
