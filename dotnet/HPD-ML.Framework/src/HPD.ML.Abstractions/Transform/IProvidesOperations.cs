namespace HPD.ML.Abstractions;

/// <summary>A step that answers more than prediction, such as which items to recommend.</summary>
public interface IProvidesOperations : ITransform
{
    /// <summary>The names of the operations it answers.</summary>
    IReadOnlyList<string> OperationNames { get; }

    /// <summary>What each of them takes and gives.</summary>
    /// <param name="trainedOn">The columns that the step was trained on.</param>
    IReadOnlyList<ModelOperation> Operations(ISchema trainedOn);

    /// <summary>Answers one of them.</summary>
    /// <param name="operation">One of <see cref="OperationNames"/>.</param>
    /// <param name="rows">Rows with the columns that the operation takes.</param>
    /// <param name="settings">Every setting of the operation, checked.</param>
    IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings);
}
