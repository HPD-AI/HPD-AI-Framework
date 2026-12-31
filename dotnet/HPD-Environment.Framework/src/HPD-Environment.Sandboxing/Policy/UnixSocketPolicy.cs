namespace HPD.Environment.Sandboxing.Policy;

internal sealed record UnixSocketPolicy
{
    public bool AllowAll { get; init; }
    public IReadOnlyList<string> AllowedPaths { get; init; } = [];
}
