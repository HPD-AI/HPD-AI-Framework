#nullable enable

using System.Net;
using HPD.Media.Sctp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// A DTLS record in flight on the selected path while an ICE restart replaces and disposes that path: the record goes out
/// on the new path, and DTLS, the association and its channels carry on. A send failure would be fatal to the DTLS record
/// layer (an <c>internal_error</c> alert), so the restart must never surface as one. The race is forced, not timed: the
/// old path holds the send until the restart completed.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    [Fact]
    public async Task ADtlsRecordInFlight_WhenAnIceRestartDisposesItsPath_GoesOutOnTheNewPath_AndTheChannelsStayOpen()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(DataOptions(PcmuOnly));
        var paths = new List<HoldingPath>();
        offerer.SelectedPathWrapperForTesting = selected =>
        {
            var wrapped = new HoldingPath(selected);
            lock (paths)
            {
                paths.Add(wrapped);
            }

            return wrapped;
        };
        _ = offerer.AddTransceiver();
        Task<DataChannel> offererChannel = offerer.OpenDataChannelAsync(Reliable).AsTask();
        Task<DataChannel> answererChannel = answerer.OpenDataChannelAsync(Reliable).AsTask();
        await NegotiateAsync(offerer, answerer);
        DataChannel sender = await offererChannel.WaitAsync(Timeout);
        DataChannel receiver = await answererChannel.WaitAsync(Timeout);
        SctpAssociation association = offerer.Sctp!;
        await sender.SendAsync(Indexed(0, 100));
        Assert.Equal([0], await ReadIndexesAsync(receiver, 1));
        HoldingPath old = Assert.IsType<HoldingPath>(offerer.CurrentPath);

        // The next DTLS record waits inside the old path's send, as one that read the path just before the swap would.
        old.HoldNextDtlsSend();
        await sender.SendAsync(Indexed(1, 100));
        byte[] held = await old.Held.WaitAsync(Timeout);

        WebRtcLocalOffer again = await offerer.CreateOfferAsync(iceRestart: true);
        Task<WebRtcPeerConnectionEvent> moved = WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
        Assert.True((await answerer.SetRemoteOfferAsync(again.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, again.OfferId));
        await moved.WaitAsync(Timeout);
        HoldingPath current = Assert.IsType<HoldingPath>(offerer.CurrentPath);
        Assert.NotSame(old, current);
        Assert.True(old.Disposed);

        old.ReleaseHeld();

        // The old path refused the record (it was disposed) before sending it; the new path carried it.
        Assert.IsType<ObjectDisposedException>(await old.HeldFailure.WaitAsync(Timeout));
        Assert.Equal(0, old.HeldSent);

        // Delivered once: the next message follows it directly. Nothing closed.
        await sender.SendAsync(Indexed(2, 100));
        Assert.Equal([1, 2], await ReadIndexesAsync(receiver, 2));
        Assert.Contains(current.DtlsSent, sent => sent.AsSpan().SequenceEqual(held));
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);
        Assert.Equal(WebRtcPeerConnectionState.Connected, answerer.State);
        Assert.Same(association, offerer.Sctp);
        Assert.Equal(SctpAssociationState.Established, association.State);
        Assert.Equal(SctpAssociationState.Established, answerer.Sctp!.State);
        Assert.Equal(DataChannelState.Open, sender.State);
        Assert.Equal(DataChannelState.Open, receiver.State);
    }

    /// <summary>A selected path that can hold its next DTLS send (RFC 7983: first byte 20 to 63) until released.</summary>
    private sealed class HoldingPath(IDatagramPath inner) : IDatagramPath
    {
        private readonly TaskCompletionSource<byte[]> held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> heldFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte[]> dtlsSent = [];
        private int holdArmed;
        private int heldSent;
        private volatile bool disposed;

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public bool Disposed => disposed;

        /// <summary>Gets the held record, once a send is held.</summary>
        public Task<byte[]> Held => held.Task;

        /// <summary>Gets how the held send ended on this path: its exception, or null when it went out.</summary>
        public Task<Exception?> HeldFailure => heldFailure.Task;

        /// <summary>Gets 1 when the held record went out on this path.</summary>
        public int HeldSent => Volatile.Read(ref heldSent);

        /// <summary>Gets the DTLS datagrams this path sent.</summary>
        public List<byte[]> DtlsSent
        {
            get
            {
                lock (dtlsSent)
                {
                    return [.. dtlsSent];
                }
            }
        }

        public void HoldNextDtlsSend() => Volatile.Write(ref holdArmed, 1);

        public void ReleaseHeld() => release.TrySetResult();

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(destination, cancellationToken);

        public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            bool dtls = !payload.IsEmpty && payload.Span[0] is >= 20 and <= 63;
            if (dtls && Interlocked.Exchange(ref holdArmed, 0) == 1)
            {
                held.TrySetResult(payload.ToArray());
                await release.Task.ConfigureAwait(false);
                try
                {
                    await inner.SendAsync(payload, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    heldFailure.TrySetResult(exception);
                    throw;
                }

                Volatile.Write(ref heldSent, 1);
                heldFailure.TrySetResult(null);
                Record(payload);
                return;
            }

            await inner.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            if (dtls)
            {
                Record(payload);
            }
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            return inner.DisposeAsync();
        }

        private void Record(ReadOnlyMemory<byte> payload)
        {
            lock (dtlsSent)
            {
                dtlsSent.Add(payload.ToArray());
            }
        }
    }
}

/// <summary>
/// <see cref="IceControlledDatagramPath"/> sends racing its disposal (an ICE restart retiring the path): a send already in
/// the inner path completes as sent; a send after the disposal fails with the inner path's
/// <see cref="ObjectDisposedException"/> before anything is sent, never after.
/// </summary>
public sealed class IceControlledDatagramPathDisposalTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly byte[] Record = [23, 254, 253, 0, 1, 2, 3];

    [Fact]
    public async Task ASendInFlight_WhenThePathIsDisposed_CompletesAsSent()
    {
        var inner = new GatedInnerPath();
        IceControlledDatagramPath path = Create(inner);
        inner.HoldNextSend();
        Task sending = path.SendAsync(Record).AsTask();
        await inner.Entered.WaitAsync(Timeout);

        await path.DisposeAsync().AsTask().WaitAsync(Timeout);
        Assert.True(inner.Disposed);
        inner.Release();

        // The datagram went out before the disposal could stop it: the send reports success, not a failure after the fact.
        await sending.WaitAsync(Timeout);
        Assert.Equal([Record], inner.Sent);
    }

    [Fact]
    public async Task ASendAfterThePathIsDisposed_FailsWithTheInnerPathsObjectDisposedException_BeforeSending()
    {
        var inner = new GatedInnerPath();
        IceControlledDatagramPath path = Create(inner);
        await path.DisposeAsync().AsTask().WaitAsync(Timeout);

        ObjectDisposedException refused = await Assert.ThrowsAsync<ObjectDisposedException>(() => path.SendAsync(Record).AsTask().WaitAsync(Timeout));
        Assert.Equal(GatedInnerPath.Name, refused.ObjectName);
        Assert.Empty(inner.Sent);
    }

    private static IceControlledDatagramPath Create(IDatagramPath inner) => new(
        inner,
        new IceAgentState(IceCredentials.CreateRandom(), IceCredentials.CreateRandom(), IceRole.Controlled, tieBreaker: 1),
        [],
        new IceConsentOptions
        {
            SendChecks = false,
            KeepAliveInterval = TimeSpan.FromHours(1),
            DegradedTimeout = TimeSpan.FromHours(1),
            FailedTimeout = TimeSpan.FromHours(1)
        });

    /// <summary>An inner path that refuses sends once disposed (as <see cref="UdpDatagramPath"/> does) and can hold one send.</summary>
    private sealed class GatedInnerPath : IDatagramPath
    {
        public const string Name = "GatedInnerPath";

        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte[]> sent = [];
        private int holdArmed;
        private volatile bool disposed;

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 1);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 2);

        public PathState State => disposed ? PathState.Closed : PathState.Ready;

        public bool Disposed => disposed;

        public Task Entered => entered.Task;

        public List<byte[]> Sent
        {
            get
            {
                lock (sent)
                {
                    return [.. sent];
                }
            }
        }

        public void HoldNextSend() => Volatile.Write(ref holdArmed, 1);

        public void Release() => release.TrySetResult();

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return default;
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(Name);
            }

            if (Interlocked.Exchange(ref holdArmed, 0) == 1)
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }

            lock (sent)
            {
                sent.Add(payload.ToArray());
            }
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
