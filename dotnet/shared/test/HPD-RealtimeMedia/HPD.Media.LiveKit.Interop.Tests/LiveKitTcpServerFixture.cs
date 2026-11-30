#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Runs its own <c>livekit/livekit-server:v1.13.11 --dev</c> in Docker as a network where outgoing UDP is blocked: ICE over
/// TCP is on (<c>rtc.tcp_port</c>, published one-to-one on loopback), the RTC UDP ports are configured but not published
/// (the server's UDP candidates are unreachable), and TURN is off, as on a self-hosted server by default. Only ICE-TCP
/// (RFC 6544) can carry media. The server advertises <c>127.0.0.1</c>; the container is stopped when the tests end and
/// its log is written next to the test assembly.
/// </summary>
/// <remarks>
/// Unlike the main fixture, <c>enable_loopback_candidate</c> stays off: with it and <c>node_ip: 127.0.0.1</c> the server
/// gathers the same <c>tcp passive</c> candidate twice (pion logs "Ignore duplicate candidate"), accepts the connection,
/// and never answers the checks on it. The container's address mapped to <c>node_ip</c> gives the one candidate.
/// </remarks>
public sealed class LiveKitTcpServerFixture : IAsyncLifetime
{
    private const int RtcPorts = 4;
    private string? container;

    /// <summary>Gets the signal URL.</summary>
    public Uri Url { get; private set; } = null!;

    /// <summary>Gets the port the server listens for ICE over TCP on, and advertises in its <c>tcp passive</c> candidates.</summary>
    public int TcpPort { get; private set; }

    public async Task InitializeAsync()
    {
        if (DockerFactAttribute.Unavailable is not null)
        {
            return;
        }

        if ((await Docker.RunAsync(["image", "inspect", LiveKitServerFixture.Image], TimeSpan.FromSeconds(30))).ExitCode != 0)
        {
            (int pulled, string pullOutput) = await Docker.RunAsync(["pull", LiveKitServerFixture.Image], TimeSpan.FromMinutes(10));
            if (pulled != 0)
            {
                throw new InvalidOperationException($"docker pull {LiveKitServerFixture.Image} failed: {pullOutput}");
            }
        }

        int signal = FreeTcpPort();
        TcpPort = FreeTcpPort(avoid: signal);
        int rtcStart = Random.Shared.Next(41000, 59000);
        string config = $"""
            port: 7880
            rtc:
              tcp_port: {TcpPort}
              udp_port: {rtcStart}-{rtcStart + RtcPorts - 1}
              use_external_ip: false
              node_ip: 127.0.0.1
            turn:
              enabled: false
            logging:
              level: debug
              pion_level: warn
            """;

        string name = "hpd-livekit-icetcp-" + Guid.NewGuid().ToString("N")[..8];
        var arguments = new List<string>
        {
            "run", "-d", "--rm", "--name", name,
            "-p", $"127.0.0.1:{signal}:7880/tcp",
            "-p", $"127.0.0.1:{TcpPort}:{TcpPort}/tcp",
            "-e", "LIVEKIT_CONFIG=" + config,
            LiveKitServerFixture.Image,
            "--dev", "--bind", "0.0.0.0"
        };
        (int exit, string output) = await Docker.RunAsync(arguments, TimeSpan.FromMinutes(2));
        if (exit != 0)
        {
            throw new InvalidOperationException($"docker run failed: {output}");
        }

        container = name;
        Url = new Uri($"ws://127.0.0.1:{signal}");
        await WaitUntilReadyAsync(new Uri($"http://127.0.0.1:{signal}"));
    }

    public async Task DisposeAsync()
    {
        if (container is null)
        {
            return;
        }

        (_, string logs) = await Docker.RunAsync(["logs", container], TimeSpan.FromSeconds(30));
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"livekit-server-icetcp-{Environment.Version.Major}.log"), logs);
        await Docker.RunAsync(["stop", "-t", "2", container], TimeSpan.FromSeconds(60));
        container = null;
    }

    private async Task WaitUntilReadyAsync(Uri http)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(60))
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync(http);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
            }

            await Task.Delay(250);
        }

        (_, string logs) = await Docker.RunAsync(["logs", container!], TimeSpan.FromSeconds(30));
        throw new TimeoutException($"The LiveKit server did not become ready: {logs}");
    }

    private static int FreeTcpPort(int avoid = -1)
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (port != avoid)
            {
                return port;
            }
        }
    }
}

[CollectionDefinition(Name)]
public sealed class LiveKitTcpServerCollection : ICollectionFixture<LiveKitTcpServerFixture>
{
    public const string Name = "LiveKit server, ICE-TCP only";
}
