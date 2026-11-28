#nullable enable

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Transport;

/// <summary>
/// An inclusive range of UDP ports, such as <c>50000-50100</c>, for media sockets that a firewall
/// opens by port. <see cref="BindUdpSocket"/> binds the first free port in the range.
/// </summary>
public sealed record UdpPortRange
{
    /// <summary>Initializes a range from <paramref name="first"/> to <paramref name="last"/>, both included.</summary>
    /// <param name="first">The first port, from 1 to 65535.</param>
    /// <param name="last">The last port, from <paramref name="first"/> to 65535.</param>
    /// <exception cref="ArgumentOutOfRangeException">A port is outside 1 to 65535, or <paramref name="last"/> is below <paramref name="first"/>.</exception>
    public UdpPortRange(int first, int last)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(first, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(first, IPEndPoint.MaxPort);
        ArgumentOutOfRangeException.ThrowIfLessThan(last, first);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(last, IPEndPoint.MaxPort);
        First = first;
        Last = last;
    }

    /// <summary>Gets the first port in the range.</summary>
    public int First { get; }

    /// <summary>Gets the last port in the range, included.</summary>
    public int Last { get; }

    /// <summary>Gets the number of ports in the range.</summary>
    public int Count => Last - First + 1;

    /// <summary>
    /// Creates a UDP socket bound to the first port in the range that is free on <paramref name="address"/>.
    /// </summary>
    /// <param name="address">The local address to bind, such as <see cref="IPAddress.Any"/>.</param>
    /// <returns>The bound socket, which the caller owns.</returns>
    /// <exception cref="IOException">Every port in the range is in use on <paramref name="address"/>; the message names the range.</exception>
    /// <exception cref="SocketException">The address cannot be bound for a reason other than a port in use.</exception>
    public Socket BindUdpSocket(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        SocketException? lastInUse = null;
        for (int port = First; port <= Last; port++)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(address, port));
                return socket;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                socket.Dispose();
                lastInUse = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new IOException(
            string.Create(CultureInfo.InvariantCulture, $"No free UDP port in {this} on {address}."),
            lastInUse);
    }

    /// <summary>Returns the range as <c>first-last</c>, such as <c>50000-50100</c>, or the single port.</summary>
    public override string ToString() => First == Last
        ? First.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{First}-{Last}");
}
