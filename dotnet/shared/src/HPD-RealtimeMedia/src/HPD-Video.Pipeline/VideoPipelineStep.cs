#nullable enable

namespace HPD.Video.Pipeline;

internal interface IVideoPipelineStep
{
    /// Does what is due at the provider's time, and returns the timestamp to be called again at, or null to wait for the signal.
    long? Step();
}
