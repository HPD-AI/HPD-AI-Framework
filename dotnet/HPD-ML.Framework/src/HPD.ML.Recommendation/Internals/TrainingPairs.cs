namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;

/// <summary>
/// What training works on: the two sides with their rows, and which items each user has, which the model keeps. The
/// latter are in memory whether the rows are or not.
/// </summary>
internal sealed class TrainingPairs(
    Side users, Side items, int[] seenStarts, int[] seenItems, List<IDisposable>? owned = null) : IDisposable
{
    public Side Users => users;
    public Side Items => items;
    public int[] SeenStarts => seenStarts;
    public int[] SeenItems => seenItems;

    /// <summary>What stays in memory where the rows do not: the numbers of all users and items, and counts of them.</summary>
    /// <exception cref="MemoryBudgetException">They do not fit the memory budget.</exception>
    public static void Room(MemoryReservation memory, int users, int items, int width)
    {
        // Twice the numbers, for the copy of the best round, and for each one its start, ridge and loss.
        long bytes = ((long)users + items) * (width * 2L * sizeof(double) + 32);
        if (!memory.TryGrow(bytes))
            throw new MemoryBudgetException(
                $"The factors of {users:N0} users and {items:N0} items need {bytes:N0} bytes in memory, which do not fit the memory " +
                $"budget of {BatchPool.Shared.Budget:N0} bytes. Only the rows may be larger than memory. Use fewer Factors, " +
                "train on fewer users and items, or raise BatchPool.Shared.Budget.");
    }

    public void Dispose()
    {
        foreach (var disposable in owned ?? [])
            disposable.Dispose();
    }
}
