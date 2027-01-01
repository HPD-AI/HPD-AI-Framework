namespace HPD.ML.Runtime;

using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

/// <summary>
/// Keeps saved models ready and answers calls about them: it loads them by name, replaces them while they answer, and
/// keeps them within its limits. All of its members may be used by several threads at once.
/// </summary>
/// <remarks>
/// A model that is unloaded is no longer referred to. What an engine holds outside of .NET for it is freed when .NET
/// collects the model, which may be later.
/// </remarks>
public sealed partial class ModelRuntime : IAsyncDisposable
{
    private readonly ModelRuntimeOptions _options;
    private readonly ZipSerializer _serializer;
    private readonly RuntimeMetrics _metrics;
    private readonly ITimer? _timer;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Served> _models = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _loading = new(StringComparer.Ordinal);
    private readonly List<Entry> _retired = []; // replaced or removed, but still answering
    private int _calls;
    private int _workers; // those that run groups
    private TaskCompletionSource? _drained;
    private bool _disposed;

    public ModelRuntime(ModelRuntimeOptions? options = null)
    {
        _options = options ?? new();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxRowsPerCall);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxConcurrentCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxWaiting);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxGroupRows);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.GroupAbove, TimeSpan.Zero);
        _serializer = _options.Serializer ?? new ZipSerializer();
        _metrics = new(_options.MeterFactory, () => MemoryUsed, () => Volatile.Read(ref _calls), () => Sessions, Distances);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxSessions);
        if (_options.DriftWindow is { } window)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        TimeSpan?[] idles = [_options.IdleUnload, _options.SessionIdle];
        foreach (var each in idles)
            if (each is { } set)
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(set, TimeSpan.Zero);
        if (idles.Min() is { } idle)
        {
            var often = TimeSpan.FromTicks(Math.Max(idle.Ticks / 4, TimeSpan.TicksPerMillisecond));
            _timer = _options.Time.CreateTimer(_ => UnloadIdle(), null, often, often);
        }
    }

    internal System.Diagnostics.Metrics.Meter Meter => _metrics.Meter;

    /// <summary>The limits that the runtime was made with.</summary>
    public ModelRuntimeOptions Options => _options;

    /// <summary>The model of this name.</summary>
    /// <exception cref="KeyNotFoundException">No model was loaded under the name.</exception>
    public ServedModel this[string name]
    {
        get
        {
            lock (_gate)
                Find(name);
            return new(this, name);
        }
    }

    /// <summary>The model of this name, if there is one.</summary>
    public bool TryGet(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ServedModel? model)
    {
        lock (_gate)
            model = _models.ContainsKey(name) ? new(this, name) : null;
        return model is not null;
    }

    /// <summary>Every model that the runtime serves, loaded or not.</summary>
    public IReadOnlyList<ModelInfo> Models
    {
        get
        {
            lock (_gate)
                return [.. _models.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Value.Info)];
        }
    }

    /// <summary>The bytes that the loaded models hold together, by <see cref="ModelInfo.Bytes"/>.</summary>
    public long MemoryUsed
    {
        get
        {
            lock (_gate)
                return _sessionBytes + Entries.Where(e => e.Model is not null).Concat(_retired).Sum(e => e.Bytes);
        }
    }

    private IEnumerable<Entry> Entries => _models.Values.SelectMany(served => served.All);

    /// <summary>
    /// Loads a saved model under a name. By itself it serves the calls made from now on, the calls already made finish
    /// on what they began with, and other versions of the name are dropped. With <see cref="ModelLoadOptions.Share"/> or
    /// <see cref="ModelLoadOptions.Shadow"/> it is one more version beside the serving one. If the load fails, nothing
    /// changes.
    /// </summary>
    /// <param name="name">The name that calls use.</param>
    /// <param name="path">The model file, as <c>Save</c> wrote it.</param>
    /// <param name="options">How it is loaded. Null to have it serve.</param>
    /// <param name="ct">Stops the load.</param>
    /// <returns>The model as it is served now.</returns>
    /// <exception cref="InvalidOperationException">
    /// The file is no model, or a share or shadow was given to a name that serves nothing.
    /// </exception>
    /// <exception cref="ModelContractException">It does not take and give what the serving version does.</exception>
    /// <exception cref="ModelDoesNotFitException">It does not fit in the memory limit.</exception>
    public async Task<ModelInfo> LoadAsync(
        string name, string path, ModelLoadOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= new();
        if (options.Share is { } asked && (options.Shadow || asked is not (> 0 and <= 1)))
            throw new ArgumentException("A version has a share over 0 and at most 1, or is a shadow.", nameof(options));

        if (options.Learning is not null && (options.Shadow || options.Share is not null))
            throw new ArgumentException("Learning is of a name: set it with the version that serves.", nameof(options));

        var turn = Turn(name);
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            path = System.IO.Path.GetFullPath(path);
            var (model, version, bytes) = await ReadAsync(name, path, ct).ConfigureAwait(false);
            var entry = Loaded(name, path, model, version, bytes, options);

            // A name that is loaded for the first time, with the file it was first loaded with before, serves what it was
            // changed to since.
            Entry? configured = null;
            if (_options.ServingStore is { } store && entry.Role == ModelRole.Serving)
            {
                bool first;
                lock (_gate)
                    first = !_models.ContainsKey(name);
                if (first && store.Read(name) is { } before && before.LoadedVersion == version && before.Version != version)
                {
                    configured = entry;
                    (configured.Role, configured.Share) = (ModelRole.Former, 0);
                    entry = await RestoreAsync(name, before, options, ct).ConfigureAwait(false);
                    // It loads when it is promoted back, and takes no memory until then. A pinned model stays loaded.
                    if (!configured.Pinned)
                        configured.Model = null;
                }
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _models.TryGetValue(name, out var served);
                if (served is not null && !options.AllowContractChange && !SameContract(served.Serving.Contract, entry.Contract))
                    throw new ModelContractException(
                        $"'{path}' does not take the inputs, or give the outputs, that model '{name}' does. " +
                        $"Set {nameof(ModelLoadOptions.AllowContractChange)} if callers are ready for that.");
                if (options.Learning is { } asked2)
                    CheckCanLearn(name, entry.Contract, asked2);
                if (entry.Role == ModelRole.Serving)
                {
                    // Learning stays on for a new file of the same kind, unless it is set again.
                    var learning = options.Learning is { } set ? new Learning(set)
                        : served?.Learning is { } on && SameContract(served.Serving.Contract, entry.Contract) ? on
                        : null;
                    List<Entry> old = served is null ? [] : [.. served.All];
                    // What is served is written before anything changes, and put back if there is no room after all.
                    var written = _options.ServingStore?.Read(name);
                    _options.ServingStore?.Write(name, new(
                        served is null ? configured?.Version ?? entry.Version : written?.LoadedVersion ?? entry.Version,
                        entry.Path, entry.Version));
                    try
                    {
                        MakeRoom(
                            name, entry.Bytes + (configured is { Model: not null } ? configured.Bytes : 0),
                            leaving: [.. old.Where(e => e is { Calls: 0, Model: not null })]);
                    }
                    catch
                    {
                        if (written is null)
                            _options.ServingStore?.Remove(name);
                        else
                            _options.ServingStore?.Write(name, written);
                        throw;
                    }

                    old.ForEach(Retire);
                    served = _models[name] = new(entry) { Learning = learning };
                    if (configured is not null)
                        served.Others.Add(configured); // to be promoted back
                }
                else
                {
                    Add(served ?? throw new InvalidOperationException(
                        $"Nothing serves as '{name}' yet. Load a version without a share or shadow first."), entry);
                }

                _metrics.Loaded(name);
                return served.Info;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    private Entry Loaded(
        string name, string path, IModel model, string version, long bytes, ModelLoadOptions options)
        => new(name, path, version, bytes, options.Pinned, model.Contract!, _options.MaxConcurrentCalls)
        {
            Model = model,
            LastUsed = _options.Time.GetTimestamp(),
            Role = options.Shadow ? ModelRole.Shadow : options.Share is null ? ModelRole.Serving : ModelRole.Share,
            Share = options.Share ?? 0,
            Grouping = _options.MaxGroupRows > 1 && Groupable(model, options.Group),
            Asked = options.Group == true,
            Drift = _options.DriftWindow is { } window && model.Contract!.Reference is { Count: > 0 } reference
                ? new(reference, window, _options.Time)
                : null
        };

    /// <summary>The model that a record names, which has to be there as it was: an older one does not stand in.</summary>
    private async Task<Entry> RestoreAsync(
        string name, ServingRecord record, ModelLoadOptions options, CancellationToken ct)
    {
        const string Way = "Put the file back, or call Remove for the name to forget it and serve the file it is loaded with.";
        if (!File.Exists(record.Path))
            throw new InvalidOperationException($"Model '{name}' was serving '{record.Path}', which is gone. {Way}");
        var (model, version, bytes) = await ReadAsync(name, record.Path, ct).ConfigureAwait(false);
        if (version != record.Version)
            throw new InvalidOperationException($"Model '{name}' was serving '{record.Path}', which has changed since. {Way}");
        return Loaded(name, record.Path, model, version, bytes, options);
    }

    private static bool Groupable(IModel model, bool? asked)
        => model.Contract!.Find(ModelContract.Predict) is { Stateful: false, Inputs.Count: > 0 }
            && (asked ?? (model.Transform.Properties is { RowsIndependent: true, PreservesRowCount: true }));

    /// <summary>Puts a version beside the serving one, in the place of what it was before. The gate is held.</summary>
    private void Add(Served served, Entry entry)
    {
        if (served.Serving.Version == entry.Version)
            throw new ArgumentException($"That version of '{entry.Name}' is serving already.");
        int at = served.Others.FindIndex(e => e.Version == entry.Version);
        var before = at < 0 ? null : served.Others[at];
        double shares = served.Others.Where(e => e != before).Sum(e => e.Share) + entry.Share;
        if (shares > 1 + 1e-9)
            throw new ArgumentException($"The shares of '{entry.Name}' would add up to {shares:0.##}, which is more than 1.");

        MakeRoom(entry.Name, entry.Bytes, leaving: before is { Calls: 0, Model: not null } ? [before] : []);
        if (before is null)
        {
            served.Others.Add(entry);
            return;
        }

        Retire(before);
        served.Others[at] = entry; // in its place, so that keys keep the version they had
    }

    /// <summary>
    /// Stops serving a name, and forgets its record in the <see cref="ModelRuntimeOptions.ServingStore"/>, also if the name
    /// is not loaded. Calls already made still finish.
    /// </summary>
    /// <returns>False if there was no such name.</returns>
    public bool Remove(string name)
    {
        lock (_gate)
        {
            _options.ServingStore?.Remove(name); // a name that was removed starts over when it is loaded again
            if (!_models.Remove(name, out var served))
                return false;
            foreach (var entry in served.All)
                Retire(entry);
            foreach (var session in _sessions.Values.Where(s => s.Id.Model == name).ToList())
                Drop(session);
            return true;
        }
    }

    internal ModelInfo InfoOf(string name)
    {
        lock (_gate)
            return Find(name).Info;
    }

    internal Task<ModelAnswer> InvokeAsync(
        string name, string operation, IDataHandle rows, Dictionary<string, object>? settings, string? key,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        settings = settings is null ? null : new(settings);
        bool Groups(Entry entry) => entry.Grouping && operation == ModelContract.Predict && settings is null
            && (entry.Asked || entry.Slow(_options.GroupAbove))
            && entry.Busy(); // a call that finds a turn free takes it, as if there were no groups
        return CallAsync(name, operation, served => Pick(served, key), async (entry, model, tags) =>
        {
            ModelAnswer answer;
            Table inputs;
            if (model is null) // its turn is taken by what runs the group
            {
                var loaded = entry.Model ?? await ReloadAsync(entry, ct).ConfigureAwait(false);
                (answer, inputs) = await InvokeInGroupAsync(entry, loaded, rows, tags, ct).ConfigureAwait(false);
            }
            else
            {
                (answer, inputs) = await Task.Run(
                    () => Answer(entry, model, operation, rows, settings, tags, ct), ct).ConfigureAwait(false);
            }

            try
            {
                Shadow(entry, operation, inputs, settings, (Table)answer.Rows);
                if (operation == ModelContract.Predict && !entry.Contract.Find(operation)!.Stateful)
                    answer = answer with { Id = await RememberAsync(name, inputs, ct).ConfigureAwait(false) };
                return answer;
            }
            catch
            {
                answer.Dispose();
                throw;
            }
            finally
            {
                inputs.Dispose();
            }
        }, ct, Groups);
    }

    /// <summary>Runs something with a model, within the limits: it is counted, it waits its turn, and it is loaded.</summary>
    private async Task<T> CallAsync<T>(
        string name, string operation, Func<Served, Entry> pick, Func<Entry, IModel, TagList, Task<T>> call,
        CancellationToken ct, Func<Entry, bool>? takesNoTurn = null)
    {
        ct.ThrowIfCancellationRequested();

        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entry = pick(Find(name));
            if (entry.Calls >= (long)_options.MaxConcurrentCalls + _options.MaxWaiting)
            {
                _metrics.Rejected(name);
                throw new ModelBusyException(
                    $"Model '{name}' has {entry.Calls} calls computing or waiting, which is as many as it may.");
            }

            Start(entry); // from here on it is not unloaded
        }

        var tags = new TagList { { "model", name }, { "operation", operation }, { "version", entry.Version } };
        try
        {
            if (takesNoTurn?.Invoke(entry) == true)
                return await call(entry, null!, tags).ConfigureAwait(false);

            await entry.Slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var model = entry.Model ?? await ReloadAsync(entry, ct).ConfigureAwait(false);
                return await call(entry, model, tags).ConfigureAwait(false);
            }
            finally
            {
                entry.Slots.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _metrics.Failed(tags);
            throw;
        }
        finally
        {
            Finish(entry);
        }
    }

    /// <summary>Counts a call of a version. The gate is held.</summary>
    private void Start(Entry entry)
    {
        entry.Calls++;
        _calls++;
    }

    private void Finish(Entry entry)
    {
        lock (_gate)
        {
            entry.Calls--;
            entry.LastUsed = _options.Time.GetTimestamp();
            if (entry.Calls == 0)
                _retired.Remove(entry);
            if (--_calls == 0 && _workers == 0)
                _drained?.TrySetResult();
        }
    }

    private (ModelAnswer Answer, Table Inputs) Answer(
        Entry entry, IModel model, string operation, IDataHandle rows, Dictionary<string, object>? settings,
        TagList tags, CancellationToken ct)
    {
        using var activity = RuntimeMetrics.Activities.StartActivity("hpd.ml.call");
        foreach (var tag in tags)
            activity?.SetTag(tag.Key, tag.Value);
        long started = _options.Time.GetTimestamp();

        // Refused before a row is read, with every problem named.
        var asked = InvokeExtensions.Checked(model, operation, rows.Schema, settings).Operation;

        var inputs = Inputs(rows, asked, ct);
        Table? answered = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            long computing = _options.Time.GetTimestamp();
            // What predicts is the whole transform, and the call has been checked above.
            var given = operation == ModelContract.Predict
                ? model.Transform.Apply(inputs)
                : model.Invoke(operation, inputs, settings);
            using (ReferenceEquals(given, inputs) ? null : given as IDisposable)
                answered = Only(given, Selection.Of(asked.Outputs), ct);
            ct.ThrowIfCancellationRequested();

            if (operation == ModelContract.Predict)
            {
                entry.Took(_options.Time.GetElapsedTime(computing));
                entry.Drift?.Add(inputs, answered);
            }

            _metrics.Answered(tags, inputs.RowCount ?? 0, _options.Time.GetElapsedTime(started));
            return (new(answered, entry.Version), inputs);
        }
        catch
        {
            answered?.Dispose();
            inputs.Dispose();
            throw;
        }
    }

    /// <summary>The columns that an operation takes, in memory, if there are no more rows than one call may give.</summary>
    private Table Inputs(IDataHandle rows, ModelOperation asked, CancellationToken ct)
    {
        if (rows.RowCount > _options.MaxRowsPerCall)
            throw TooManyRows();
        // One row more than may be given, so that it is seen that there are too many without reading the rest.
        var inputs = Only(rows, Selection.Of(asked.Inputs), ct, _options.MaxRowsPerCall + 1L);
        if (inputs.RowCount <= _options.MaxRowsPerCall)
            return inputs;
        inputs.Dispose();
        throw TooManyRows();

        ArgumentException TooManyRows() => new(
            $"One call may give at most {_options.MaxRowsPerCall} rows ({nameof(ModelRuntimeOptions.MaxRowsPerCall)}).");
    }

    /// <summary>These columns and no others, read into memory. The caller disposes the table.</summary>
    private static Table Only(IDataHandle source, Selection selection, CancellationToken ct, long? limit = null)
    {
        using var read = source.ToTable(new() { Columns = selection.Names, Limit = limit }, ct);
        var schema = selection.SchemaFrom(read.Schema);
        return Table.From(schema, read.Batches.Select(batch => new ColumnBatch(
            schema, [.. Enumerable.Range(0, schema.Count).Select(c => batch[c].Retain())],
            batch.Rows, batch.Sequence, batch.Sources)));
    }

    /// <summary>The same rows with a hold of their own, for what may still run when the table is disposed.</summary>
    private static Table Held(Table table) => Table.From(table.Schema, table.Batches.Select(batch => batch.Retain()));

    /// <summary>Loads a model again that was unloaded. Its caller is counted, so it stays loaded once it is.</summary>
    private async Task<IModel> ReloadAsync(Entry entry, CancellationToken ct)
    {
        var turn = Turn(entry.Name);
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (entry.Model is { } already)
                return already;
            var (model, version, _) = await ReadAsync(entry.Name, entry.Path, ct).ConfigureAwait(false);
            if (version != entry.Version)
                throw new ModelChangedException(
                    $"Model '{entry.Name}' was unloaded, and '{entry.Path}' has changed since. Load it again to serve the new file.");
            lock (_gate)
            {
                // A retired entry is counted already, and is dropped when its last call ends.
                if (!_retired.Contains(entry))
                    MakeRoom(entry.Name, entry.Bytes, leaving: []);
                entry.Model = model;
                _metrics.Loaded(entry.Name);
                return model;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<(IModel Model, string Version, long Bytes)> ReadAsync(string name, string path, CancellationToken ct)
    {
        byte[] file = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var model = await Task.Run(
            () =>
            {
                var read = _serializer.Load(new LoadRequest(new ZipFormat(), new ReadOnlySequence<byte>(file)));
                return _options.Prepare is not { } prepare
                    ? read
                    : prepare(name, read) ?? throw new InvalidOperationException("Prepare gave no model. Give the one it got.");
            }, ct).ConfigureAwait(false);
        using var archive = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        return (model, Convert.ToHexStringLower(SHA256.HashData(file)), archive.Entries.Sum(e => e.Length));
    }

    /// <summary>
    /// Unloads what was used longest ago until <paramref name="bytes"/> fit, or nothing if they cannot. The gate is held.
    /// </summary>
    private void MakeRoom(string name, long bytes, List<Entry> leaving)
    {
        if (_options.MemoryLimit is not { } limit)
            return;

        long used = MemoryUsed - leaving.Sum(e => e.Bytes);
        var idle = Entries
            .Where(e => !leaving.Contains(e) && e is { Model: not null, Calls: 0, Pinned: false })
            .OrderBy(e => e.LastUsed)
            .ToList();
        if (used + bytes - idle.Sum(e => e.Bytes) > limit)
            throw new ModelDoesNotFitException(
                $"Model '{name}' holds {bytes:N0} bytes and does not fit: the limit is {limit:N0}, and " +
                $"{used - idle.Sum(e => e.Bytes):N0} are held by models that are pinned or in use.");

        foreach (var entry in idle)
        {
            if (used + bytes <= limit)
                break;
            Unload(entry);
            used -= entry.Bytes;
        }
    }

    private void Unload(Entry entry)
    {
        entry.Model = null;
        _metrics.Unloaded(entry.Name);
    }

    private void UnloadIdle()
    {
        lock (_gate)
        {
            DropIdleSessions();
            foreach (var entry in Entries)
                if (entry is { Model: not null, Calls: 0, Pinned: false }
                    && _options.Time.GetElapsedTime(entry.LastUsed) >= _options.IdleUnload)
                    Unload(entry);
        }
    }

    private void Retire(Entry entry)
    {
        if (entry.Calls > 0)
            _retired.Add(entry);
    }

    private Served Find(string name)
        => _models.TryGetValue(name, out var served) ? served : throw new KeyNotFoundException(
            $"No model is loaded as '{name}'." +
            (_models.Count == 0 ? "" : $" There are: {string.Join(", ", _models.Keys.Order(StringComparer.Ordinal))}."));

    private SemaphoreSlim Turn(string name)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_loading.TryGetValue(name, out var turn))
                _loading[name] = turn = new(1, 1);
            return turn;
        }
    }

    /// <summary>Refuses new calls, waits for those already made, and drops the models.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        Task drained;
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_calls == 0 && _workers == 0)
                    _drained.SetResult();
            }

            drained = _drained!.Task;
        }

        await drained.ConfigureAwait(false);
        if (_timer is not null)
            await _timer.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _models.Clear();
            _retired.Clear();
            _sessions.Clear();
            _sessionBytes = 0;
        }

        _metrics.Dispose();
    }

    private sealed class Entry(
        string name, string path, string version, long bytes, bool pinned, ModelContract contract, int slots)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public string Version { get; } = version;
        public long Bytes { get; } = bytes;
        public bool Pinned { get; } = pinned;
        public SemaphoreSlim Slots { get; } = new(slots, slots);
        public volatile IModel? Model;
        public ModelContract Contract { get; } = contract;
        public int Calls;
        public long LastUsed;
        public ModelRole Role;
        public double Share;
        public Compared Compared = new();
        public DriftWindow? Drift;
        public volatile bool Grouping;
        public volatile bool Proven; // a group of it has answered as its calls did alone
        public Queue<GroupedCall> Queue { get; } = new();
        public int Workers; // guarded by Queue
        public int Failures; // groups in a row that only ran call by call
        public bool Asked;
        private long _cheapest = long.MaxValue;
        private int _timed;

        // The least that a call has taken is what it costs: waiting for processors and first runs only add to it.
        public void Took(TimeSpan took)
        {
            long seen = Volatile.Read(ref _cheapest);
            while (took.Ticks < seen)
            {
                long was = Interlocked.CompareExchange(ref _cheapest, took.Ticks, seen);
                if (was == seen)
                    break;
                seen = was;
            }

            if (_timed < TimedCalls)
                Interlocked.Increment(ref _timed);
        }

        public bool Slow(TimeSpan above)
            => Volatile.Read(ref _timed) >= TimedCalls && Volatile.Read(ref _cheapest) >= above.Ticks
                || above == TimeSpan.Zero;

        private const int TimedCalls = 16;

        public bool Busy()
        {
            if (Slots.CurrentCount == 0)
                return true;
            lock (Queue)
                return Workers > 0; // while groups run, calls join them rather than take turns from them
        }
    }
}
