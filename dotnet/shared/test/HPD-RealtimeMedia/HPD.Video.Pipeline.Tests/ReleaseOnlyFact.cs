#nullable enable

namespace HPD.Video.Pipeline.Tests;

/// <summary>Skips in Debug: the compiler's own allocations there are not the code's.</summary>
internal sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocations are measured in Release.";
#endif
    }
}

internal sealed class ReleaseOnlyTheoryAttribute : TheoryAttribute
{
    public ReleaseOnlyTheoryAttribute()
    {
#if DEBUG
        Skip = "Allocations are measured in Release.";
#endif
    }
}

[CollectionDefinition(nameof(AllocationCollection), DisableParallelization = true)]
public sealed class AllocationCollection;
