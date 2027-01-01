namespace HPD.ML.Abstractions;

/// <summary>
/// Something learned from a pass over the rows, for each of a number of groups. Its answers are columns with a row for
/// each group, and what it has seen can be written out and taken up again.
/// </summary>
public interface IAggregator
{
    /// <summary>The columns that it reads.</summary>
    IReadOnlyList<string> Columns { get; }

    /// <summary>The columns that <see cref="Finish"/> writes.</summary>
    IReadOnlyList<DataField> Outputs { get; }

    /// <summary>The number of groups that it holds anything of: one more than the highest.</summary>
    int Groups { get; }

    /// <summary>About how much memory it holds, to reserve from a budget.</summary>
    long Bytes { get; }

    /// <summary>Takes in a batch.</summary>
    /// <param name="groups">The group of each row, from 0; empty where everything is one group.</param>
    void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default);

    /// <summary>Takes in what another of the same kind saw, which saw the rows after these.</summary>
    /// <param name="groups">The group here of each of the other's groups; empty where they are numbered alike.</param>
    void Merge(IAggregator other, ReadOnlySpan<int> groups = default);

    /// <summary>
    /// The answers of the groups from 0 to <paramref name="groups"/> - 1, one column for each of <see cref="Outputs"/>,
    /// which the caller disposes. It changes nothing.
    /// </summary>
    /// <param name="groups">At least <see cref="Groups"/>; further ones are groups of no rows.</param>
    ColumnData[] Finish(int groups, BatchPool? pool = null);

    /// <summary>Writes what has been seen.</summary>
    void Save(BinaryWriter to);

    /// <summary>Puts what <see cref="Save"/> wrote in place of what this holds. It must be of the same kind.</summary>
    /// <exception cref="InvalidDataException">It is not what an aggregator of this kind wrote.</exception>
    void Load(BinaryReader from);
}

/// <summary>An aggregator whose answer for a group is also one .NET value.</summary>
public interface IAggregator<out TResult> : IAggregator
{
    /// <summary>The answer of a group; of one without rows, that of no rows.</summary>
    TResult Result(int group = 0);
}
