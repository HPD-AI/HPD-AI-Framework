#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// A meter factory of its own with a <see cref="MeterListener"/> on every <c>hpd.</c> instrument of its meters, so a test sees only what its own transports record.
/// By default it keeps each instrument's measurements by name and tags. With <c>countOnly</c> it keeps one atomic counter and allocates nothing in a callback, for the
/// allocation gates.
/// </summary>
internal sealed class MetricRecorder : IMeterFactory
{
    private readonly List<Meter> created = [];
    private readonly MeterListener listener = new();
    private readonly bool countOnly;
    private readonly ConcurrentDictionary<string, List<double>> values = new(StringComparer.Ordinal);
    private long measurements;

    public MetricRecorder(bool countOnly = false)
    {
        this.countOnly = countOnly;
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, this) && instrument.Name.StartsWith("hpd.", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(OnLong);
        listener.SetMeasurementEventCallback<double>(OnDouble);
        listener.Start();
    }

    /// <summary>Gets how many measurements arrived, all instruments together.</summary>
    public long Measurements => Interlocked.Read(ref measurements);

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(new MeterOptions(options.Name) { Version = options.Version, Scope = this });
        lock (created)
        {
            created.Add(meter);
        }

        return meter;
    }

    /// <summary>Gets the measurements of an instrument, optionally of one tag value ("name=value").</summary>
    public double[] Values(string instrument, string? tag = null)
    {
        string key = Key(instrument, tag);
        return values.TryGetValue(key, out List<double>? list) ? Snapshot(list) : [];
    }

    /// <summary>Gets the sum of an instrument's measurements, optionally of one tag value ("name=value").</summary>
    public double Sum(string instrument, string? tag = null) => Values(instrument, tag).Sum();

    public int Count(string instrument, string? tag = null) => Values(instrument, tag).Length;

    /// <summary>Gets the tag values ("name=value") the instrument was recorded with.</summary>
    public string[] Tags(string instrument) =>
        [.. values.Keys.Where(key => key.StartsWith(instrument + "|", StringComparison.Ordinal) && key.Length > instrument.Length + 1).Select(key => key[(instrument.Length + 1)..]).Order(StringComparer.Ordinal)];

    public void Dispose()
    {
        listener.Dispose();
        lock (created)
        {
            created.ForEach(static meter => meter.Dispose());
        }
    }

    private static string Key(string instrument, string? tag) => instrument + "|" + tag;

    private static double[] Snapshot(List<double> list)
    {
        lock (list)
        {
            return [.. list];
        }
    }

    private void OnLong(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) => Record(instrument, measurement, tags);

    private void OnDouble(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) => Record(instrument, measurement, tags);

    private void Record(Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        Interlocked.Increment(ref measurements);
        if (countOnly)
        {
            return;
        }

        void Add(string key)
        {
            List<double> list = values.GetOrAdd(key, static _ => []);
            lock (list)
            {
                list.Add(measurement);
            }
        }

        Add(Key(instrument.Name, null));
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            Add(Key(instrument.Name, tag.Key + "=" + tag.Value));
        }
    }
}
