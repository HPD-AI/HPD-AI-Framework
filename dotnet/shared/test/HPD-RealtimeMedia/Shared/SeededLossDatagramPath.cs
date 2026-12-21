#nullable enable

using System.Net;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

/// <summary>
/// Test seam: wraps a selected path (<see cref="WebRtcPeerConnectionOptions.SelectedPathWrapperForTesting"/>) and drops a
/// seeded random fraction of its SRTP packets, in each direction on its own. STUN, DTLS and SRTCP always pass, so the
/// connection stays up and the receiver's NACKs and the sender's resends still cross; only media is lost. No allocation
/// per packet. Used only where a test installs it: nothing in production creates one.
/// </summary>
internal sealed class SeededLossDatagramPath : IDatagramPath
{
    private readonly IDatagramPath inner;
    private readonly double outboundLoss;
    private readonly double inboundLoss;
    private readonly Random outboundRandom;
    private readonly Random inboundRandom;
    private long outboundSeen;
    private long outboundDropped;
    private long inboundSeen;
    private long inboundDropped;

    /// <summary>Wraps <paramref name="inner"/>, dropping the given fractions (0 to 1) of outgoing and incoming SRTP packets, from <paramref name="seed"/>.</summary>
    public SeededLossDatagramPath(IDatagramPath inner, double outboundLoss, double inboundLoss, int seed)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegative(outboundLoss);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outboundLoss, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(inboundLoss);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(inboundLoss, 1);
        this.inner = inner;
        this.outboundLoss = outboundLoss;
        this.inboundLoss = inboundLoss;
        outboundRandom = new Random(seed);
        inboundRandom = new Random(seed ^ 0x5bd1e995);
    }

    /// <summary>Gets the SRTP packets sent through the path, dropped ones included.</summary>
    public long OutboundSeen => Interlocked.Read(ref outboundSeen);

    /// <summary>Gets the SRTP packets dropped instead of sent.</summary>
    public long OutboundDropped => Interlocked.Read(ref outboundDropped);

    /// <summary>Gets the SRTP packets received from the path, dropped ones included.</summary>
    public long InboundSeen => Interlocked.Read(ref inboundSeen);

    /// <summary>Gets the SRTP packets dropped instead of delivered.</summary>
    public long InboundDropped => Interlocked.Read(ref inboundDropped);

    /// <inheritdoc />
    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    /// <inheritdoc />
    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    /// <inheritdoc />
    public PathState State => inner.State;

    /// <inheritdoc />
    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => inner.ReadStateChangeAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken).ConfigureAwait(false);
            if (result.HasDatagram && IsSrtp(destination.Span[..result.BytesWritten]))
            {
                Interlocked.Increment(ref inboundSeen);
                if (ShouldDrop(inboundRandom, inboundLoss))
                {
                    Interlocked.Increment(ref inboundDropped);
                    continue;
                }
            }

            return result;
        }
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (IsSrtp(payload.Span))
        {
            Interlocked.Increment(ref outboundSeen);
            if (ShouldDrop(outboundRandom, outboundLoss))
            {
                Interlocked.Increment(ref outboundDropped);
                return ValueTask.CompletedTask;
            }
        }

        return inner.SendAsync(payload, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>An RTP packet (version 2; STUN starts with 0 to 3 and DTLS with 20 to 63) that is not RTCP (RFC 5761 section 4, RFC 7983).</summary>
    internal static bool IsSrtp(ReadOnlySpan<byte> datagram) =>
        datagram.Length > 12 && (datagram[0] & 0xC0) == 0x80 && (datagram[1] & 0x7F) is not (>= 64 and <= 95);

    private static bool ShouldDrop(Random random, double fraction)
    {
        if (fraction <= 0)
        {
            return false;
        }

        lock (random)
        {
            return random.NextDouble() < fraction;
        }
    }
}
