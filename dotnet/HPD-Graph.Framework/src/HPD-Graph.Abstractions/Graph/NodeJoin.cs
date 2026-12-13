namespace HPD.Graph.Abstractions.Graph;

/// <summary>When a node with several incoming edges runs.</summary>
public enum NodeJoin
{
    /// <summary>When any incoming edge from a completed node holds. Dependencies that were skipped or failed are passed over.</summary>
    Any,

    /// <summary>
    /// Only when every node it depends on (the sources of its incoming edges, back edges aside) succeeded. If one was
    /// skipped or failed, the node is skipped, with <see cref="Execution.SkipReason.DependencySkipped"/> or
    /// <see cref="Execution.SkipReason.DependencyFailed"/> naming that dependency, and its incoming edge conditions are
    /// not evaluated; so a condition never reads the output of a node that did not run. The skip carries on to
    /// dependents that join the same way. A node with an incoming edge that has an <see cref="Edge.Upstream"/> rule is
    /// decided by its edges instead, as with <see cref="Any"/>: the rule says which outcomes of its dependencies it
    /// accepts.
    /// </summary>
    AllSucceeded
}
