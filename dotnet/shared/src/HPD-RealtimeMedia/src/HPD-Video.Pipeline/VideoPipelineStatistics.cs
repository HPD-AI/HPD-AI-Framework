#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>What a pipeline has done, taken at one moment: a part for each direction it has.</summary>
public sealed record VideoPipelineStatistics
{
    /// <summary>Gets what was received, or null when the pipeline does not receive.</summary>
    public VideoReceiveStatistics? Receive { get; init; }

    /// <summary>Gets what was sent, or null when the pipeline does not send.</summary>
    public VideoSendStatistics? Send { get; init; }
}
