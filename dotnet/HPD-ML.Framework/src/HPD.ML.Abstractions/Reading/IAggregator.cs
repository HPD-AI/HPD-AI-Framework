namespace HPD.ML.Abstractions;

/// <summary>Something learned from a pass over the rows, for each of a number of groups.</summary>
public interface IAggregator
{
    /// <summary>The columns that it reads.</summary>
    IReadOnlyList<string> Columns { get; }

    /// <summary>Takes in a batch.</summary>
    /// <param name="groups">The group of each row, from 0; empty where everything is one group.</param>
    void Update(ColumnBatch batch, ReadOnlySpan<int> groups = default);

    /// <summary>Takes in what another of the same kind saw, which saw the rows after these.</summary>
    /// <param name="groups">The group here of each of the other's groups; empty where they are numbered alike.</param>
    void Merge(IAggregator other, ReadOnlySpan<int> groups = default);
}

public interface IAggregator<out TResult> : IAggregator
{
    /// <summary>The answer of each group; at least that of group 0.</summary>
    IReadOnlyList<TResult> Finish();
}
