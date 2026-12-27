namespace HPD.Graph.Abstractions.Artifacts;

/// <summary>
/// Defines retention rules for artifact versions.
/// Prevents unbounded growth of artifact registry in production.
/// A version that meets any of its rules is kept, and so is the latest version, whatever the rules say.
/// </summary>
public record RetentionPolicy
{
    /// <summary>
    /// Keep last N versions (null = unlimited).
    /// Example: KeepLastN = 10 → retain only 10 most recent versions.
    /// </summary>
    public int? KeepLastN { get; init; }

    /// <summary>
    /// Keep versions newer than this duration (null = unlimited).
    /// Example: KeepNewerThan = 30 days → delete versions older than 30 days.
    /// </summary>
    public TimeSpan? KeepNewerThan { get; init; }

    /// <summary>
    /// Custom predicate for version retention.
    /// Example: Keep versions tagged with "production" = true.
    /// Evaluated against ArtifactMetadata.
    /// </summary>
    public Func<ArtifactMetadata, bool>? KeepIf { get; init; }

    /// <summary>
    /// Factory: Keep last N versions only.
    /// </summary>
    public static RetentionPolicy KeepLast(int n)
    {
        if (n <= 0)
            throw new ArgumentException("Must keep at least 1 version", nameof(n));

        return new RetentionPolicy { KeepLastN = n };
    }

    /// <summary>
    /// Factory: Keep versions newer than specified duration.
    /// </summary>
    public static RetentionPolicy KeepRecent(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentException("Duration must be positive", nameof(duration));

        return new RetentionPolicy { KeepNewerThan = duration };
    }

    /// <summary>
    /// Factory: Keep the last N versions, and any others newer than the duration.
    /// </summary>
    public static RetentionPolicy Combine(int keepLastN, TimeSpan keepNewerThan)
    {
        if (keepLastN <= 0)
            throw new ArgumentException("Must keep at least 1 version", nameof(keepLastN));
        if (keepNewerThan <= TimeSpan.Zero)
            throw new ArgumentException("Duration must be positive", nameof(keepNewerThan));

        return new RetentionPolicy
        {
            KeepLastN = keepLastN,
            KeepNewerThan = keepNewerThan
        };
    }

    /// <summary>
    /// The versions of one artifact that this policy no longer keeps.
    /// </summary>
    /// <param name="versions">The artifact's versions.</param>
    /// <param name="latest">The latest version, which is always kept. It need not be the newest: undoing a change makes
    /// an older version the latest again.</param>
    /// <param name="now">The time ages are counted from.</param>
    public IReadOnlyList<string> SelectExpired(
        IReadOnlyDictionary<string, ArtifactMetadata> versions, string? latest, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(versions);
        return versions
            .OrderByDescending(pair => pair.Key == latest)
            .ThenByDescending(pair => pair.Value.CreatedAt)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Where((pair, position) => pair.Key != latest &&
                !(position < KeepLastN) &&
                !(now - pair.Value.CreatedAt < KeepNewerThan) &&
                KeepIf?.Invoke(pair.Value) != true)
            .Select(pair => pair.Key)
            .ToList();
    }

    /// <summary>
    /// Default retention policy: Keep last 10 versions OR 30 days (whichever is more).
    /// Recommended for production use.
    /// </summary>
    public static RetentionPolicy Default => new()
    {
        KeepLastN = 10,
        KeepNewerThan = TimeSpan.FromDays(30)
    };
}
