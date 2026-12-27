namespace HPD.Graph.Abstractions.Artifacts;

/// <summary>The rule every registry follows: one node produces an artifact.</summary>
public static class ArtifactProducers
{
    /// <summary>Returns <paramref name="producers"/>, or throws when there is more than one.</summary>
    public static IReadOnlyList<string> Single(ArtifactKey key, IReadOnlyList<string> producers)
    {
        ArgumentNullException.ThrowIfNull(producers);
        return producers.Count <= 1
            ? producers
            : throw new InvalidOperationException(
                $"Multiple nodes produce artifact '{key}': {string.Join(", ", producers)}. " +
                "Each artifact must have exactly one producer node.");
    }
}
