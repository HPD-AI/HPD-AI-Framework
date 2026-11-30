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
        await using TurnRelayAllocation allocation = await AllocateAsync(server);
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
        await using TurnRelayAllocation allocation = await AllocateAsync(server);
        await Task.Delay(TimeSpan.FromSeconds(TurnServer.StaleNonceSeconds + 1));

        using Socket peer = TurnServer.CreatePeerSocket();
        Assert.True(await allocation.CreatePermissionAsync((IPEndPoint)peer.LocalEndPoint!).AsTask().WaitAsync(TestTimeout));
    }

    [TurnServerFact]
    public async Task Allocation_IsRefusedWithAWrongPassword()
    {
        IceServerOptions server = TurnServer.Options!;
        var wrong = new IceServerOptions { Uri = server.Uri, Username = server.Username, Credential = server.Credential + "-wrong" };
        TurnRelayAllocation? allocation = await TurnRelayAllocation.AllocateAsync(
            wrong,
            new IPEndPoint(IPAddress.Any, 0),
            refreshPolicy: new TurnRefreshPolicy { Enabled = false });
        Assert.Null(allocation);
    }

    /// <summary>
    /// TURN over TCP or TLS against the real server: the allocation's control plane (allocate, permission, channel bind,
    /// refresh, delete) over the stream, and refusal of a wrong password. Runs when HPD_TURN_TCP_URL or HPD_TURN_TLS_URL is
    /// set; it needs no route to the server's relayed addresses, so it also runs through a container's port mapping.
    /// </summary>
    [StreamTurnServerFact(IceServerTransport.Tcp)]
    public Task StreamAllocation_OverTcp_PermitsBindsRefreshesAndDeletes() => AssertStreamAllocationAsync(IceServerTransport.Tcp);

    [StreamTurnServerFact(IceServerTransport.Tls)]
    public Task StreamAllocation_OverTls_PermitsBindsRefreshesAndDeletes() => AssertStreamAllocationAsync(IceServerTransport.Tls);

    private static async Task AssertStreamAllocationAsync(IceServerTransport transport)
    {
        IceServerOptions server = TurnServer.StreamOptions(transport)!;
        await using TurnRelayAllocation allocation = await AllocateAsync(server);
        Assert.Equal(transport, allocation.Transport);
        Assert.True(allocation.Lifetime > TimeSpan.Zero);
        var peer = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5000);
        Assert.True(await allocation.CreatePermissionAsync(peer).AsTask().WaitAsync(TestTimeout));
        Assert.True(await allocation.BindChannelAsync(0x4000, peer).AsTask().WaitAsync(TestTimeout));
        Assert.True(await allocation.RefreshAsync(TimeSpan.FromSeconds(600)).AsTask().WaitAsync(TestTimeout));
        Assert.True(await allocation.BindChannelAsync(0x4000, peer).AsTask().WaitAsync(TestTimeout));

        var wrong = new IceServerOptions { Uri = server.Uri, Username = server.Username, Credential = server.Credential + "-wrong", Tls = server.Tls };
        Assert.Null(await TurnRelayAllocation.AllocateAsync(wrong, new IPEndPoint(IPAddress.Any, 0), refreshPolicy: new TurnRefreshPolicy { Enabled = false }));
    }

    private static async Task<TurnRelayAllocation> AllocateAsync(IceServerOptions server)
    {
        TurnRelayAllocation? allocation = await TurnRelayAllocation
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

/// <summary>Runs only when a real TURN server over TCP or TLS is configured through HPD_TURN_TCP_URL or HPD_TURN_TLS_URL.</summary>
public sealed class StreamTurnServerFactAttribute : FactAttribute
{
    public StreamTurnServerFactAttribute(IceServerTransport transport)
    {
        if (TurnServer.StreamOptions(transport) is null)
        {
            Skip = $"No TURN server over {transport}; set HPD_TURN_{transport.ToString().ToUpperInvariant()}_URL, HPD_TURN_USERNAME, and HPD_TURN_PASSWORD.";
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

    /// <summary>
    /// Gets the TCP (HPD_TURN_TCP_URL) or TLS (HPD_TURN_TLS_URL) server with the shared credentials. For TLS, a server
    /// certificate in HPD_TURN_TLS_CERT (PEM) is trusted by its exact bytes, for a server with a self-signed certificate.
    /// </summary>
    public static IceServerOptions? StreamOptions(IceServerTransport transport)
    {
        string? url = Environment.GetEnvironmentVariable(transport == IceServerTransport.Tcp ? "HPD_TURN_TCP_URL" : "HPD_TURN_TLS_URL");
        string? username = Environment.GetEnvironmentVariable("HPD_TURN_USERNAME");
        string? password = Environment.GetEnvironmentVariable("HPD_TURN_PASSWORD");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        TurnTlsOptions? tls = null;
        if (Environment.GetEnvironmentVariable("HPD_TURN_TLS_CERT") is { Length: > 0 } certificatePath)
        {
            using var trusted = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(File.ReadAllText(certificatePath));
            byte[] trustedBytes = trusted.RawData;
            tls = new TurnTlsOptions
            {
                RemoteCertificateValidation = (_, certificate, _, _) => certificate is not null && certificate.GetRawCertData().AsSpan().SequenceEqual(trustedBytes)
            };
        }

        return new IceServerOptions
        {
            Uri = new Uri(url),
            Username = username,
            Credential = password,
            Tls = transport == IceServerTransport.Tls ? tls : null
        };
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
