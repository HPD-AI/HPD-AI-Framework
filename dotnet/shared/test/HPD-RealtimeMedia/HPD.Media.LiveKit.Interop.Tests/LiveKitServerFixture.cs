#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Runs <c>livekit/livekit-server:v1.13.11 --dev</c> in Docker for the interop tests (Docker Desktop on macOS has no host
/// networking): the signal port is published on loopback, the RTC UDP port range (UDP mux ports, which listen on every
/// address, so the built-in TURN relays to the SFU on loopback inside the container), the TURN UDP port and its relay
/// range are published one-to-one, and the server advertises <c>127.0.0.1</c> (<c>node_ip</c>,
/// <c>use_external_ip: false</c>). The STUN server it hands to clients (<c>rtc.stun_servers</c>) is a loopback socket of
/// the test process that never answers, as on a network that blocks public STUN: no test waits for it. The container is
/// stopped when the tests end; its log is written next to the test assembly.
/// </summary>
/// <remarks>
/// Docker Desktop's UDP port forwarding does not carry ICE to the SFU's host candidates, so media goes through the
/// built-in TURN: a client's checks to the host candidates go unanswered while its relayed pair succeeds. ICE over TCP is
/// on as LiveKit configures it by default (<c>rtc.tcp_port</c> 7881); that port is not published, so the server's
/// <c>tcp passive</c> candidates are unreachable here (the ICE-TCP-only network is <see cref="LiveKitTcpServerFixture"/>).
/// The SFU uses its loopback address only (<c>rtc.ips</c>): otherwise its UDP mux sometimes answers the built-in TURN relay
/// from the container's own address, which the TURN server has no permission for and drops, and ICE fails on that
/// container (about one container in four).
/// </remarks>
public sealed class LiveKitServerFixture : IAsyncLifetime
{
    public const string Image = "livekit/livekit-server:v1.13.11";
    public const string ApiKey = "devkey";
    public const string ApiSecret = "secret";
    private const int RtcPorts = 4;
    private const int RelayPorts = 10;

    private string? container;
    private Socket? silentStun;

    /// <summary>Gets the signal URL.</summary>
    public Uri Url { get; private set; } = null!;

    /// <summary>Gets the HTTP URL of the server API.</summary>
    public Uri HttpUrl { get; private set; } = null!;

    /// <summary>Gets the STUN server the server hands to clients: it never answers.</summary>
    public IPEndPoint SilentStunServer { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (DockerFactAttribute.Unavailable is not null)
        {
            return;
        }

        if ((await Docker.RunAsync(["image", "inspect", Image], TimeSpan.FromSeconds(30))).ExitCode != 0)
        {
            (int pulled, string pullOutput) = await Docker.RunAsync(["pull", Image], TimeSpan.FromMinutes(10));
            if (pulled != 0)
            {
                throw new InvalidOperationException($"docker pull {Image} failed: {pullOutput}");
            }
        }

        // The STUN server the server hands out (rtc.stun_servers) is a bound socket that never answers: a client must
        // not wait for it, as when a network drops traffic to public STUN servers.
        silentStun = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silentStun.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        SilentStunServer = (IPEndPoint)silentStun.LocalEndPoint!;
        int signal = FreeTcpPort();
        int rtcStart = FreeUdpRange(RtcPorts);
        int turn = FreeUdpRange(1, avoid: (rtcStart, RtcPorts));
        int relayStart = FreeUdpRange(RelayPorts, avoid: (rtcStart, RtcPorts), avoidPort: turn);
        string config = $"""
            port: 7880
            rtc:
              udp_port: {rtcStart}-{rtcStart + RtcPorts - 1}
              use_external_ip: false
              node_ip: 127.0.0.1
              enable_loopback_candidate: true
              stun_servers:
                - 127.0.0.1:{SilentStunServer.Port}
              ips:
                includes:
                  - 127.0.0.0/8
            turn:
              enabled: true
              udp_port: {turn}
              relay_range_start: {relayStart}
              relay_range_end: {relayStart + RelayPorts - 1}
              allow_restricted_peer_cidrs:
                - 127.0.0.0/8
                - 172.16.0.0/12
                - 192.168.0.0/16
                - 10.0.0.0/8
            logging:
              level: debug
              pion_level: warn
            """;

        string name = "hpd-livekit-interop-" + Guid.NewGuid().ToString("N")[..8];
        var arguments = new List<string>
        {
            "run", "-d", "--rm", "--name", name,
            "-p", $"127.0.0.1:{signal}:7880/tcp",
            "-p", $"127.0.0.1:{rtcStart}-{rtcStart + RtcPorts - 1}:{rtcStart}-{rtcStart + RtcPorts - 1}/udp",
            "-p", $"127.0.0.1:{turn}:{turn}/udp",
            "-p", $"127.0.0.1:{relayStart}-{relayStart + RelayPorts - 1}:{relayStart}-{relayStart + RelayPorts - 1}/udp",
            "-e", "LIVEKIT_CONFIG=" + config,
            Image,
            "--dev", "--bind", "0.0.0.0"
        };
        (int exit, string output) = await Docker.RunAsync(arguments, TimeSpan.FromMinutes(2));
        if (exit != 0)
        {
            throw new InvalidOperationException($"docker run failed: {output}");
        }

        container = name;
        Url = new Uri($"ws://127.0.0.1:{signal}");
        HttpUrl = new Uri($"http://127.0.0.1:{signal}");
        await WaitUntilReadyAsync();
    }

    public async Task DisposeAsync()
    {
        silentStun?.Dispose();
        if (container is null)
        {
            return;
        }

        (_, string logs) = await Docker.RunAsync(["logs", container], TimeSpan.FromSeconds(30));
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"livekit-server-{Environment.Version.Major}.log"), logs);
        await Docker.RunAsync(["stop", "-t", "2", container], TimeSpan.FromSeconds(60));
        container = null;
    }

    /// <summary>Mints a participant token for <paramref name="room"/>.</summary>
    public static string Token(string identity, string room, LiveKitParticipantKind kind = LiveKitParticipantKind.Standard) =>
        LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret), new LiveKitTokenOptions
        {
            Identity = identity,
            Name = identity,
            Kind = kind,
            Video = new LiveKitVideoGrant { RoomJoin = true, Room = room, CanPublish = true, CanSubscribe = true, CanPublishData = true }
        });

    /// <summary>Deletes a room through the server API (Twirp <c>RoomService.DeleteRoom</c>, protobuf, an admin token).</summary>
    public async Task DeleteRoomAsync(string room)
    {
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret), new LiveKitTokenOptions
        {
            Video = new LiveKitVideoGrant { RoomCreate = true, Room = room },
            TimeToLive = TimeSpan.FromMinutes(10)
        });
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(HttpUrl, "/twirp/livekit.RoomService/DeleteRoom"))
        {
            Content = new ByteArrayContent(new DeleteRoomRequest { Room = room }.ToByteArray())
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"DeleteRoom failed with {(int)response.StatusCode}: {body}");
    }

    private async Task WaitUntilReadyAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(60))
        {
            try
            {
                using HttpResponseMessage response = await http.GetAsync(HttpUrl);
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

    internal static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static int FreeUdpRange(int count, (int Start, int Count)? avoid = null, int avoidPort = -1)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int start = Random.Shared.Next(41000, 59000);
            if (avoid is { } range && start < range.Start + range.Count && range.Start < start + count)
            {
                continue;
            }

            if (avoidPort >= start && avoidPort < start + count)
            {
                continue;
            }

            var sockets = new List<Socket>();
            try
            {
                for (int port = start; port < start + count; port++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                }

                return start;
            }
            catch (SocketException)
            {
            }
            finally
            {
                foreach (Socket socket in sockets)
                {
                    socket.Dispose();
                }
            }
        }

        throw new InvalidOperationException($"No {count} consecutive free UDP ports.");
    }
}

[CollectionDefinition(Name)]
public sealed class LiveKitServerCollection : ICollectionFixture<LiveKitServerFixture>
{
    public const string Name = "LiveKit server";
}

/// <summary>Runs the Docker CLI (Docker Desktop's at <c>$HOME/.docker/bin</c> when present).</summary>
internal static class Docker
{
    public static string Executable { get; } = FindExecutable();

    public static async Task<(int ExitCode, string Output)> RunAsync(IEnumerable<string> arguments, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(Executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("docker did not start.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return (-1, $"docker {string.Join(' ', arguments)} timed out.");
        }

        return (process.ExitCode, (await stdout) + (await stderr));
    }

    private static string FindExecutable()
    {
        string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "bin", "docker");
        return File.Exists(desktop) ? desktop : "docker";
    }
}

/// <summary>A fact that is skipped, with the reason, when Docker is not available.</summary>
/// <remarks>
/// Docker is probed once per test run (per process): <c>docker info</c> within 45 s, and once more when that attempt timed
/// out or the daemon did not answer, since Docker Desktop's CLI sometimes takes 15 s or more on a busy machine and a
/// starting daemon refuses at first. A missing CLI is reported at once; a daemon that answers neither attempt is reported
/// with what the CLI said, so a real absence is never mistaken for a slow probe and a slow probe never skips the tests.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerFactAttribute : FactAttribute
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly Lazy<string?> Reason = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public DockerFactAttribute()
    {
        if (Unavailable is { } reason)
        {
            Skip = reason;
        }
    }

    /// <summary>Gets why Docker cannot be used, or null when it can.</summary>
    public static string? Unavailable => Reason.Value;

    private static string? Probe()
    {
        string? first = Attempt();
        if (first is null || first.StartsWith("Docker is not installed", StringComparison.Ordinal))
        {
            return first;
        }

        Thread.Sleep(RetryDelay);
        string? second = Attempt();
        return second is null ? null : $"{second} (first attempt: {first})";
    }

    private static string? Attempt()
    {
        try
        {
            (int exit, string output) = Docker.RunAsync(["info", "--format", "{{.ServerVersion}}"], ProbeTimeout).GetAwaiter().GetResult();
            if (exit == 0)
            {
                return null;
            }

            return exit == -1
                ? $"Docker did not answer within {ProbeTimeout.TotalSeconds:F0} s ({Docker.Executable} info timed out); the LiveKit interop tests need livekit/livekit-server in Docker."
                : $"Docker is not available ({Docker.Executable} info exited with {exit}: {output.Trim()}); the LiveKit interop tests need livekit/livekit-server in Docker.";
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return $"Docker is not installed ({Docker.Executable}: {exception.Message}); the LiveKit interop tests need livekit/livekit-server in Docker.";
        }
    }
}
