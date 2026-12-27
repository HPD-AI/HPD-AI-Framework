#nullable enable

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Tests that measure the process or the machine: nothing else of this assembly runs beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VideoMeasurementCollection
{
    public const string Name = "VideoMeasurement";
}
