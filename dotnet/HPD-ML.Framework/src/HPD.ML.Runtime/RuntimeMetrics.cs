namespace HPD.ML.Runtime;

using System.Diagnostics;
using System.Diagnostics.Metrics;

/// <summary>What a runtime reports, under the name <see cref="Name"/>.</summary>
internal sealed class RuntimeMetrics : IDisposable
{
    public const string Name = "HPD.ML.Runtime";
    public static readonly ActivitySource Activities = new(Name);

    private readonly Meter _meter;
    private readonly bool _own;
    private readonly Counter<long> _calls, _rows, _failures, _rejected, _loads, _unloads;
    private readonly Histogram<double> _duration;

    public RuntimeMetrics(IMeterFactory? factory, Func<long> memory, Func<long> calls, Func<long> sessions)
    {
        _own = factory is null;
        _meter = factory?.Create(Name) ?? new Meter(Name);
        _calls = _meter.CreateCounter<long>("hpd.ml.calls");
        _rows = _meter.CreateCounter<long>("hpd.ml.rows");
        _failures = _meter.CreateCounter<long>("hpd.ml.failures");
        _rejected = _meter.CreateCounter<long>("hpd.ml.rejected");
        _loads = _meter.CreateCounter<long>("hpd.ml.loads");
        _unloads = _meter.CreateCounter<long>("hpd.ml.unloads");
        _duration = _meter.CreateHistogram<double>("hpd.ml.call.duration", "s");
        _meter.CreateObservableGauge("hpd.ml.memory", memory, "By");
        _meter.CreateObservableGauge("hpd.ml.calls.active", calls);
        _meter.CreateObservableGauge("hpd.ml.sessions", sessions);
    }

    public Meter Meter => _meter;

    public void Answered(TagList tags, long rows, TimeSpan took)
    {
        _calls.Add(1, tags);
        _rows.Add(rows, tags);
        _duration.Record(took.TotalSeconds, tags);
    }

    public void Failed(TagList tags) => _failures.Add(1, tags);
    public void Rejected(string model) => _rejected.Add(1, new KeyValuePair<string, object?>("model", model));
    public void Loaded(string model) => _loads.Add(1, new KeyValuePair<string, object?>("model", model));
    public void Unloaded(string model) => _unloads.Add(1, new KeyValuePair<string, object?>("model", model));

    public void Dispose()
    {
        // A factory disposes what it made.
        if (_own)
            _meter.Dispose();
    }
}
