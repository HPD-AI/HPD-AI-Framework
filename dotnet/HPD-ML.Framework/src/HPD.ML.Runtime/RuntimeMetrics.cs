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
    private readonly Histogram<int> _group;
    private readonly Counter<long> _groupStopped, _notKept, _updateFailures, _shadowRows, _shadowDifferent, _shadowFailures, _shadowDropped;
    private readonly Histogram<double> _duration;

    public RuntimeMetrics(
        IMeterFactory? factory, Func<long> memory, Func<long> calls, Func<long> sessions,
        Func<IEnumerable<(string Model, string Column, bool Output, double Distance)>> drift)
    {
        _own = factory is null;
        _meter = factory?.Create(Name) ?? new Meter(Name);
        _calls = _meter.CreateCounter<long>("hpd.ml.calls");
        _rows = _meter.CreateCounter<long>("hpd.ml.rows");
        _failures = _meter.CreateCounter<long>("hpd.ml.failures");
        _rejected = _meter.CreateCounter<long>("hpd.ml.rejected");
        _loads = _meter.CreateCounter<long>("hpd.ml.loads");
        _unloads = _meter.CreateCounter<long>("hpd.ml.unloads");
        _group = _meter.CreateHistogram<int>("hpd.ml.group.calls");
        _groupStopped = _meter.CreateCounter<long>("hpd.ml.group.stopped");
        _notKept = _meter.CreateCounter<long>("hpd.ml.feedback.not_kept");
        _updateFailures = _meter.CreateCounter<long>("hpd.ml.updates.failed");
        _shadowRows = _meter.CreateCounter<long>("hpd.ml.shadow.rows");
        _shadowDifferent = _meter.CreateCounter<long>("hpd.ml.shadow.different");
        _shadowFailures = _meter.CreateCounter<long>("hpd.ml.shadow.failures");
        _shadowDropped = _meter.CreateCounter<long>("hpd.ml.shadow.dropped");
        _duration = _meter.CreateHistogram<double>("hpd.ml.call.duration", "s");
        _meter.CreateObservableGauge("hpd.ml.memory", memory, "By");
        _meter.CreateObservableGauge("hpd.ml.calls.active", calls);
        _meter.CreateObservableGauge("hpd.ml.sessions", sessions);
        _meter.CreateObservableGauge("hpd.ml.drift", () => drift().Select(d => new Measurement<double>(
            d.Distance,
            new("model", d.Model), new("column", d.Column), new("side", d.Output ? "output" : "input"))));
    }

    public Meter Meter => _meter;

    public void Answered(TagList tags, long rows, TimeSpan took)
    {
        _calls.Add(1, tags);
        _rows.Add(rows, tags);
        _duration.Record(took.TotalSeconds, tags);
    }

    public void Shadowed(string model, string version, long rows, long different)
    {
        var tags = new TagList { { "model", model }, { "version", version } };
        _shadowRows.Add(rows, tags);
        _shadowDifferent.Add(different, tags);
    }

    public void ShadowFailed(string model, string version)
        => _shadowFailures.Add(1, new TagList { { "model", model }, { "version", version } });

    public void ShadowDropped(string model) => _shadowDropped.Add(1, new KeyValuePair<string, object?>("model", model));
    public void NotKept(string model) => _notKept.Add(1, new KeyValuePair<string, object?>("model", model));
    public void UpdateFailed(string model) => _updateFailures.Add(1, new KeyValuePair<string, object?>("model", model));
    public void Grouped(string model, int calls) => _group.Record(calls, new KeyValuePair<string, object?>("model", model));
    public void GroupingStopped(string model) => _groupStopped.Add(1, new KeyValuePair<string, object?>("model", model));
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
