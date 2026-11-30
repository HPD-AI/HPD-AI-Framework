#nullable enable

namespace HPD.Audio.Calls.Tests;

/// <summary>
/// The call model values added for media-service routes (design T-S9 N3): <see cref="AudioCallFailure.ConnectionLost"/> and
/// <see cref="DtmfSource.DataChannel"/>.
/// </summary>
public sealed class CallModelAdditionsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConnectionLost_HasItsWireName_AndMetricName()
    {
        Assert.Equal("\"connection_lost\"", System.Text.Json.JsonSerializer.Serialize(AudioCallFailure.ConnectionLost, CallsJsonContext.Default.AudioCallFailure));
        Assert.Equal(AudioCallFailure.ConnectionLost, System.Text.Json.JsonSerializer.Deserialize("\"connection_lost\"", CallsJsonContext.Default.AudioCallFailure));
        Assert.Equal("connection_lost", AudioCallMetrics.FailureName(AudioCallFailure.ConnectionLost));
    }

    [Fact]
    public void ExistingValues_KeepTheirNumbers()
    {
        // New values are appended: stored and transmitted numbers of the existing values do not move.
        Assert.Equal(17, (int)AudioCallFailure.NotAcceptable);
        Assert.Equal(18, (int)AudioCallFailure.ConnectionLost);
        Assert.Equal(3, (int)DtmfSource.SipInfo);
        Assert.Equal(4, (int)DtmfSource.DataChannel);
    }

    [Fact]
    public void DataChannelDigit_IsOutOfBand_AndSuppressesTheSameInBandDigit()
    {
        var dedup = new DtmfDeduplicator();
        var delivered = new List<DtmfEvent>();

        dedup.Add(new DtmfEvent(DtmfDigit.Seven, DtmfSource.InBand, T0, TimeSpan.FromMilliseconds(100)), T0.AddMilliseconds(100), delivered.Add);
        dedup.Add(new DtmfEvent(DtmfDigit.Seven, DtmfSource.DataChannel, T0.AddMilliseconds(150), null), T0.AddMilliseconds(150), delivered.Add);
        dedup.Release(T0.AddSeconds(1), delivered.Add);

        DtmfEvent digit = Assert.Single(delivered);
        Assert.Equal(DtmfSource.DataChannel, digit.Source);
        Assert.Null(digit.Duration);
        Assert.Equal(1, dedup.SuppressedCount);
    }
}
