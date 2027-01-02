// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>Keeps everything in memory, for tests and development. It is gone when the process ends.</summary>
public sealed class InMemoryEvaluationStore : IEvaluationStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Experiment, string CaseId, int Repeat), EvaluationRunRecord> _runs = [];
    private readonly Dictionary<string, EvaluationCheckRecord> _checks = new(StringComparer.Ordinal);

    public ValueTask WriteRunAsync(EvaluationRunRecord run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _runs[(run.Experiment, run.Run.CaseId, run.Run.Repeat)] = run;
        return default;
    }

    public ValueTask WriteChecksAsync(IReadOnlyCollection<EvaluationCheckRecord> checks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checks);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            foreach (var check in checks)
                _checks[check.Id] = check;
        return default;
    }

    public IAsyncEnumerable<EvaluationRunRecord> GetRunsAsync(RunQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) return Each([.. _runs.Values.Where(query.Matches).OrderBy(static run => run.CreatedAt)], cancellationToken);
    }

    public IAsyncEnumerable<EvaluationCheckRecord> GetChecksAsync(CheckQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) return Each([.. _checks.Values.Where(query.Matches).OrderBy(static check => check.CreatedAt)], cancellationToken);
    }

    public ValueTask DeleteRunsAsync(RunQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var gone = _runs.Where(run => query.Matches(run.Value)).Select(static run => run.Key).ToHashSet();
            foreach (var key in gone)
                _runs.Remove(key);
            foreach (var id in _checks.Where(check => check.Value is { Experiment: { } experiment, CaseId: { } caseId, Repeat: { } repeat } && gone.Contains((experiment, caseId, repeat)))
                         .Select(static check => check.Key).ToList())
                _checks.Remove(id);
        }
        return default;
    }

    public ValueTask DeleteChecksAsync(CheckQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            foreach (var id in _checks.Where(check => query.Matches(check.Value)).Select(static check => check.Key).ToList())
                _checks.Remove(id);
        return default;
    }

#pragma warning disable CS1998 // Everything is there already.
    private static async IAsyncEnumerable<T> Each<T>(List<T> found, [EnumeratorCancellation] CancellationToken cancellationToken)
#pragma warning restore CS1998
    {
        foreach (var item in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }
    }
}
