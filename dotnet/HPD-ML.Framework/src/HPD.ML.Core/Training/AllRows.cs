namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// The room for what a learner keeps of every row, because it needs all of them at once, as an exact quantile does. It
/// is taken from the pool's budget as the rows come, and the learner stops with an error where it runs out.
/// </summary>
internal sealed class AllRows(string learner, BatchPool? pool = null) : IDisposable
{
    private readonly BatchPool _pool = pool ?? BatchPool.Shared;
    private MemoryReservation? _reservation;

    /// <summary>
    /// The most that a learner holds of its rows: half of the budget, which leaves room for the batches that are read
    /// meanwhile and for what comes after.
    /// </summary>
    public static long Most(BatchPool pool) => Math.Min(PassLimits.Current.HeldBytes ?? long.MaxValue, pool.Budget / 2);

    /// <exception cref="MemoryBudgetException">There is no room for so many bytes more.</exception>
    public void Add(long bytes)
    {
        _reservation ??= _pool.Reserve();
        if (_reservation.Bytes + bytes > Most(_pool) || !_reservation.TryGrow(bytes))
            throw new MemoryBudgetException(
                $"{learner} needs all rows in memory at once, and they do not fit the memory budget of {_pool.Budget:N0} bytes. " +
                "Train on a part of the rows, or raise BatchPool.Shared.Budget.");
    }

    public void Dispose() => _reservation?.Dispose();
}
