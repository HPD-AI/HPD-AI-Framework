namespace HPD.Graph.Abstractions.Graph;

/// <summary>
/// How the upstream nodes of an edge's target must have settled for the edge to be followed. This is execution state,
/// not data, so it is not an expression.
/// </summary>
public enum UpstreamRule
{
    /// <summary>At least one upstream node succeeded. For fallback chains: try A, and B if A fails.</summary>
    OneSuccess,

    /// <summary>Every upstream node has finished, whatever its outcome. For aggregation.</summary>
    AllDone,

    /// <summary>Every upstream node has finished and at least one succeeded. For partial success.</summary>
    AllDoneOneSuccess
}
