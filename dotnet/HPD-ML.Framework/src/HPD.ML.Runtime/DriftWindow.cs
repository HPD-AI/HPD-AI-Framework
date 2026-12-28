namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The counts of the last stretch of time, in parts, so that old rows leave a part at a time. No row is kept.
/// </summary>
internal sealed class DriftWindow(IReadOnlyList<ColumnSummary> reference, TimeSpan length, TimeProvider time)
{
    private const int Parts = 12;

    private readonly Lock _lock = new();
    private readonly (long Part, DriftCounter? Counter)[] _parts = new (long, DriftCounter?)[Parts];
    private readonly long _each = Math.Max(1, length.Ticks / Parts);

    public void Add(IDataHandle inputs, IDataHandle answers)
    {
        DriftCounter counter;
        lock (_lock)
        {
            long now = Now();
            ref var part = ref _parts[now % Parts];
            if (part.Counter is null)
                part = (now, new(reference));
            else if (part.Part != now)
            {
                part.Counter.Clear();
                part.Part = now;
            }

            counter = part.Counter!;
        }

        counter.Add(inputs, output: false);
        counter.Add(answers, output: true);
    }

    public DriftReport Report(DriftOptions options)
    {
        var total = new DriftCounter(reference);
        lock (_lock)
        {
            long now = Now();
            foreach (var (part, counter) in _parts)
                if (counter is not null && part > now - Parts)
                    total.Add(counter);
        }

        return total.Report(options);
    }

    private long Now() => time.GetUtcNow().UtcTicks / _each;
}
