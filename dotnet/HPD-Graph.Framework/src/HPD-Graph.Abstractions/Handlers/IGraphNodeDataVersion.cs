namespace HPD.Graph.Abstractions.Handlers;

/// <summary>
/// Implemented by a handler that reads something its inputs do not hold, such as the contents of a file or the rows
/// of a table. The version it reports is part of the node's fingerprint, so a cached result is reused only while that
/// data is the same.
/// </summary>
/// <remarks>
/// It is asked before every run of the node, also when the result then comes from the cache, so it should cost much
/// less than running the node: a hash of a file, a row count with the newest timestamp, an ETag.
/// </remarks>
public interface IGraphNodeDataVersion<TContext> where TContext : class
{
    /// <summary>
    /// The version of the data the node would read now: the same text for the same data, and another when it changed.
    /// </summary>
    ValueTask<string> GetDataVersionAsync(
        TContext context,
        HandlerInputs inputs,
        CancellationToken cancellationToken = default);
}
