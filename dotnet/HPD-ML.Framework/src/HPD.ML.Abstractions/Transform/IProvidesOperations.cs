namespace HPD.ML.Abstractions;

/// <summary>A step that answers more than prediction, such as which items to recommend.</summary>
public interface IProvidesOperations : ITransform
{
    /// <summary>The names of the operations it answers.</summary>
    IReadOnlyList<string> OperationNames { get; }

    /// <summary>What each of them takes and gives.</summary>
    /// <param name="trainedOn">The columns that the step was trained on.</param>
    IReadOnlyList<ModelOperation> Operations(DataSchema trainedOn);

    /// <summary>Answers one of them.</summary>
    /// <param name="operation">One of <see cref="OperationNames"/>.</param>
    /// <param name="rows">Rows with the columns that the operation takes.</param>
    /// <param name="settings">Every setting of the operation, checked.</param>
    IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings);
}

/// <summary>A step with operations that carry state, so that rows can be given to them as they arrive.</summary>
public interface IProvidesSessions : IProvidesOperations
{
    /// <summary>The step that sees the rows of a session, set up as the settings say.</summary>
    IScanning Scanning(string operation, IReadOnlyDictionary<string, object> settings);

    /// <summary>
    /// What the operation gives after some rows: <paramref name="last"/> is the answer of that step to the newest one, or
    /// null if none was just given (the batch stays the caller's), and <paramref name="rows"/> counts all that the session has seen.
    /// </summary>
    IDataHandle Answer(string operation, ColumnBatch? last, long rows);
}
