#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Transport;
using Xunit;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// TURN allocation against a real TURN server, such as coturn. Runs only when HPD_TURN_URL
/// (for example <c>turn:10.20.0.2:3478</c>), HPD_TURN_USERNAME, and HPD_TURN_PASSWORD are set.
/// The test process must reach the server without NAT, because TURN permissions are per peer
/// address as the server sees it.
/// </summary>
public sealed class TurnServerIntegrationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [TurnServerFact]
    public async Task Allocation_RelaysChannelDataBothWaysAndRefreshesWhileThePathIsOpen()
    {
        IceServerOptions server = TurnServer.Options!;
        await using UdpTurnRelayAllocation allocation = await AllocateAsync(server);
        Assert.True(allocation.Lifetime > TimeSpan.Zero);

        using Socket peer = TurnServer.CreatePeerSocket();
        var peerEndPoint = (IPEndPoint)peer.LocalEndPoint!;
        IDatagramPath? path = await allocation.OpenChannelDataPathAsync(0x4000, peerEndPoint).AsTask().WaitAsync(TestTimeout);
        Assert.NotNull(path);
        await using (path)
        {
            // Refresh responses arrive on the path's socket, so the path is read throughout.
            using var reading = new CancellationTokenSource();
            var fromPeer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task reader = ReadFirstAsync(path, fromPeer, reading.Token);

            await path.SendAsync(Encoding.ASCII.GetBytes("to-peer"));
            byte[] buffer = new byte[1500];
            SocketReceiveFromResult atPeer = await peer
                .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0))
                .WaitAsync(TestTimeout);
            Assert.Equal("to-peer", Encoding.ASCII.GetString(buffer, 0, atPeer.ReceivedBytes));
            Assert.Equal(allocation.RelayedEndPoint, (IPEndPoint)atPeer.RemoteEndPoint);

            await peer.SendToAsync(Encoding.ASCII.GetBytes("from-peer"), SocketFlags.None, allocation.RelayedEndPoint);
            Assert.Equal("from-peer", await fromPeer.Task.WaitAsync(TestTimeout));

            Assert.True(await allocation.RefreshAsync(TimeSpan.FromSeconds(600)).AsTask().WaitAsync(TestTimeout));
            Assert.True(await allocation.BindChannelAsync(0x4000, peerEndPoint).AsTask().WaitAsync(TestTimeout));

            reading.Cancel();
            await reader;
        }
    }

    [TurnServerFact]
    public async Task Allocation_RetriesWithTheServersNewNonceAfterItGoesStale()
    {
        // Run coturn with a short nonce lifetime (--stale-nonce=2) so the first nonce has expired.
        IceServerOptions server = TurnServer.Options!;
        await using UdpTurnRelayAllocation allocation = await AllocateAsync(server);
        await Task.Delay(TimeSpan.FromSeconds(TurnServer.StaleNonceSeconds + 1));

        using Socket peer = TurnServer.CreatePeerSocket();
        Assert.True(await allocation.CreatePermissionAsync((IPEndPoint)peer.LocalEndPoint!).AsTask().WaitAsync(TestTimeout));
    }

    [TurnServerFact]
    public async Task Allocation_IsRefusedWithAWrongPassword()
    {
        IceServerOptions server = TurnServer.Options!;
        var wrong = new IceServerOptions { Uri = server.Uri, Username = server.Username, Credential = server.Credential + "-wrong" };
        UdpTurnRelayAllocation? allocation = await UdpTurnRelayAllocation.AllocateAsync(
            wrong,
            new IPEndPoint(IPAddress.Any, 0),
            refreshPolicy: new TurnRefreshPolicy { Enabled = false });
        Assert.Null(allocation);
    }

    private static async Task<UdpTurnRelayAllocation> AllocateAsync(IceServerOptions server)
    {
        UdpTurnRelayAllocation? allocation = await UdpTurnRelayAllocation
            .AllocateAsync(server, new IPEndPoint(IPAddress.Any, 0), refreshPolicy: new TurnRefreshPolicy { Enabled = false })
            .AsTask()
            .WaitAsync(TestTimeout);
        Assert.NotNull(allocation);
        return allocation;
    }

    private static async Task ReadFirstAsync(IDatagramPath path, TaskCompletionSource<string> first, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1500];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DatagramReceiveResult result = await path.ReceiveAsync(buffer, cancellationToken);
                if (!result.HasDatagram)
                {
                    return;
                }

                first.TrySetResult(Encoding.ASCII.GetString(buffer, 0, result.BytesWritten));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>Runs only when a real TURN server is configured through HPD_TURN_* variables.</summary>
public sealed class TurnServerFactAttribute : FactAttribute
{
    public TurnServerFactAttribute()
    {
        if (TurnServer.Options is null)
        {
            Skip = "No TURN server; set HPD_TURN_URL, HPD_TURN_USERNAME, and HPD_TURN_PASSWORD.";
        }
    }
}

internal static class TurnServer
{
    public static readonly IceServerOptions? Options = Load();

    public static int StaleNonceSeconds =>
        int.TryParse(Environment.GetEnvironmentVariable("HPD_TURN_STALE_NONCE_SECONDS"), out int seconds) ? seconds : 2;

    /// <summary>A UDP socket bound to the local address that routes to the TURN server.</summary>
    public static Socket CreatePeerSocket()
    {
        Uri uri = Options!.Uri;
        string[] hostPort = uri.AbsolutePath.Split(':');
        IPAddress serverAddress = Dns.GetHostAddresses(hostPort[0])[0];
        using var probe = new Socket(serverAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(new IPEndPoint(serverAddress, int.Parse(hostPort[1])));
        IPAddress local = ((IPEndPoint)probe.LocalEndPoint!).Address;

        var socket = new Socket(serverAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(local, 0));
        return socket;
    }

    private static IceServerOptions? Load()
    {
        string? url = Environment.GetEnvironmentVariable("HPD_TURN_URL");
        string? username = Environment.GetEnvironmentVariable("HPD_TURN_USERNAME");
        string? password = Environment.GetEnvironmentVariable("HPD_TURN_PASSWORD");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        return new IceServerOptions { Uri = new Uri(url), Username = username, Credential = password };
    }
}
