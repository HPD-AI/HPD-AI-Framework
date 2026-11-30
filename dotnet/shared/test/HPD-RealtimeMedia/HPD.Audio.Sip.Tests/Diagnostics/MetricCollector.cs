#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace HPD.Audio.Sip.Tests.Diagnostics;

/// <summary>A meter factory whose meters belong to one test, so parallel tests do not see each other's measurements.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly ConcurrentDictionary<string, Meter> meters = new(StringComparer.Ordinal);

    public Meter Create(MeterOptions options)
    {
        options.Scope = this;
        return meters.GetOrAdd(options.Name, _ => new Meter(options));
    }

    public void Dispose()
    {
        foreach (Meter meter in meters.Values)
        {
            meter.Dispose();
        }
    }
}

/// <summary>Records the measurements of one test's meter factory, observable instruments included on <see cref="Observe"/>.</summary>
internal sealed class MetricCollector : IDisposable
{
    private readonly MeterListener listener = new();

    public MetricCollector(IMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        listener.Start();
    }

    public ConcurrentQueue<Measurement> Measurements { get; } = new();

    public IReadOnlyList<Measurement> For(string name) => Measurements.Where(m => m.Name == name).ToList();

    /// <summary>Clears the recorded measurements, then reads the observable instruments once.</summary>
    public IReadOnlyList<Measurement> Observe(string name)
    {
        Measurements.Clear();
        listener.RecordObservableInstruments();
        return For(name);
    }

    public void Dispose() => listener.Dispose();

    private void Add(string name, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            dictionary[tag.Key] = tag.Value;
        }

        Measurements.Enqueue(new Measurement(name, value, dictionary));
    }

    public sealed record Measurement(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);
}
