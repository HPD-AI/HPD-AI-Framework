#nullable enable

using HPD.Media.Congestion;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The RFC 8083 circuit breaker's stop reaches the peer connection's owner (V-S2 design section 4.5): it is raised once as
/// <see cref="WebRtcPeerConnectionEventKind.CircuitBreakerStopped"/> with the trip, off the transport's locks, and does not change the connection's state.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    /// <summary>
    /// A real stop: the answerer sends no RTCP (a five-minute interval, and no feedback is negotiated), so the offerer's breaker trips on the RTCP timeout
    /// (RFC 8083 section 4.1, 3 x Td with Td at its 5 s floor) once it has sent media. This takes about fifteen seconds of real time.
    /// </summary>
    [Fact]
    public async Task ARealBreakerStop_RaisesCircuitBreakerStoppedOnce_WithTheTrip_AndLeavesTheConnectionConnected()
    {
        WebRtcPeerConnectionOptions silent = Options(PcmuOnly) with { Transport = new WebRtcTransportOptions { Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) } } };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(silent);
        WebRtcTransceiver local = Add(offerer);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        using var stop = new CancellationTokenSource();
        Task flowing = PumpAsync(local.Sender, stop.Token);
        Task drain = DrainAsync(Assert.Single(answerer.Transceivers).Receiver, stop.Token);

        WebRtcPeerConnectionEvent stopped = await NextEventOfKindAsync(offerer, WebRtcPeerConnectionEventKind.CircuitBreakerStopped, TimeSpan.FromSeconds(40));

        RtpCircuitBreakerTrip trip = Assert.NotNull(stopped.CircuitBreakerTrip);
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, trip.Reason);
        Assert.Equal(CircuitBreakerAction.Stop, trip.Action);
        Assert.Equal(TimeSpan.FromSeconds(15), trip.TriggeringInterval);
        Assert.Equal(trip, offerer.Transport.CircuitBreakerTrip);

        // Not a failure: ICE consent still holds the connection, which carries no media any more.
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);
        Assert.Equal(WebRtcPeerConnectionFailure.None, offerer.Failure);

        // Raised once.
        stop.Cancel();
        await Task.WhenAll(flowing, drain);
        await offerer.DisposeAsync();
        Assert.DoesNotContain(await DrainToClosedAsync(offerer), e => e.Kind == WebRtcPeerConnectionEventKind.CircuitBreakerStopped);
    }

    /// <summary>The transport's alert handler is the connection's: the stop is raised once, with no trip to read when the transport has none, and never after disposal.</summary>
    [Fact]
    public async Task TheTransportAlert_RaisesCircuitBreakerStoppedOnce_AndNothingAfterDisposal()
    {
        WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Options(PcmuOnly));

        connection.RaiseTransportAlertForTesting(RtpTransportAlert.KeyExpired);
        connection.RaiseTransportAlertForTesting(RtpTransportAlert.CircuitBreaker);
        connection.RaiseTransportAlertForTesting(RtpTransportAlert.CircuitBreaker);
        await connection.DisposeAsync();
        connection.RaiseTransportAlertForTesting(RtpTransportAlert.CircuitBreaker);

        List<WebRtcPeerConnectionEvent> events = await DrainToClosedAsync(connection);
        Assert.Single(events, e => e.Kind == WebRtcPeerConnectionEventKind.CircuitBreakerStopped);
    }
}
