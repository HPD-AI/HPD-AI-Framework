#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>What a datagram is, by its first bytes (RFC 7983, and RFC 5761 section 4 for RTCP beside RTP).</summary>
internal enum DatagramKind
{
    Stun,
    Dtls,
    Rtp,
    Rtcp,
    Other
}

/// <summary>
/// A network between a browser-like peer and a call that can be cut: a UDP relay whose address takes the place of the call's
/// candidate. It records every datagram the call sends, as it arrives at the relay, whether the network is cut or not.
/// </summary>
internal sealed class CutRelay : IDisposable
{
    private readonly Socket front = Bind();
    private readonly Socket back = Bind();
    private readonly ConcurrentQueue<(long At, DatagramKind Kind, int PayloadType)> fromCall = new();
    private readonly ConcurrentQueue<(long At, DatagramKind Kind, int PayloadType)> fromPeer = new();
    private readonly Thread[] threads;
    private IPEndPoint? call;
    private EndPoint? peer;
    private volatile bool cut;
    private int requestsToLose;
    private volatile bool disposed;

    public CutRelay()
    {
        threads =
        [
            new Thread(() => Receive(front, (buffer, length, from) =>
            {
                peer = from;
                Record(fromPeer, buffer.AsSpan(0, length));
                if (!cut && Volatile.Read(ref call) is { } server)
                {
                    back.SendTo(buffer.AsSpan(0, length), server);
                }
            })) { IsBackground = true },
            new Thread(() => Receive(back, (buffer, length, _) =>
            {
                Record(fromCall, buffer.AsSpan(0, length));
                if (!cut && peer is { } to && !LosesRequest(buffer.AsSpan(0, length)))
                {
                    front.SendTo(buffer.AsSpan(0, length), to);
                }
            })) { IsBackground = true }
        ];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }
    }

    /// <summary>Gets or sets how many of the call's next STUN requests are lost; everything else passes.</summary>
    public int RequestsToLose
    {
        get => Volatile.Read(ref requestsToLose);
        set => Volatile.Write(ref requestsToLose, value);
    }

    /// <summary>Drops everything, both ways, while true.</summary>
    public bool Cut
    {
        set => cut = value;
    }

    /// <summary>Counts the call's datagrams of a kind, and of an RTP payload type, that arrived between two timestamps.</summary>
    public int Count(DatagramKind kind, long from = 0, long to = long.MaxValue, int? payloadType = null) =>
        Count(fromCall, kind, from, to, payloadType);

    /// <summary>Counts the peer's datagrams of a kind that arrived since a timestamp.</summary>
    public int CountFromPeer(DatagramKind kind, long from) => Count(fromPeer, kind, from, long.MaxValue, null);

    private static int Count(ConcurrentQueue<(long At, DatagramKind Kind, int PayloadType)> datagrams, DatagramKind kind, long from, long to, int? payloadType) =>
        datagrams.Count(datagram => datagram.Kind == kind && datagram.At >= from && datagram.At < to && (payloadType is null || datagram.PayloadType == payloadType));

    private static void Record(ConcurrentQueue<(long At, DatagramKind Kind, int PayloadType)> datagrams, ReadOnlySpan<byte> datagram)
    {
        DatagramKind kind = Kind(datagram);
        datagrams.Enqueue((Stopwatch.GetTimestamp(), kind, kind == DatagramKind.Rtp ? datagram[1] & 0x7F : -1));
    }

    /// <summary>Gives the peer an SDP of the call with the relay's candidate in place of the call's.</summary>
    public string Redirect(string sdp)
    {
        var lines = new List<string>();
        foreach (string line in sdp.Split("\r\n"))
        {
            if (!line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                lines.Add(line);
                continue;
            }

            // a=candidate:<foundation> <component> udp <priority> <address> <port> typ host ...
            string[] fields = line.Split(' ');
            if (fields[7] != "host" || !fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Volatile.Write(ref call, new IPEndPoint(IPAddress.Parse(fields[4]), int.Parse(fields[5], CultureInfo.InvariantCulture)));
            fields[5] = ((IPEndPoint)front.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
            lines.Add(string.Join(' ', fields));
        }

        return string.Join("\r\n", lines);
    }

    /// <summary>Takes the peer's candidates out of its SDP, so that the call learns of the peer only from what the relay sends it.</summary>
    public static string WithoutCandidates(string sdp) =>
        string.Join("\r\n", sdp.Split("\r\n")
            .Where(line => !line.StartsWith("a=candidate:", StringComparison.Ordinal) && line != "a=end-of-candidates"));

    public void Dispose()
    {
        disposed = true;
        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        front.Dispose();
        back.Dispose();
    }

    // A binding request (RFC 8489 section 5). Only the thread that receives from the call takes any.
    private bool LosesRequest(ReadOnlySpan<byte> datagram)
    {
        if (datagram is not [0, 1, ..] || Volatile.Read(ref requestsToLose) <= 0)
        {
            return false;
        }

        Interlocked.Decrement(ref requestsToLose);
        return true;
    }

    private static DatagramKind Kind(ReadOnlySpan<byte> datagram) => datagram switch
    {
        [<= 3, ..] => DatagramKind.Stun,
        [>= 20 and <= 63, ..] => DatagramKind.Dtls,
        [>= 128 and <= 191, >= 192 and <= 223, ..] => DatagramKind.Rtcp,
        [>= 128 and <= 191, ..] => DatagramKind.Rtp,
        _ => DatagramKind.Other
    };

    private static Socket Bind()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20 };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private void Receive(Socket socket, Action<byte[], int, EndPoint> forward)
    {
        byte[] buffer = new byte[65536];
        while (!disposed)
        {
            try
            {
                // Closing a UDP socket does not end a receive that waits on it on every system, so none waits for long.
                if (!socket.Poll(100_000, SelectMode.SelectRead))
                {
                    continue;
                }

                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length = socket.ReceiveFrom(buffer, ref from);
                forward(buffer, length, from);
            }
            catch (SocketException) when (!disposed)
            {
                // A peer that is gone answers a datagram with an ICMP error, which some systems report on the next receive.
            }
        }
    }
}
