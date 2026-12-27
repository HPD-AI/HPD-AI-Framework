#nullable enable

namespace HPD.Calls.Tests;

/// <summary>
/// The call model values added for media-service routes (design T-S9 N3): <see cref="CallFailure.ConnectionLost"/> and
/// <see cref="DtmfSource.DataChannel"/>.
/// </summary>
public sealed class CallModelAdditionsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A host closes a call as soon as it has failed. Whoever waits for the connection still learns why it failed, not that the call was closed.
    /// </summary>
    [Fact]
    public async Task ACallClosedTheMomentItFails_StillSaysWhyItFailed()
    {
        for (int run = 0; run < 5000; run++)
        {
            var call = new TestCall("call");
            Task closer = Task.Run(async () =>
            {
                SpinWait.SpinUntil(() => call.State == CallState.Failed);
                await call.DisposeAsync();
            });
            call.FailWith(CallFailure.Declined);
            CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync());
            Assert.Equal(CallFailure.Declined, failure.Reason);
            await closer;
        }
    }

    [Fact]
    public void ConnectionLost_HasItsWireName_AndMetricName()
    {
        Assert.Equal("\"connection_lost\"", System.Text.Json.JsonSerializer.Serialize(CallFailure.ConnectionLost, CallsJsonContext.Default.CallFailure));
        Assert.Equal(CallFailure.ConnectionLost, System.Text.Json.JsonSerializer.Deserialize("\"connection_lost\"", CallsJsonContext.Default.CallFailure));
        Assert.Equal("connection_lost", CallMetrics.FailureName(CallFailure.ConnectionLost));
    }

    // Design 7.1 and 13: the refusal a route gives for a kind of media it does not carry.
    [Fact]
    public void MediaNotSupported_HasItsWireName_AndMetricName_AndIsAppended()
    {
        Assert.Equal("\"media_not_supported\"", System.Text.Json.JsonSerializer.Serialize(CallFailure.MediaNotSupported, CallsJsonContext.Default.CallFailure));
        Assert.Equal(CallFailure.MediaNotSupported, System.Text.Json.JsonSerializer.Deserialize("\"media_not_supported\"", CallsJsonContext.Default.CallFailure));
        Assert.Equal("media_not_supported", CallMetrics.FailureName(CallFailure.MediaNotSupported));
        Assert.Equal(19, (int)CallFailure.MediaNotSupported);
    }

    [Fact]
    public void ExistingValues_KeepTheirNumbers()
    {
        // New values are appended: stored and transmitted numbers of the existing values do not move.
        Assert.Equal(17, (int)CallFailure.NotAcceptable);
        Assert.Equal(18, (int)CallFailure.ConnectionLost);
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
