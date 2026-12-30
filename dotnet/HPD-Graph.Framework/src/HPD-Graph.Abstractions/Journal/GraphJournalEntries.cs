namespace HPD.Graph.Abstractions.Journal;

/// <summary>Helpers for journal stores.</summary>
public static class GraphJournalEntries
{
    /// <summary>
    /// Checks an append a store is about to make: the entries are numbered on from <paramref name="expectedSequence"/>,
    /// a journal starts with <see cref="ExecutionStartedEntry"/>, and nothing follows <see cref="ExecutionEndedEntry"/>.
    /// </summary>
    /// <param name="executionId">The execution whose journal it is.</param>
    /// <param name="expectedSequence">The number of entries the journal holds.</param>
    /// <param name="entries">The entries to append.</param>
    /// <param name="ended">Whether the last entry the journal holds is <see cref="ExecutionEndedEntry"/>.</param>
    /// <exception cref="InvalidOperationException">The append would make the journal invalid.</exception>
    public static void ValidateAppend(
        string executionId,
        long expectedSequence,
        IReadOnlyList<GraphJournalEntry> entries,
        bool ended)
    {
        if (entries.Count == 0)
            return;
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Sequence != expectedSequence + index)
                throw new InvalidOperationException(
                    $"Journal entry {index} of the append to '{executionId}' has sequence {entries[index].Sequence}; expected {expectedSequence + index}.");
            if (entries[index] is ExecutionStartedEntry && expectedSequence + index != 0)
                throw new InvalidOperationException($"Journal of '{executionId}' can start only once.");
        }

        if (expectedSequence == 0 && entries[0] is not ExecutionStartedEntry)
            throw new InvalidOperationException($"Journal of '{executionId}' must start with execution_started.");
        if (ended)
            throw new InvalidOperationException($"Journal of '{executionId}' has ended.");
        for (var index = 0; index < entries.Count - 1; index++)
        {
            if (entries[index] is ExecutionEndedEntry)
                throw new InvalidOperationException($"Nothing can follow execution_ended in the journal of '{executionId}'.");
        }
    }

    /// <summary>Writes the entry's live values as JSON where they can be.</summary>
    public static GraphJournalEntry Freeze(GraphJournalEntry entry) => Transform(entry, value => value.Freeze());

    /// <summary>Rebuilds an entry with each of its values replaced.</summary>
    public static GraphJournalEntry Transform(GraphJournalEntry entry, Func<GraphJournalValue, GraphJournalValue> map)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(map);
        return entry switch
        {
            ExecutionStartedEntry started => started with { Input = Map(started.Input, map) },
            NodeSettledEntry settled => settled with { Commit = Transform(settled.Commit, map) },
            NodeSuspendedEntry suspended => suspended with
            {
                Outputs = suspended.Outputs is null ? null : suspended.Outputs.ToDictionary(pair => pair.Key, pair => map(pair.Value)),
                ResumeValue = suspended.ResumeValue is null ? null : map(suspended.ResumeValue)
            },
            SuspensionAnsweredEntry answered => answered with
            {
                Answer = answered.Answer with
                {
                    Outputs = answered.Answer.Outputs is null ? null : Map(answered.Answer.Outputs, map)
                }
            },
            _ => entry
        };
    }

    /// <summary>Rebuilds a commit with each of its values replaced.</summary>
    public static GraphNodeCommit Transform(GraphNodeCommit commit, Func<GraphJournalValue, GraphJournalValue> map) =>
        commit with
        {
            Writes = commit.Writes.Select(write => write.Value is null ? write : write with { Value = map(write.Value) }).ToList(),
            SharedData = Map(commit.SharedData, map)
        };

    private static Dictionary<string, GraphJournalValue> Map(
        IReadOnlyDictionary<string, GraphJournalValue> values,
        Func<GraphJournalValue, GraphJournalValue> map) =>
        values.ToDictionary(pair => pair.Key, pair => map(pair.Value), StringComparer.Ordinal);
}
