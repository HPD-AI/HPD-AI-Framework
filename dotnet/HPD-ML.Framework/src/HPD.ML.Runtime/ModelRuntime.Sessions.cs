namespace HPD.ML.Runtime;

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed partial class ModelRuntime
{
    private readonly Dictionary<(string Model, string Operation, string Key), Session> _sessions = [];
    private readonly SemaphoreSlim _opening = new(1, 1);

    /// <summary>The bytes of the states of the sessions in memory. The gate guards it.</summary>
    private long _sessionBytes;

    /// <summary>How many sessions are in memory.</summary>
    public int Sessions
    {
        get
        {
            lock (_gate)
                return _sessions.Count;
        }
    }

    internal async Task<RuntimeSession> OpenAsync(string name, string operation, string? key, CancellationToken ct)
    {
        key ??= RandomNumberGenerator.GetHexString(32, lowercase: true);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        // Says now, not at the first push, if there is nothing to keep a session of. A new session takes its version by
        // its key, and keeps it.
        string version = await CallAsync(name, operation, served => Pick(served, key), (entry, model, _) =>
        {
            model.OpenSession(operation);
            return Task.FromResult(entry.Version);
        }, ct).ConfigureAwait(false);

        var session = await HoldAsync(name, operation, key, version, ct).ConfigureAwait(false);
        Release(session);
        return new(this, name, operation, key);
    }

    /// <summary>A session that was opened before, whether or not it is in memory now.</summary>
    internal async Task<RuntimeSession> SessionAsync(string name, string operation, string key, CancellationToken ct)
    {
        var session = await HoldAsync(name, operation, key, create: null, ct).ConfigureAwait(false);
        Release(session);
        return new(this, name, operation, key);
    }

    internal async Task<ModelAnswer> PushAsync(
        RuntimeSession handle, IDataHandle rows, Dictionary<string, object>? settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        settings = settings is null ? null : new(settings);
        var session = await HoldAsync(handle.Model, handle.Operation, handle.Key, create: null, ct).ConfigureAwait(false);
        try
        {
            // Its place in the order is taken before anything else is waited for.
            using var turn = await session.TurnAsync(_gate, ct).ConfigureAwait(false);
            if (session.Ended)
                throw NotFound(handle);

            Entry Began(Served served)
                => served.All.FirstOrDefault(e => e.Version == session.Version && e.Role != ModelRole.Shadow)
                    ?? throw new SessionVersionException(
                        $"Session '{handle.Key}' began with another version of model '{handle.Model}'. Delete it and begin again.");

            return await CallAsync(handle.Model, handle.Operation, Began, async (entry, model, tags) =>
            {
                var (answer, state) = await Task.Run(() => Push(entry, model, session, handle.Operation, rows, settings, tags, ct), ct)
                    .ConfigureAwait(false);
                try
                {
                    if (_options.StateStore is { } store)
                        await store.WriteAsync(handle.Model, handle.Operation, handle.Key, Stored(entry.Version, state), ct)
                            .ConfigureAwait(false);
                }
                catch
                {
                    answer.Dispose();
                    throw;
                }
                lock (_gate)
                {
                    if (_sessions.TryGetValue(session.Id, out var current) && current == session)
                        _sessionBytes += state.Length - (session.State?.Length ?? 0);
                    session.State = state;
                }

                return answer;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            Release(session);
        }
    }

    private (ModelAnswer, byte[]) Push(
        Entry entry, IModel model, Session session, string operation, IDataHandle rows,
        Dictionary<string, object>? settings, System.Diagnostics.TagList tags, CancellationToken ct)
    {
        long started = _options.Time.GetTimestamp();
        var asked = InvokeExtensions.Checked(model, operation, rows.Schema, settings).Operation;
        using var inputs = Inputs(rows, asked, ct);
        var state = model.OpenSession(operation);
        if (session.State is { } saved)
            state.Restore(saved);
        var given = state.Push(inputs, settings, ct);
        try
        {
            if (operation == ModelContract.Predict)
                entry.Drift?.Add(inputs, given);
            _metrics.Answered(tags, inputs.RowCount ?? 0, _options.Time.GetElapsedTime(started));
            return (new(given, entry.Version), state.Save());
        }
        catch
        {
            given.Dispose();
            throw;
        }
    }

    internal async Task<bool> DeleteAsync(RuntimeSession handle, CancellationToken ct)
    {
        Session session;
        try
        {
            // A model that is not served any more has no session in memory, but may have one in the store.
            session = await HoldAsync(handle.Model, handle.Operation, handle.Key, create: null, ct).ConfigureAwait(false);
        }
        catch (SessionNotFoundException)
        {
            return false;
        }

        try
        {
            using var turn = await session.TurnAsync(_gate, ct).ConfigureAwait(false);
            if (session.Ended)
                return false;
            if (_options.StateStore is { } store)
                await store.RemoveAsync(handle.Model, handle.Operation, handle.Key, ct).ConfigureAwait(false);
            lock (_gate)
            {
                session.Ended = true;
                Drop(session);
            }

            return true;
        }
        finally
        {
            Release(session);
        }
    }

    /// <summary>The session in memory, brought from the store if need be. It stays until it is released.</summary>
    /// <param name="create">The version that a session begins with if there is none, or null to not begin one.</param>
    private async Task<Session> HoldAsync(string name, string operation, string key, string? create, CancellationToken ct)
    {
        var id = (name, operation, key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(id, out var there))
            {
                there.Held++;
                return there;
            }
        }

        // One at a time, so that no state that was read before a newer one was written takes its place.
        await _opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
                if (_sessions.TryGetValue(id, out var there))
                {
                    there.Held++;
                    return there;
                }

            var stored = _options.StateStore is { } store
                ? await store.ReadAsync(name, operation, key, ct).ConfigureAwait(false)
                : null;
            Session session;
            if (stored is not null)
            {
                var (version, state) = Unstored(stored);
                session = new(id, version) { State = state };
            }
            else if (create is not null)
            {
                session = new(id, create);
                if (_options.StateStore is { } empty)
                    await empty.WriteAsync(name, operation, key, Stored(create, null), ct).ConfigureAwait(false);
            }
            else
            {
                throw new SessionNotFoundException($"There is no session '{key}' of '{operation}' of model '{name}'.");
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                MakeSessionRoom();
                _sessions[id] = session;
                _sessionBytes += session.State?.Length ?? 0;
                session.Held++;
                session.LastUsed = _options.Time.GetTimestamp();
                return session;
            }
        }
        finally
        {
            _opening.Release();
        }
    }

    private static SessionNotFoundException NotFound(RuntimeSession handle)
        => new($"There is no session '{handle.Key}' of '{handle.Operation}' of model '{handle.Model}'.");

    private void Release(Session session)
    {
        lock (_gate)
        {
            session.Held--;
            session.LastUsed = _options.Time.GetTimestamp();
        }
    }

    /// <summary>With a store, the session used longest ago makes way, since it can come back. The gate is held.</summary>
    private void MakeSessionRoom()
    {
        if (_sessions.Count < _options.MaxSessions)
            return;
        var oldest = _options.StateStore is null
            ? null
            : _sessions.Values.Where(s => s.Held == 0).MinBy(s => s.LastUsed);
        Drop(oldest ?? throw new ModelBusyException(
            $"There are {_sessions.Count} sessions, which is as many as there may be ({nameof(ModelRuntimeOptions.MaxSessions)})."));
    }

    private void Drop(Session session)
    {
        if (_sessions.TryGetValue(session.Id, out var current) && current == session)
        {
            _sessions.Remove(session.Id);
            _sessionBytes -= session.State?.Length ?? 0;
        }
    }

    private void DropIdleSessions()
    {
        if (_options.SessionIdle is not { } idle)
            return;
        foreach (var session in _sessions.Values
            .Where(s => s.Held == 0 && _options.Time.GetElapsedTime(s.LastUsed) >= idle).ToList())
            Drop(session);
    }

    private static byte[] Stored(string version, byte[]? state)
    {
        var name = Encoding.ASCII.GetBytes(version);
        var stored = new byte[5 + name.Length + (state?.Length ?? 0)];
        stored[0] = (byte)(state is null ? 0 : 1);
        BinaryPrimitives.WriteInt32LittleEndian(stored.AsSpan(1), name.Length);
        name.CopyTo(stored, 5);
        state?.CopyTo(stored, 5 + name.Length);
        return stored;
    }

    private static (string Version, byte[]? State) Unstored(byte[] stored)
    {
        if (stored.Length < 5 || stored[0] > 1
            || BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(1)) is var length && (length < 0 || length > stored.Length - 5))
            throw new InvalidOperationException("The stored session is damaged.");
        return (Encoding.ASCII.GetString(stored, 5, length), stored[0] == 0 ? null : stored[(5 + length)..]);
    }

    private sealed class Session((string Model, string Operation, string Key) id, string version)
    {
        private Task _last = Task.CompletedTask;

        public (string Model, string Operation, string Key) Id { get; } = id;
        public string Version { get; } = version;
        public byte[]? State;
        public bool Ended;
        public int Held;
        public long LastUsed;

        /// <summary>Waits for those that came before. Disposing of what it gives lets the next one go.</summary>
        public async Task<IDisposable> TurnAsync(Lock gate, CancellationToken ct)
        {
            Task before;
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
                (before, _last) = (_last, mine.Task);
            try
            {
                await before.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Those behind still wait for those before.
                _ = before.ContinueWith(_ => mine.SetResult(), TaskScheduler.Default);
                throw;
            }

            return new Turned(mine);
        }

        private sealed class Turned(TaskCompletionSource mine) : IDisposable
        {
            public void Dispose() => mine.TrySetResult();
        }
    }
}
