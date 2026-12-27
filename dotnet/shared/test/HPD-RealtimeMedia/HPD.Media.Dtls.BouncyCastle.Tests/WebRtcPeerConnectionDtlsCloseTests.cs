#nullable enable

using System.Diagnostics;
using HPD.Media.Sctp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// A peer's DTLS close ends the DTLS transport (W3C WebRTC section 5.5: <c>close_notify</c> and a fatal alert make the DTLS transport
/// <c>closed</c>), with or without a data channel, raises <see cref="WebRtcPeerConnectionEventKind.RemoteClosed"/> once, and leaves
/// the peer connection's own state to the W3C rules (V-S2 design section 7).
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerCloseNotify_RaisesRemoteClosed_WithAndWithoutADataChannel(bool dataChannel)
    {
        WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        await ConnectAsync(offerer, answerer, dataChannel);
        Assert.Equal(WebRtcDtlsTransportState.Connected, answerer.DtlsTransportState);
        if (dataChannel)
        {
            Assert.Equal(SctpAssociationState.Established, answerer.Sctp!.State);
        }

        var clock = Stopwatch.StartNew();
        // The peer's close is timed from the start of its disposal: that sends close_notify, while the disposal itself waits on the provider's reader.
        Task disposing = offerer.DisposeAsync().AsTask();
        WebRtcPeerConnectionEvent closed = await NextEventOfKindAsync(answerer, WebRtcPeerConnectionEventKind.RemoteClosed, CloseDeadline);

        output.WriteLine($"remote close seen after {clock.Elapsed}");
        Assert.True(clock.Elapsed < CloseDeadline, $"took {clock.Elapsed}");
        Assert.Equal(SecureApplicationDataCloseKind.CloseNotify, closed.DtlsClose);
        Assert.Contains("close_notify", closed.Message, StringComparison.Ordinal);
        Assert.Equal(WebRtcDtlsTransportState.Closed, answerer.DtlsTransportState);
        await disposing.WaitAsync(Timeout);

        // W3C section 4.4.2: a closed DTLS transport does not force the connection state, and it is not a failure.
        Assert.Equal(WebRtcPeerConnectionState.Connected, answerer.State);
        Assert.Equal(WebRtcPeerConnectionFailure.None, answerer.Failure);
        if (dataChannel)
        {
            await WaitUntilAsync(() => answerer.Sctp!.State == SctpAssociationState.Closed);
        }

        // Raised once.
        await answerer.DisposeAsync();
        List<WebRtcPeerConnectionEvent> rest = await DrainToClosedAsync(answerer);
        Assert.DoesNotContain(rest, e => e.Kind == WebRtcPeerConnectionEventKind.RemoteClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerFatalAlert_RaisesRemoteClosed_WithAndWithoutADataChannel(bool dataChannel)
    {
        // The alert is injected where the provider reports it (SecureApplicationDataCloseKind.Alert), on the receiver of the association.
        var injected = new AlertInjectingHandshake(BouncyCastleDtlsSrtpHandshake.ForCalls());
        WebRtcPeerConnectionOptions options = (dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly)) with { Dtls = injected.ForRole };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(options);
        await ConnectAsync(offerer, answerer, dataChannel);

        injected.Inject(SecureApplicationDataCloseKind.Alert, "the peer sent the fatal alert bad_record_mac");
        WebRtcPeerConnectionEvent closed = await NextEventOfKindAsync(answerer, WebRtcPeerConnectionEventKind.RemoteClosed, CloseDeadline);

        Assert.Equal(SecureApplicationDataCloseKind.Alert, closed.DtlsClose);
        Assert.Contains("bad_record_mac", closed.Message, StringComparison.Ordinal);
        Assert.Equal(WebRtcDtlsTransportState.Closed, answerer.DtlsTransportState);
        Assert.Equal(WebRtcPeerConnectionState.Connected, answerer.State);
        Assert.Equal(WebRtcPeerConnectionFailure.None, answerer.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalDispose_RaisesNoRemoteClosed_AndClosesTheDtlsTransport(bool dataChannel)
    {
        WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        try
        {
            await ConnectAsync(offerer, answerer, dataChannel);
            await offerer.DisposeAsync();
            List<WebRtcPeerConnectionEvent> events = await DrainToClosedAsync(offerer);

            Assert.DoesNotContain(events, e => e.Kind == WebRtcPeerConnectionEventKind.RemoteClosed);
            Assert.Equal(WebRtcDtlsTransportState.Closed, offerer.DtlsTransportState);
            Assert.Equal(WebRtcPeerConnectionState.Closed, offerer.State);
        }
        finally
        {
            await answerer.DisposeAsync();
            await offerer.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalDispose_FinishesPromptly_NotAfterTheReadersPoll(bool dataChannel)
    {
        WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(dataChannel ? DataOptions(PcmuOnly) : Options(PcmuOnly));
        await ConnectAsync(offerer, answerer, dataChannel);

        var clock = Stopwatch.StartNew();
        await offerer.DisposeAsync();

        output.WriteLine($"dispose took {clock.Elapsed}");
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task DataChannelSectionNegotiatedAfterDtls_HandsTheAssociationFromTheDrainLoopToSctp_AndALaterCloseNotifyStillRaisesRemoteClosedOnce()
    {
        WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        _ = Add(offerer);
        Task<DataChannel> openingAtOfferer = offerer.OpenDataChannelAsync(Reliable).AsTask();
        Task<DataChannel> openingAtAnswerer = answerer.OpenDataChannelAsync(Reliable).AsTask();
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        // The first answer refuses the data channel section (port 0, out of the bundle): DTLS comes up with no SCTP, so the drain loop reads.
        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        string refused = System.Text.RegularExpressions.Regex.Replace(answer, "m=application 9 ", "m=application 0 ");
        refused = System.Text.RegularExpressions.Regex.Replace(refused, "(a=group:BUNDLE 0) 1", "$1");
        Assert.NotEqual(answer, refused);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(refused, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.False(offerer.DataChannel!.Accepted);
        Assert.NotEqual(SctpAssociationState.Established, offerer.Sctp!.State);

        // A second exchange accepts it: the association moves from the drain loop to SCTP.
        WebRtcLocalOffer second = await offerer.CreateOfferAsync();
        Assert.Equal(WebRtcSessionStatus.Success, (await answerer.SetRemoteOfferAsync(second.Description.Sdp)).Status);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, second.OfferId));
        DataChannel[] channels = await Task.WhenAll(openingAtOfferer, openingAtAnswerer).WaitAsync(Timeout);
        await channels[0].SendAsync(new byte[] { 1, 2, 3 });
        Assert.True(offerer.DataChannel.Accepted);
        Assert.Equal(SctpAssociationState.Established, offerer.Sctp.State);

        Task disposing = offerer.DisposeAsync().AsTask();
        await NextEventOfKindAsync(answerer, WebRtcPeerConnectionEventKind.RemoteClosed, CloseDeadline);
        await disposing.WaitAsync(Timeout);
        await answerer.DisposeAsync();
        Assert.DoesNotContain(await DrainToClosedAsync(answerer), e => e.Kind == WebRtcPeerConnectionEventKind.RemoteClosed);
    }

    [Fact]
    public async Task ADtlsProviderWithoutApplicationData_KeepsTheOldBehaviour_NothingReadsAndNothingIsRaised()
    {
        var withoutData = new AlertInjectingHandshake(BouncyCastleDtlsSrtpHandshake.ForCalls(), dropApplicationData: true);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { Dtls = withoutData.ForRole });
        await ConnectAsync(offerer, answerer, dataChannel: false);

        Assert.Equal(WebRtcDtlsTransportState.Connected, answerer.DtlsTransportState);
        Assert.Equal(WebRtcPeerConnectionState.Connected, answerer.State);
    }

    private static async Task ConnectAsync(WebRtcPeerConnection offerer, WebRtcPeerConnection answerer, bool dataChannel)
    {
        _ = Add(offerer);
        Task<DataChannel>[] opening = dataChannel
            ? [offerer.OpenDataChannelAsync(Reliable).AsTask(), answerer.OpenDataChannelAsync(Reliable).AsTask()]
            : [];
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        await Task.WhenAll(opening).WaitAsync(Timeout);
    }

    private static async Task<WebRtcPeerConnectionEvent> NextEventOfKindAsync(WebRtcPeerConnection connection, WebRtcPeerConnectionEventKind kind, TimeSpan within)
    {
        using var timeout = new CancellationTokenSource(within);
        while (await connection.ReadEventAsync(timeout.Token) is { } next)
        {
            if (next.Kind == kind)
            {
                return next;
            }
        }

        throw new InvalidOperationException("The events ended before " + kind + ".");
    }

    private static async Task<List<WebRtcPeerConnectionEvent>> DrainToClosedAsync(WebRtcPeerConnection connection)
    {
        var events = new List<WebRtcPeerConnectionEvent>();
        using var timeout = new CancellationTokenSource(Timeout);
        while (await connection.ReadEventAsync(timeout.Token) is { } next)
        {
            events.Add(next);
            if (next.Kind == WebRtcPeerConnectionEventKind.Closed)
            {
                break;
            }
        }

        return events;
    }

    /// <summary>
    /// Wraps the real handshake. Its association's receiver can be made to report the end of the association (an alert, which a real
    /// peer produces only from a failing record), and it can hide the association to model a provider that does not keep it.
    /// </summary>
    private sealed class AlertInjectingHandshake(Func<DtlsRole, ISecureHandshake> inner, bool dropApplicationData = false)
    {
        private readonly TaskCompletionSource<SecureApplicationDataReceiveResult> injected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool drop = dropApplicationData;

        public ISecureHandshake ForRole(DtlsRole role) => new Handshake(inner(role), this);

        public void Inject(SecureApplicationDataCloseKind kind, string reason) =>
            injected.TrySetResult(SecureApplicationDataReceiveResult.Closed(kind, reason));

        private sealed class Handshake(ISecureHandshake real, AlertInjectingHandshake owner) : ISecureHandshake
        {
            public async ValueTask<SecureHandshakeResult> HandshakeAsync(
                IDatagramPath path, LocalCertificate localCertificate, SecureHandshakeOptions options, CancellationToken cancellationToken = default)
            {
                SecureHandshakeResult result = await real.HandshakeAsync(path, localCertificate, options, cancellationToken);
                if (result.ApplicationData is not { } data)
                {
                    return result;
                }

                if (owner.drop)
                {
                    await data.DisposeAsync();
                    return result with { ApplicationData = null };
                }

                return result with { ApplicationData = new Injecting(data, owner.injected) };
            }
        }

        private sealed class Injecting(ISecureApplicationDataTransport inner, TaskCompletionSource<SecureApplicationDataReceiveResult> injected) : ISecureApplicationDataTransport
        {
            public int MaximumPayloadSize => inner.MaximumPayloadSize;

            public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => inner.SendAsync(payload, cancellationToken);

            public async ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
            {
                Task<SecureApplicationDataReceiveResult> real = inner.ReceiveAsync(destination, cancellationToken).AsTask();
                Task first = await Task.WhenAny(real, injected.Task).WaitAsync(cancellationToken);
                return first == injected.Task ? await injected.Task : await real;
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
