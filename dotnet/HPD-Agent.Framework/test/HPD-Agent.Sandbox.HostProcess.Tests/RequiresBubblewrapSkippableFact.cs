using Xunit;

/// <summary>
/// [SkippableFact] that is also skipped (not failed) when the Linux sandbox backend needs bubblewrap and
/// it is not installed. The probe is shared with the Harness.Coding tests (linked RequiresBubblewrap.cs).
/// </summary>
internal sealed class RequiresBubblewrapSkippableFactAttribute : SkippableFactAttribute
{
    public RequiresBubblewrapSkippableFactAttribute()
    {
        if (BubblewrapAvailability.IsMissing) Skip = BubblewrapAvailability.MissingReason;
    }
}
