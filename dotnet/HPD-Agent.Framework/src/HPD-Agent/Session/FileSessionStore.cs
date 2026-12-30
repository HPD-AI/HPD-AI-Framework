using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Serialization;
using HPD.Agent.Permissions;

namespace HPD.Agent;

public sealed record FileSessionStoreOptions(
    int SegmentEventCapacity = 1024,
    bool FlushToDiskOnCommit = true);

public sealed record FileSessionStoreDiagnostics(
    long SegmentReadCount,
    long SegmentBytesRead,
    long EventDecodeCount,
    long ObservationWaitCount);

/// <summary>
/// Segmented, append-oriented local-file implementation of the canonical thread journal.
/// This is a new storage format; it does not read the removed JsonSessionStore layout.
/// </summary>
public sealed class FileSessionStore : ISessionStore, IThreadDeltaStore
{
    /// <inheritdoc />
    public StorePersistenceCapability PersistenceCapability =>
        StorePersistenceCapability.RestartDurable;

    private const string DescriptorSchema = "hpd.agent.thread-descriptor";
    private const int DescriptorVersion = 3;

    private readonly string _basePath;
    private readonly FileSessionStoreOptions _options;
    private readonly ConcurrentDictionary<ThreadKey, ThreadRuntime> _runtimes = new();
    private readonly ConcurrentDictionary<ThreadKey, byte> _recoveredPendingDeltas = new();
    private readonly ConcurrentDictionary<ThreadKey, SemaphoreSlim> _pendingRecoveryGates = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);
    private long _segmentReadCount;
    private long _segmentBytesRead;
    private long _eventDecodeCount;
    private long _observationWaitCount;

    /// <inheritdoc />
    public AgentEventCodec EventCodec { get; }

    /// <inheritdoc />
    public async ValueTask StageThreadDeltaAsync(
        ThreadKey thread,
        AgentEvent delta,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        await EnsurePendingDeltasRecoveredAsync(thread, cancellationToken).ConfigureAwait(false);
        _ = GetPendingIdentity(delta);
        var path = GetPendingDeltaPath(thread, delta);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        EventCodec.RequireDurable(delta);
        var frame = EventCodec.Serialize(delta with { ThreadSequenceNumber = 0 }) + "\n";
        var bytes = Encoding.UTF8.GetBytes(frame);
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024, true);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (_options.FlushToDiskOnCommit)
            stream.Flush(true);
    }

    /// <inheritdoc />
    public async ValueTask<ThreadEventAppendResult> FinalizeThreadDeltasAsync(
        ThreadKey thread,
        AgentEvent messageEnd,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        var path = GetPendingDeltaPath(thread, messageEnd);
        var deltas = await ReadPendingDeltasAsync(thread, path, cancellationToken).ConfigureAwait(false);
        var events = ThreadDeltaCoalescer.Coalesce(deltas, messageEnd);
        var result = await AppendThreadEventsAsync(thread, events, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (File.Exists(path))
            File.Delete(path);
        DeletePendingDirectoryIfEmpty(thread);
        return result;
    }

    /// <inheritdoc />
    public async ValueTask RecoverThreadDeltasAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(GetThreadPath(thread), "pending-deltas");
        if (!Directory.Exists(directory))
            return;

        foreach (var path in Directory.EnumerateFiles(directory, "*.events").OrderBy(static path => path, StringComparer.Ordinal))
        {
            var deltas = await ReadPendingDeltasAsync(thread, path, cancellationToken).ConfigureAwait(false);
            if (deltas.Count == 0)
            {
                File.Delete(path);
                continue;
            }

            var first = deltas[0];
            if (await JournalContainsEventIdAsync(thread, first.EventId, cancellationToken).ConfigureAwait(false))
            {
                File.Delete(path);
                continue;
            }

            AgentEvent messageEnd = first switch
            {
                TextDeltaEvent text => new TextMessageEndEvent(text.MessageId) { MessageTurnId = text.MessageTurnId },
                ReasoningDeltaEvent reasoning => new ReasoningMessageEndEvent(reasoning.MessageId) { MessageTurnId = reasoning.MessageTurnId },
                _ => throw new InvalidDataException($"Pending delta file '{path}' contains an unsupported event.")
            };
            messageEnd = messageEnd with
            {
                EventId = $"{first.EventId}-recovered-end",
                SessionId = first.SessionId,
                ThreadId = first.ThreadId,
                Metadata = first.Metadata,
                TraceId = first.TraceId,
                SpanId = first.SpanId,
                ParentSpanId = first.ParentSpanId,
                ThreadExecutionId = first.ThreadExecutionId
            };
            await AppendThreadEventsAsync(
                thread,
                ThreadDeltaCoalescer.Coalesce(deltas, messageEnd),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            File.Delete(path);
        }
        DeletePendingDirectoryIfEmpty(thread);
    }

    private async ValueTask<bool> JournalContainsEventIdAsync(
        ThreadKey thread,
        string eventId,
        CancellationToken cancellationToken)
    {
        var path = GetIndexPath(thread);
        if (!File.Exists(path))
            return false;
        foreach (var line in await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false))
        {
            var parts = line.Split('\t');
            if (parts.Length >= 2 && StringComparer.Ordinal.Equals(parts[1], eventId))
                return true;
        }
        return false;
    }

    private async ValueTask EnsurePendingDeltasRecoveredAsync(
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        if (_recoveredPendingDeltas.ContainsKey(thread))
            return;
        var gate = _pendingRecoveryGates.GetOrAdd(thread, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_recoveredPendingDeltas.ContainsKey(thread))
                return;
            await RecoverThreadDeltasAsync(thread, cancellationToken).ConfigureAwait(false);
            _recoveredPendingDeltas.TryAdd(thread, 0);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<IReadOnlyList<AgentEvent>> ReadPendingDeltasAsync(
        ThreadKey thread,
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return [];
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (bytes.Length > 0 && bytes[^1] != (byte)'\n')
        {
            var lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
            await using var repair = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            repair.SetLength(lastNewline + 1L);
            repair.Flush(_options.FlushToDiskOnCommit);
            bytes = bytes.AsSpan(0, lastNewline + 1).ToArray();
        }

        var events = new List<AgentEvent>();
        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            events.Add(DeserializeDurableEvent(line, thread, 0));
        }
        return events;
    }

    private string GetPendingDeltaPath(ThreadKey thread, AgentEvent evt)
    {
        var (messageId, kind) = GetPendingIdentity(evt);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messageId))).ToLowerInvariant();
        return Path.Combine(GetThreadPath(thread), "pending-deltas", $"{key}.{kind}.events");
    }

    private static (string MessageId, string Kind) GetPendingIdentity(AgentEvent evt) => evt switch
    {
        TextDeltaEvent delta => (delta.MessageId, "text"),
        TextMessageEndEvent end => (end.MessageId, "text"),
        ReasoningDeltaEvent delta => (delta.MessageId, "reasoning"),
        ReasoningMessageEndEvent end => (end.MessageId, "reasoning"),
        _ => throw new ArgumentException("Event is not a supported delta or message boundary.", nameof(evt))
    };

    private void DeletePendingDirectoryIfEmpty(ThreadKey thread)
    {
        var directory = Path.Combine(GetThreadPath(thread), "pending-deltas");
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private readonly ILogger<FileSessionStore>? _logger;
    private readonly ConcurrentDictionary<string, byte> _reportedUnrecognized = new(StringComparer.Ordinal);

    public FileSessionStore(
        string basePath,
        AgentEventCodec eventCodec,
        FileSessionStoreOptions? options = null,
        ILogger<FileSessionStore>? logger = null)
    {
        _logger = logger;
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        EventCodec = eventCodec ?? throw new ArgumentNullException(nameof(eventCodec));
        _options = options ?? new FileSessionStoreOptions();
        if (_options.SegmentEventCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "SegmentEventCapacity must be positive.");
        _basePath = Path.GetFullPath(basePath);
        Directory.CreateDirectory(GetSessionsPath());
    }

    public FileSessionStoreDiagnostics GetDiagnostics() => new(
        Interlocked.Read(ref _segmentReadCount),
        Interlocked.Read(ref _segmentBytesRead),
        Interlocked.Read(ref _eventDecodeCount),
        Interlocked.Read(ref _observationWaitCount));

    public async Task<Session?> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var path = GetSessionMetadataPath(sessionId);
        // An unknown id gets no gate. A known one isn't looked up here: on Windows that can get in the way of a save.
        if (!_sessionGates.ContainsKey(sessionId) && !File.Exists(path))
            return null;
        // A save replaces the file, and Windows refuses that while the file is read, and a read meanwhile.
        var gate = _sessionGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16 * 1024, true);
            return await JsonSerializer.DeserializeAsync(stream, SessionJsonContext.Combined.Session, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveSessionAsync(Session session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var gate = _sessionGates.GetOrAdd(session.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(session, SessionJsonContext.Combined.Session);
            await WriteAtomicallyAsync(GetSessionMetadataPath(session.Id), json, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryCreateSessionAsync(
        Session session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var gate = _sessionGates.GetOrAdd(session.Id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionMetadataPath(session.Id);
            if (File.Exists(path))
                return false;

            var json = JsonSerializer.Serialize(session, SessionJsonContext.Combined.Session);
            await WriteAtomicallyAsync(path, json, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThreadExecutionStart> ListExecutionStartsAsync(
        ThreadExecutionQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.AgentId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.MaxCount);
        // Every thread directory counts, as in memory: a start belongs to its thread, not to a session record.
        var sessionsPath = GetSessionsPath();
        IEnumerable<string> sessionIds = query.SessionId is { } sessionId
            ? [sessionId]
            : Directory.Exists(sessionsPath)
                ? Directory.EnumerateDirectories(sessionsPath).Select(static path => Path.GetFileName(path)!)
                : [];
        var starts = new List<ThreadExecutionStart>();
        foreach (var session in sessionIds)
        {
            foreach (var key in EnumerateThreadKeys(session))
            {
                cancellationToken.ThrowIfCancellationRequested();
                starts.AddRange(await GetRuntime(key).GetExecutionStartsAsync(query.AgentId, cancellationToken)
                    .ConfigureAwait(false));
            }
        }
        foreach (var start in starts.OrderByDescending(static start => start.StartedAt).Take(query.MaxCount))
            yield return start;
    }

    /// <summary>The keys of the session's threads that have a descriptor on disk, in path order.</summary>
    private IEnumerable<ThreadKey> EnumerateThreadKeys(string sessionId)
    {
        var root = GetThreadsPath(sessionId);
        if (!Directory.Exists(root))
            yield break;
        foreach (var descriptorPath in Directory
                     .EnumerateFiles(root, "thread.descriptor.json", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var threadId = Path.GetRelativePath(root, Path.GetDirectoryName(descriptorPath)!)
                .Replace(Path.DirectorySeparatorChar, '/')
                .Replace(Path.AltDirectorySeparatorChar, '/');
            yield return new ThreadKey(sessionId, threadId);
        }
    }

    public async Task<List<string>> ListSessionIdsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetSessionsPath();
        var candidates = !Directory.Exists(path)
            ? []
            : Directory.EnumerateDirectories(path).Select(Path.GetFileName).Where(name => name is not null).Cast<string>().ToList();
        var visible = new List<string>();
        foreach (var sessionId in candidates)
            if (await LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not null)
                visible.Add(sessionId);
        return visible;
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var gate = _sessionGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var (key, runtime) in _runtimes.Where(pair => pair.Key.SessionId == sessionId))
            {
                if (_runtimes.TryRemove(key, out _))
                    await runtime.MarkDeletedAsync(cancellationToken).ConfigureAwait(false);
            }

            var path = GetSessionPath(sessionId);
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<InputReceiptRecording> RecordInputReceiptAsync(
        string sessionId,
        InputReceipt receipt,
        InputReceiptRetention retention,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var gate = _sessionGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetInputReceiptsPath(sessionId);
            InputReceipt[] stored = [];
            if (File.Exists(path))
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, true);
                stored = await JsonSerializer.DeserializeAsync(stream, SessionJsonContext.Combined.InputReceiptArray, cancellationToken)
                    .ConfigureAwait(false) ?? [];
            }
            var log = new InputReceiptLog(stored);
            var recording = log.Record(receipt, retention);
            if (recording.Recorded)
            {
                var json = JsonSerializer.Serialize(log.Receipts.ToArray(), SessionJsonContext.Combined.InputReceiptArray);
                await WriteAtomicallyAsync(path, json, cancellationToken).ConfigureAwait(false);
            }
            return recording;
        }
        finally
        {
            gate.Release();
        }
    }

    public ValueTask<ThreadEventAppendResult> AppendThreadEventsAsync(
        ThreadKey thread,
        IReadOnlyList<AgentEvent> events,
        ThreadAppendCondition condition = default,
        CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
            throw new ArgumentException("At least one event is required.", nameof(events));
        var proposed = events.Select(evt => ThreadEventValidation.PrepareForAppend(thread.SessionId, thread.ThreadId, evt)).ToArray();
        return GetRuntime(thread).AppendAsync(proposed, condition, cancellationToken);
    }

    public async ValueTask<ThreadDescriptor?> GetThreadAsync(ThreadKey thread, CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        if (!ThreadExists(thread))
            return null;
        await EnsurePendingDeltasRecoveredAsync(thread, cancellationToken).ConfigureAwait(false);
        var descriptor = await GetRuntime(thread).GetDescriptorAsync(cancellationToken).ConfigureAwait(false);
        return descriptor is not null &&
            await ThreadForkVisibility.IsVisibleAsync(this, descriptor, cancellationToken).ConfigureAwait(false)
                ? descriptor
                : null;
    }

    public async IAsyncEnumerable<ThreadDescriptor> ListThreadsAsync(
        string sessionId,
        ThreadListRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(request));
        var count = 0;
        foreach (var key in EnumerateThreadKeys(sessionId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = await GetRuntime(key).GetDescriptorAsync(cancellationToken).ConfigureAwait(false);
            if (descriptor is not null && descriptor.Key != key)
                continue;
            if (descriptor is null ||
                !await ThreadForkVisibility.IsVisibleAsync(this, descriptor, cancellationToken).ConfigureAwait(false))
                continue;
            yield return descriptor;
            if (++count >= request.MaxCount)
                yield break;
        }
    }

    public async ValueTask<ThreadEventHead?> GetThreadEventHeadAsync(ThreadKey thread, CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        if (!ThreadExists(thread))
            return null;
        await EnsurePendingDeltasRecoveredAsync(thread, cancellationToken).ConfigureAwait(false);
        return await GetRuntime(thread).GetHeadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ThreadEventBatch> ReadThreadEventsAsync(
        ThreadKey thread,
        ThreadEventReadRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ValidateReadRequest(request);
        if (!ThreadExists(thread))
            yield break;
        await EnsurePendingDeltasRecoveredAsync(thread, cancellationToken).ConfigureAwait(false);

        var runtime = GetRuntime(thread);
        var boundary = await runtime.CaptureReadBoundaryAsync(request.After, request.Through, cancellationToken).ConfigureAwait(false);
        if (boundary is null)
            yield break;

        var pending = new List<AgentEvent>(request.MaxBatchEventCount);
        foreach (var segment in boundary.Segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (segment.LastSequence <= request.After.SequenceNumber || segment.FirstSequence > boundary.Through)
                continue;

            await foreach (var evt in ReadSegmentEventsAsync(thread, segment, cancellationToken).ConfigureAwait(false))
            {
                if (evt.ThreadSequenceNumber <= request.After.SequenceNumber || evt.ThreadSequenceNumber > boundary.Through)
                    continue;
                pending.Add(evt);
                if (pending.Count == request.MaxBatchEventCount)
                {
                    yield return ToBatch(pending);
                    pending = new List<AgentEvent>(request.MaxBatchEventCount);
                }
            }
        }

        if (pending.Count > 0)
            yield return ToBatch(pending);
    }

    public async IAsyncEnumerable<ThreadEventBatch> ObserveThreadEventsAsync(
        ThreadKey thread,
        ThreadJournalCursor after,
        ThreadObservationOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateThreadKey(thread);
        ArgumentNullException.ThrowIfNull(options);
        if (after.SequenceNumber < 0)
            throw new ArgumentOutOfRangeException(nameof(after));
        if (options.MaxBatchEventCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (!ThreadExists(thread))
            yield break;
        await EnsurePendingDeltasRecoveredAsync(thread, cancellationToken).ConfigureAwait(false);

        var runtime = GetRuntime(thread);
        var cursor = after;
        while (true)
        {
            var observation = await runtime.CaptureObservationAsync(cursor, cancellationToken).ConfigureAwait(false);
            if (observation.Head.SequenceNumber > cursor.SequenceNumber)
            {
                await foreach (var batch in ReadThreadEventsAsync(
                    thread,
                    new ThreadEventReadRequest(cursor, observation.Head.SequenceNumber, options.MaxBatchEventCount),
                    cancellationToken).ConfigureAwait(false))
                {
                    yield return batch;
                    cursor = new ThreadJournalCursor(batch.LastThreadSequenceNumber);
                }
                continue;
            }

            Interlocked.Increment(ref _observationWaitCount);
            await observation.CommitSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DeleteThreadAsync(string sessionId, string threadId, CancellationToken cancellationToken = default)
    {
        var key = new ThreadKey(sessionId, threadId);
        if (_runtimes.TryRemove(key, out var runtime))
            await runtime.MarkDeletedAsync(cancellationToken).ConfigureAwait(false);
        var path = GetThreadPath(key);
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }

    public async Task<int> DeleteInactiveSessionsAsync(
        TimeSpan inactivityThreshold, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow - inactivityThreshold;
        var root = GetSessionsPath();
        if (!Directory.Exists(root))
            return 0;
        var ids = Directory.EnumerateDirectories(root)
            .Where(path => Directory.GetLastWriteTimeUtc(path) < cutoff)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .ToArray();
        if (!dryRun)
        {
            foreach (var id in ids)
                await DeleteSessionAsync(id, cancellationToken).ConfigureAwait(false);
        }
        return ids.Length;
    }

    private ThreadRuntime GetRuntime(ThreadKey key)
        => _runtimes.GetOrAdd(key, thread => new ThreadRuntime(this, thread));

    private bool ThreadExists(ThreadKey key)
        => Directory.Exists(GetThreadPath(key));

    private string GetSessionsPath() => Path.Combine(_basePath, "sessions");

    /// <summary>Where ToolGraph keeps the execution journals of the plans that run as background operations (beside the sessions, never inside them).</summary>
    internal string ToolGraphJournalDirectory => Path.Combine(_basePath, "toolgraph");
    private string GetSessionPath(string sessionId) =>
        Path.Combine(GetSessionsPath(), StoragePathSegment.ValidateSegment(sessionId, nameof(sessionId)));
    private string GetSessionMetadataPath(string sessionId) => Path.Combine(GetSessionPath(sessionId), "session.meta.json");
    private string GetInputReceiptsPath(string sessionId) => Path.Combine(GetSessionPath(sessionId), "input-receipts.json");
    private string GetThreadsPath(string sessionId) => Path.Combine(GetSessionPath(sessionId), "threads");

    private string GetThreadPath(ThreadKey key) =>
        Path.Combine(
            GetThreadsPath(key.SessionId),
            StoragePathSegment.ValidateRelativePath(key.ThreadId, nameof(key)));
    private string GetJournalPath(ThreadKey key) => Path.Combine(GetThreadPath(key), "journal");
    private string GetDescriptorPath(ThreadKey key) => Path.Combine(GetThreadPath(key), "thread.descriptor.json");
    private string GetIndexPath(ThreadKey key) => Path.Combine(GetThreadPath(key), "journal.index");
    private string GetSegmentPath(ThreadKey key, long start) => Path.Combine(GetJournalPath(key), $"segment-{start:D20}.events");

    private static ThreadEventBatch ToBatch(List<AgentEvent> events)
        => new(events.ToArray(), events[0].ThreadSequenceNumber, events[^1].ThreadSequenceNumber);

    private async IAsyncEnumerable<AgentEvent> ReadSegmentEventsAsync(
        ThreadKey thread,
        SegmentSnapshot segment,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(segment.Path))
            throw new InvalidDataException($"Journal segment '{segment.Path}' is missing.");
        // The committed boundary was captured before opening the file. Allow
        // concurrent appends and read only the bytes covered by that boundary.
        var bytes = new byte[checked((int)segment.Length)];
        await using (var stream = new FileStream(
            segment.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16 * 1024, true))
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        Interlocked.Increment(ref _segmentReadCount);
        Interlocked.Add(ref _segmentBytesRead, bytes.LongLength);
        var length = bytes.Length;
        var start = 0;
        for (var index = 0; index < length; index++)
        {
            if (bytes[index] != (byte)'\n')
                continue;
            if (index > start)
            {
                var frame = DeserializeFrame(bytes.AsSpan(start, index - start), thread, segment.FirstSequence);
                Interlocked.Add(ref _eventDecodeCount, frame.Count);
                foreach (var evt in frame)
                    yield return evt;
            }
            start = index + 1;
        }
        if (start < length)
            throw new InvalidDataException($"Journal segment '{segment.Path}' ends with an incomplete committed frame.");
    }

    private async Task WriteAtomicallyAsync(string path, string content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            AtomicFile.TryDelete(temp);
            throw;
        }
        await AtomicFile.ReplaceAsync(temp, path, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<AgentEvent> DeserializeFrame(
        ReadOnlySpan<byte> bytes,
        ThreadKey thread,
        long firstSequence)
    {
        using var document = JsonDocument.Parse(bytes.ToArray());
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Journal frame must be a JSON array.");
        var events = new List<AgentEvent>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var sequence = element.TryGetProperty("threadSequenceNumber", out var sequenceProperty) &&
                sequenceProperty.TryGetInt64(out var persistedSequence)
                ? persistedSequence
                : firstSequence + events.Count;
            events.Add(DeserializeDurableEvent(element.GetRawText(), thread, sequence));
        }
        return events;
    }

    private AgentEvent DeserializeDurableEvent(string json, ThreadKey thread, long sequence)
    {
        var value = EventCodec.DeserializeStoredEvent(json);
        if (value is UnrecognizedAgentEvent unrecognized &&
            _reportedUnrecognized.TryAdd(unrecognized.Discriminator, 0))
        {
            _logger?.LogWarning(
                "Agent event '{Discriminator}' could not be decoded at session '{SessionId}', thread '{ThreadId}', sequence {Sequence}. " +
                "It is kept in the journal and has no effect on messages or thread state. {Reason}",
                unrecognized.Discriminator, thread.SessionId, thread.ThreadId, sequence,
                unrecognized.DecodeError ?? "The discriminator is not registered.");
        }
        return value;
    }

    private string SerializeFrame(IEnumerable<AgentEvent> events) =>
        "[" + string.Join(',', events.Select(evt => EventCodec.Serialize(evt))) + "]\n";

    private static void ValidateThreadKey(ThreadKey key)
    {
        StoragePathSegment.ValidateSegment(key.SessionId, nameof(key));
        StoragePathSegment.ValidateRelativePath(key.ThreadId, nameof(key));
    }

    private static void ValidateReadRequest(ThreadEventReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.After.SequenceNumber < 0 || request.MaxBatchEventCount <= 0 || request.Through is long through && through < request.After.SequenceNumber)
            throw new ArgumentOutOfRangeException(nameof(request));
    }

    private sealed class ThreadRuntime
    {
        private readonly FileSessionStore _store;
        private readonly ThreadKey _key;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly HashSet<string> _eventIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _messageIds = new(StringComparer.Ordinal);
        private readonly List<ThreadExecutionStart> _executionStarts = [];
        private TaskCompletionSource _commitSignal = NewSignal();
        private FileThreadDescriptorState? _state;
        private bool _initialized;
        private bool _deleted;

        public ThreadRuntime(FileSessionStore store, ThreadKey key)
        {
            _store = store;
            _key = key;
        }

        public async ValueTask<ThreadEventAppendResult> AppendAsync(
            IReadOnlyList<AgentEvent> proposed,
            ThreadAppendCondition condition,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource signal;
            ThreadEventAppendResult result;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDeleted();
                var head = _state?.Descriptor.Head ?? 0;
                var current = new ThreadJournalCursor(head);
                if (condition.ExpectedCursor is ThreadJournalCursor expected && expected != current)
                    throw new ThreadAppendConflictException(_key, expected, current);
                var duplicate = proposed.FirstOrDefault(evt => _eventIds.Contains(evt.EventId));
                if (duplicate is not null || proposed.Select(evt => evt.EventId).Distinct(StringComparer.Ordinal).Count() != proposed.Count)
                    throw new InvalidOperationException("Thread journal append contains an already committed or duplicate EventId.");

                var committed = proposed.Select((evt, index) => evt with { ThreadSequenceNumber = head + index + 1 }).ToArray();
                var segmentStart = _state?.CurrentSegmentStart ?? 1;
                var segmentCount = _state?.CurrentSegmentEventCount ?? 0;
                if (segmentCount > 0 && segmentCount + committed.Length > _store._options.SegmentEventCapacity)
                {
                    segmentStart = committed[0].ThreadSequenceNumber;
                    segmentCount = 0;
                }

                var segmentPath = _store.GetSegmentPath(_key, segmentStart);
                Directory.CreateDirectory(Path.GetDirectoryName(segmentPath)!);
                foreach (var evt in committed)
                    _store.EventCodec.RequireDurable(evt);
                var frame = _store.SerializeFrame(committed);
                await AppendTextAsync(segmentPath, frame, cancellationToken).ConfigureAwait(false);

                var indexText = string.Concat(committed.Select(evt => $"{evt.ThreadSequenceNumber}\t{evt.EventId}\t{segmentStart}\n"));
                await AppendTextAsync(_store.GetIndexPath(_key), indexText, cancellationToken).ConfigureAwait(false);

                var descriptor = _state?.Descriptor;
                foreach (var evt in committed)
                {
                    _eventIds.Add(evt.EventId);
                    descriptor = ThreadDescriptorProjection.Apply(_key, descriptor, evt, evt.ThreadSequenceNumber, AddsMessage(evt));
                    if (ThreadExecutionStart.From(_key, evt) is { } start)
                        _executionStarts.Add(start);
                }
                _state = new FileThreadDescriptorState(
                    DescriptorSchema,
                    DescriptorVersion,
                    descriptor!,
                    _messageIds.ToArray(),
                    _executionStarts.ToArray(),
                    segmentStart,
                    segmentCount + committed.Length);
                await SaveStateAsync(cancellationToken).ConfigureAwait(false);

                result = new ThreadEventAppendResult(
                    committed,
                    new ThreadJournalCursor(head),
                    new ThreadJournalCursor(descriptor!.Head));
                signal = _commitSignal;
                _commitSignal = NewSignal();
            }
            finally
            {
                _gate.Release();
            }
            signal.TrySetResult();
            return result;
        }

        public async ValueTask<ThreadDescriptor?> GetDescriptorAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDeleted();
                return _state?.Descriptor;
            }
            finally { _gate.Release(); }
        }

        public async ValueTask<ThreadExecutionStart[]> GetExecutionStartsAsync(string agentId, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                return _deleted ? [] : _executionStarts.Where(start => start.AgentId == agentId).ToArray();
            }
            finally { _gate.Release(); }
        }

        public async ValueTask<ThreadEventHead?> GetHeadAsync(CancellationToken cancellationToken)
        {
            var descriptor = await GetDescriptorAsync(cancellationToken).ConfigureAwait(false);
            return descriptor is null ? null : new ThreadEventHead(descriptor.Head, descriptor.UpdatedAt);
        }

        public async ValueTask<ReadBoundary?> CaptureReadBoundaryAsync(ThreadJournalCursor after, long? through, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDeleted();
                var head = _state?.Descriptor.Head ?? 0;
                var current = new ThreadJournalCursor(head);
                if (after.SequenceNumber > head)
                    throw new ThreadCursorConflictException(_key, after, current);
                if (head == 0 || after.SequenceNumber == head)
                    return null;
                var limit = Math.Min(through ?? head, head);
                var paths = Directory.EnumerateFiles(_store.GetJournalPath(_key), "segment-*.events")
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .Select(path => new { Path = path, Start = ParseSegmentStart(path), Length = new FileInfo(path).Length })
                    .ToArray();
                var segments = new List<SegmentSnapshot>(paths.Length);
                for (var index = 0; index < paths.Length; index++)
                {
                    var last = index + 1 < paths.Length ? paths[index + 1].Start - 1 : head;
                    segments.Add(new SegmentSnapshot(paths[index].Path, paths[index].Start, last, paths[index].Length));
                }
                return new ReadBoundary(limit, segments);
            }
            finally { _gate.Release(); }
        }

        public async ValueTask<ObservationSnapshot> CaptureObservationAsync(ThreadJournalCursor after, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDeleted();
                var head = _state?.Descriptor.Head ?? 0;
                var current = new ThreadJournalCursor(head);
                if (after.SequenceNumber > head)
                    throw new ThreadCursorConflictException(_key, after, current);
                return new ObservationSnapshot(current, _commitSignal.Task);
            }
            finally { _gate.Release(); }
        }

        public async ValueTask MarkDeletedAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource signal;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _deleted = true;
                signal = _commitSignal;
                _commitSignal = NewSignal();
            }
            finally { _gate.Release(); }
            signal.TrySetException(new ThreadDeletedException(_key));
        }

        private bool AddsMessage(AgentEvent evt) =>
            ThreadDescriptorProjection.MessageId(evt) is { } id && _messageIds.Add(id);

        private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
        {
            if (_initialized)
                return;
            // A load that failed or was cancelled leaves nothing behind, and the next call loads again.
            _state = null;
            _eventIds.Clear();
            _messageIds.Clear();
            _executionStarts.Clear();
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }

        private async ValueTask LoadAsync(CancellationToken cancellationToken)
        {
            var descriptorPath = _store.GetDescriptorPath(_key);
            if (!File.Exists(descriptorPath))
            {
                if (Directory.Exists(_store.GetJournalPath(_key)) && Directory.EnumerateFiles(_store.GetJournalPath(_key), "segment-*.events").Any())
                    await RecoverAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            await using (var stream = new FileStream(descriptorPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, true))
            {
                _state = await JsonSerializer.DeserializeAsync(stream, SessionJsonContext.Combined.FileThreadDescriptorState, cancellationToken)
                    .ConfigureAwait(false) ?? throw new InvalidDataException($"Thread descriptor '{descriptorPath}' is empty.");
            }
            if (_state.Descriptor.Key != _key)
                throw new InvalidDataException($"Thread descriptor '{descriptorPath}' has conflicting scope.");
            if (_state.Schema != DescriptorSchema || _state.Version != DescriptorVersion)
            {
                await RecoverAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            foreach (var id in _state.MessageIds)
                _messageIds.Add(id);
            _executionStarts.AddRange(_state.ExecutionStarts);
            await LoadIndexAsync(cancellationToken).ConfigureAwait(false);
            if (_eventIds.Count != _state.Descriptor.Head ||
                await RepairPartialTailAndReadHeadAsync(cancellationToken).ConfigureAwait(false) != _state.Descriptor.Head)
                await RecoverAsync(cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<long> RepairPartialTailAndReadHeadAsync(CancellationToken cancellationToken)
        {
            var journalPath = _store.GetJournalPath(_key);
            if (!Directory.Exists(journalPath))
                return 0;
            var lastSegment = Directory.EnumerateFiles(journalPath, "segment-*.events")
                .OrderBy(path => path, StringComparer.Ordinal)
                .LastOrDefault();
            if (lastSegment is null)
                return 0;

            var bytes = await File.ReadAllBytesAsync(lastSegment, cancellationToken).ConfigureAwait(false);
            if (bytes.Length > 0 && bytes[^1] != (byte)'\n')
            {
                var lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
                await using var stream = new FileStream(lastSegment, FileMode.Open, FileAccess.Write, FileShare.Read);
                stream.SetLength(lastNewline + 1L);
                stream.Flush(_store._options.FlushToDiskOnCommit);
            }

            long head = 0;
            var snapshot = new SegmentSnapshot(
                lastSegment,
                ParseSegmentStart(lastSegment),
                long.MaxValue,
                new FileInfo(lastSegment).Length);
            await foreach (var evt in _store.ReadSegmentEventsAsync(_key, snapshot, cancellationToken).ConfigureAwait(false))
                head = evt.ThreadSequenceNumber;
            return head;
        }

        private async ValueTask LoadIndexAsync(CancellationToken cancellationToken)
        {
            var path = _store.GetIndexPath(_key);
            if (!File.Exists(path))
                return;
            foreach (var line in await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false))
            {
                var parts = line.Split('\t');
                if (parts.Length != 3 || !long.TryParse(parts[0], out _))
                    throw new InvalidDataException($"Journal index '{path}' contains an invalid record.");
                _eventIds.Add(parts[1]);
            }
        }

        private async ValueTask RecoverAsync(CancellationToken cancellationToken)
        {
            _eventIds.Clear();
            _messageIds.Clear();
            _executionStarts.Clear();
            ThreadDescriptor? descriptor = null;
            var index = new StringBuilder();
            long currentStart = 1;
            var currentCount = 0;
            var files = Directory.EnumerateFiles(_store.GetJournalPath(_key), "segment-*.events").OrderBy(path => path, StringComparer.Ordinal).ToArray();
            foreach (var path in files)
            {
                currentStart = ParseSegmentStart(path);
                currentCount = 0;
                var snapshot = new SegmentSnapshot(path, currentStart, long.MaxValue, new FileInfo(path).Length);
                await foreach (var evt in _store.ReadSegmentEventsAsync(_key, snapshot, cancellationToken).ConfigureAwait(false))
                {
                    var expected = (descriptor?.Head ?? 0) + 1;
                    if (evt.ThreadSequenceNumber != expected || !_eventIds.Add(evt.EventId))
                        throw new InvalidDataException($"Journal '{path}' has non-contiguous positions or duplicate EventIds.");
                    descriptor = ThreadDescriptorProjection.Apply(_key, descriptor, evt, expected, AddsMessage(evt));
                    if (ThreadExecutionStart.From(_key, evt) is { } start)
                        _executionStarts.Add(start);
                    index.Append(expected).Append('\t').Append(evt.EventId).Append('\t').Append(currentStart).Append('\n');
                    currentCount++;
                }
            }
            _state = descriptor is null ? null : new FileThreadDescriptorState(
                DescriptorSchema, DescriptorVersion, descriptor, _messageIds.ToArray(), _executionStarts.ToArray(),
                currentStart, currentCount);
            if (_state is not null)
            {
                await _store.WriteAtomicallyAsync(_store.GetIndexPath(_key), index.ToString(), cancellationToken).ConfigureAwait(false);
                await SaveStateAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async ValueTask SaveStateAsync(CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(_state, SessionJsonContext.Combined.FileThreadDescriptorState);
            await _store.WriteAtomicallyAsync(_store.GetDescriptorPath(_key), json, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask AppendTextAsync(string path, string text, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes(text);
            await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024, true);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (_store._options.FlushToDiskOnCommit)
                stream.Flush(true);
        }

        private void ThrowIfDeleted()
        {
            if (_deleted)
                throw new ThreadDeletedException(_key);
        }

        private static long ParseSegmentStart(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return long.TryParse(name.AsSpan("segment-".Length), out var start)
                ? start
                : throw new InvalidDataException($"Journal segment '{path}' has an invalid name.");
        }

        private static TaskCompletionSource NewSignal()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record SegmentSnapshot(string Path, long FirstSequence, long LastSequence, long Length);
    private sealed record ReadBoundary(long Through, IReadOnlyList<SegmentSnapshot> Segments);
    private sealed record ObservationSnapshot(ThreadJournalCursor Head, Task CommitSignal);
}
