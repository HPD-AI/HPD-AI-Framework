namespace HPD.ML.Runtime;

using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed partial class ModelRuntime
{
    /// <summary>
    /// Makes a version that shares calls, is a shadow, or served before, the one that serves. The version it takes over
    /// from is kept, to be promoted back, and takes no calls but those of its sessions.
    /// </summary>
    /// <returns>The model as it is served now.</returns>
    /// <exception cref="KeyNotFoundException">There is no model of this name, or it has no such version.</exception>
    public async Task<ModelInfo> PromoteAsync(string name, string version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        Entry next;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var served = Find(name);
            if (served.Serving.Version == version)
                return served.Info;
            next = served.Others.Find(e => e.Version == version) ?? throw NoVersion(name, version);
            Start(next); // so that it stays loaded
        }

        try
        {
            // Before it serves, so that a version whose file has changed or gone does not take over.
            if (next.Model is null)
                await ReloadAsync(next, ct).ConfigureAwait(false);
            var turn = Turn(name); // so that no load comes between what is written and what is done
            await turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_options.ServingStore is { } store)
                {
                    Entry serving;
                    lock (_gate)
                    {
                        var now = Find(name);
                        if (!now.Others.Contains(next))
                            throw NoVersion(name, version);
                        serving = now.Serving;
                    }

                    store.Write(name, new(store.Read(name)?.LoadedVersion ?? serving.Version, next.Path, next.Version));
                }

                lock (_gate)
                {
                    var served = Find(name);
                    if (!served.Others.Remove(next))
                        throw NoVersion(name, version);
                    foreach (var former in served.Others.Where(e => e.Role == ModelRole.Former).ToList())
                    {
                        served.Others.Remove(former);
                        Retire(former);
                    }

                    var before = served.Serving;
                    (before.Role, before.Share) = (ModelRole.Former, 0);
                    (next.Role, next.Share) = (ModelRole.Serving, 0);
                    served.Others.Add(before);
                    served.Serving = next;
                    // What the shadows were compared with serves no more.
                    foreach (var entry in served.All)
                        entry.Compared = new();
                    return served.Info;
                }
            }
            finally
            {
                turn.Release();
            }
        }
        finally
        {
            Finish(next);
        }
    }

    /// <summary>
    /// How far what the serving version was asked and answered in the last <see cref="ModelRuntimeOptions.DriftWindow"/>
    /// is from its training data. With no summary in the model, or no window, the report has no columns.
    /// </summary>
    internal DriftReport Drift(string name)
    {
        Entry serving;
        lock (_gate)
            serving = Find(name).Serving;
        return (serving.Drift?.Report(_options.Drift) ?? new DriftReport([])) with { Version = serving.Version };
    }

    private IEnumerable<(string Model, string Column, bool Output, double Distance)> Distances()
    {
        List<Entry> serving;
        lock (_gate)
            serving = [.. _models.Values.Select(served => served.Serving)];
        foreach (var entry in serving)
            foreach (var column in entry.Drift?.Report(_options.Drift).Columns ?? [])
                if (column.State != DriftState.TooFewRows)
                    yield return (entry.Name, column.Column, column.Output, column.Distance);
    }

    /// <summary>Drops a version that does not serve. Calls it is answering still finish.</summary>
    /// <returns>False if the model has no such version.</returns>
    /// <exception cref="InvalidOperationException">It is the version that serves.</exception>
    public bool Remove(string name, string version)
    {
        lock (_gate)
        {
            if (!_models.TryGetValue(name, out var served))
                return false;
            if (served.Serving.Version == version)
                throw new InvalidOperationException(
                    $"That version of '{name}' is serving. Promote another first, or remove the model.");
            if (served.Others.Find(e => e.Version == version) is not { } entry)
                return false;
            served.Others.Remove(entry);
            Retire(entry);
            return true;
        }
    }

    private static KeyNotFoundException NoVersion(string name, string version)
        => new($"Model '{name}' has no version '{version}'.");

    /// <summary>The version that answers a call: a share of them by its share, the rest the one that serves.</summary>
    private static Entry Pick(Served served, string? key)
    {
        double at = -1, passed = 0;
        foreach (var entry in served.Others)
        {
            if (entry.Role != ModelRole.Share)
                continue;
            if (at < 0)
                at = key is null ? Random.Shared.NextDouble() : Place(served.Serving.Name, key);
            if (at < (passed += entry.Share))
                return entry;
        }

        return served.Serving;
    }

    /// <summary>A number from 0 to 1 that is the same for a name and a key in every process.</summary>
    private static double Place(string name, string key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{name}\0{key}"), hash);
        return (BinaryPrimitives.ReadUInt64LittleEndian(hash) >> 11) * (1.0 / (1UL << 53));
    }

    /// <summary>Whether calls made for one can be answered by the other.</summary>
    private static bool SameContract(ModelContract a, ModelContract b)
        => a.Operations.Count == b.Operations.Count && a.Operations.All(x =>
            b.Find(x.Name) is { } y && x.Stateful == y.Stateful
            && Same(x.Inputs, y.Inputs) && Same(x.Outputs, y.Outputs)
            && x.Settings.Select(s => (s.Name, s.Type)).Order().SequenceEqual(y.Settings.Select(s => (s.Name, s.Type)).Order()));

    private static bool Same(ISchema a, ISchema b)
        => a.Columns.Count == b.Columns.Count && a.Columns.All(x =>
            b.FindByName(x.Name) is { } y && x.Type.ClrType == y.Type.ClrType && x.Type.IsVector == y.Type.IsVector
            && (x.Type.Dimensions ?? []).SequenceEqual(y.Type.Dimensions ?? []));

    /// <summary>Has the shadows answer what the serving version just did, unless the model is busy.</summary>
    private void Shadow(
        Entry answering, string operation, IDataHandle inputs, Dictionary<string, object>? settings, IDataHandle answer)
    {
        lock (_gate)
        {
            if (_disposed || !_models.TryGetValue(answering.Name, out var served) || served.Serving != answering)
                return;

            // Calls that wait come first, and so does a call for the shadow itself.
            bool busy = answering.Calls > _options.MaxConcurrentCalls;
            foreach (var shadow in served.Others)
            {
                if (shadow.Role != ModelRole.Shadow)
                    continue;
                var counts = shadow.Compared;
                if (busy || !shadow.Slots.Wait(0))
                {
                    counts.Drop();
                    _metrics.ShadowDropped(shadow.Name);
                    continue;
                }

                Start(shadow);
                _ = Task.Run(() => RunShadowAsync(shadow, counts, operation, inputs, settings, answer));
            }
        }
    }

    private async Task RunShadowAsync(
        Entry shadow, Compared counts, string operation, IDataHandle inputs, Dictionary<string, object>? settings,
        IDataHandle answer)
    {
        try
        {
            var model = shadow.Model ?? await ReloadAsync(shadow, CancellationToken.None).ConfigureAwait(false);
            var names = answer.Schema.Columns.Select(c => c.Name).ToList();
            var given = Only(model.Invoke(operation, inputs, settings), names, static () => { });
            var (rows, different) = counts.Add(names, answer, given);
            _metrics.Shadowed(shadow.Name, shadow.Version, rows, different);
        }
        catch (Exception)
        {
            // A shadow is there to find this out. It is counted, and the caller hears nothing of it.
            counts.Fail();
            _metrics.ShadowFailed(shadow.Name, shadow.Version);
        }
        finally
        {
            shadow.Slots.Release();
            Finish(shadow);
        }
    }

    private sealed class Served(Entry serving)
    {
        public Entry Serving = serving;
        public Learning? Learning;

        /// <summary>The versions that do not serve, in the order loaded.</summary>
        public List<Entry> Others { get; } = [];

        public IEnumerable<Entry> All => Others.Prepend(Serving);

        public ModelInfo Info => new(
            Serving.Name, Serving.Version, Serving.Path, Serving.Bytes, Serving.Model is not null, Serving.Pinned,
            Serving.Contract)
        {
            Versions = [.. All.Select(e => new VersionInfo(
                e.Version, e.Path, e.Bytes, e.Model is not null, e.Pinned, e.Role, e.Share,
                e.Role == ModelRole.Shadow ? e.Compared.Read() : null))]
        };
    }

    /// <summary>What a shadow did, beside what was answered.</summary>
    private sealed class Compared
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, (long Rows, long Different, long Measured, double Sum)> _columns =
            new(StringComparer.Ordinal);
        private long _calls, _rows, _failed, _dropped;

        public void Drop() => Interlocked.Increment(ref _dropped);
        public void Fail() => Interlocked.Increment(ref _failed);

        /// <returns>The rows compared, and those of them that differ in any column.</returns>
        public (long Rows, long Different) Add(List<string> names, IDataHandle answer, IDataHandle given)
        {
            int count = (int)answer.RowCount!.Value;
            var differs = new bool[Math.Max(count, (int)given.RowCount!.Value)];
            var columns = new List<(string Name, long Different, long Measured, double Sum)>();
            foreach (var name in names)
            {
                long different = 0, measured = 0;
                double sum = 0;
                using var one = answer.GetCursor([name]);
                using var other = given.GetCursor([name]);
                for (int row = 0; row < differs.Length; row++)
                {
                    bool a = one.MoveNext(), b = other.MoveNext();
                    bool same = false;
                    if (a && b)
                    {
                        var (equal, distance) = Compare(one.Current.GetValue<object>(name), other.Current.GetValue<object>(name));
                        same = equal;
                        if (distance is { } d && double.IsFinite(d))
                        {
                            measured++;
                            sum += d;
                        }
                    }

                    if (!same)
                    {
                        different++;
                        differs[row] = true;
                    }
                }

                columns.Add((name, different, measured, sum));
            }

            long rowsDifferent = differs.Count(d => d);
            lock (_lock)
            {
                _calls++;
                _rows += differs.Length;
                foreach (var column in columns)
                {
                    var before = _columns.GetValueOrDefault(column.Name);
                    _columns[column.Name] = (before.Rows + differs.Length, before.Different + column.Different,
                        before.Measured + column.Measured, before.Sum + column.Sum);
                }
            }

            return (differs.Length, rowsDifferent);
        }

        /// <summary>Whether two values are the same, and for numbers how far apart they are.</summary>
        private static (bool Same, double? Distance) Compare(object? a, object? b)
        {
            switch (a, b)
            {
                case (float x, float y): return Numbers(x, y);
                case (double x, double y): return Numbers(x, y);
                case (int x, int y): return Numbers(x, y);
                case (long x, long y): return Numbers(x, y);
                case (float[] x, float[] y) when x.Length == y.Length:
                    double sum = 0;
                    bool same = true;
                    for (int i = 0; i < x.Length; i++)
                    {
                        var (equal, distance) = Numbers(x[i], y[i]);
                        same &= equal;
                        sum += distance!.Value;
                    }

                    return (same, x.Length == 0 ? null : sum / x.Length);
                default:
                    return (StructuralComparisons.StructuralEqualityComparer.Equals(a, b), null);
            }

            static (bool, double?) Numbers(double x, double y)
            {
                // Within what two ways of adding the same numbers may differ by.
                double apart = Math.Abs(x - y);
                return (x.Equals(y) || apart <= 1e-6 * Math.Max(Math.Abs(x), Math.Abs(y)), apart);
            }
        }

        public ShadowComparison Read()
        {
            lock (_lock)
                return new(_calls, _rows, Interlocked.Read(ref _failed), Interlocked.Read(ref _dropped),
                    [.. _columns.Select(c => new ColumnComparison(
                        c.Key, c.Value.Rows, c.Value.Different, c.Value.Measured == 0 ? null : c.Value.Sum / c.Value.Measured))]);
        }
    }
}
