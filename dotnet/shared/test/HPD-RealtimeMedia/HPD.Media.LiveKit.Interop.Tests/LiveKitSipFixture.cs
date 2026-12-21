#nullable enable

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// LiveKit with SIP for the interop tests (design T-S9 section 12): <c>redis:7</c>, <c>livekit/livekit-server:v1.14.1</c>
/// configured with that Redis, <c>livekit/sip:v1.29.0</c> (the pinned bridge source tag), and Asterisk 22 (<c>andrius/asterisk:22.11.0_debian-trixie</c>) as the
/// phone network, with an outbound trunk to Asterisk and an inbound trunk from it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The network.</b> Docker Desktop on macOS has no host networking, and the SIP bridge is both a SIP endpoint (for
/// Asterisk) and a WebRTC client of the LiveKit server. All four containers share one user network with fixed addresses
/// (the server <c>.10</c>, the bridge <c>.11</c>, Asterisk <c>.20</c>, Redis <c>.30</c>). The server and the bridge use that
/// Redis (the server's SIP API and the bridge meet through it). The server has no <c>node_ip</c>; its candidates come from
/// <c>rtc.ips.includes</c>, loopback (for the test process, through the published RTC UDP range) and the fixture's subnet
/// (for the bridge, which connects to <c>ws://</c> the server's address and reaches its candidates there directly). Asterisk
/// is given the bridge's address (<c>LIVEKIT_SIP_IP</c>) and reaches its SIP and RTP ports there, the address the bridge
/// detects and advertises by itself (<c>use_external_ip: false</c>). SIP and RTP between the bridge and Asterisk never cross the Docker Desktop NAT;
/// only the server's signal port, its RTC UDP range and its TURN port are published (on 127.0.0.1). The built-in TURN is
/// on for the test process as in <see cref="LiveKitServerFixture"/>: Docker Desktop's UDP port forwarding does not carry
/// ICE to the server's host candidates, so the room clients' media goes through it.
/// </para>
/// <para>
/// Trunks and the dispatch rule are created through the SIP admin API with Twirp JSON (this client implements only the SIP
/// call methods). Asterisk logs every SIP message (<c>pjsip set logger on</c>) so tests can see the BYE and the REFER. Every
/// container's log is written next to the test assembly when the fixture ends, then the containers and network are removed.
/// </para>
/// </remarks>
public sealed class LiveKitSipFixture : IAsyncLifetime
{
    public const string ServerImage = LiveKitServerFixture.Image;
    public const string SipImage = "livekit/sip:v1.29.0";
    public const string RedisImage = "redis:7";
    public const string AsteriskImage = "andrius/asterisk:22.11.0_debian-trixie";
    public const string TrunkNumber = "+15550000000";
    public const string CallerNumber = "+15557770000";
    private const int RtcPorts = 6;

    private readonly List<string> containers = [];
    private string? network;
    private string prefix = "";

    /// <summary>Gets the signal URL.</summary>
    public Uri Url { get; private set; } = null!;

    /// <summary>Gets the id of the outbound trunk to Asterisk.</summary>
    public string OutboundTrunkId { get; private set; } = "";

    /// <summary>Gets the id of the inbound trunk from Asterisk.</summary>
    public string InboundTrunkId { get; private set; } = "";

    /// <summary>Gets Asterisk's address on the fixture's network.</summary>
    public string AsteriskIp { get; private set; } = "";

    /// <summary>Gets Asterisk's container name.</summary>
    public string Asterisk => prefix + "-asterisk";

    public async Task InitializeAsync()
    {
        if (DockerFactAttribute.Unavailable is not null)
        {
            return;
        }

        foreach (string image in new[] { ServerImage, SipImage, RedisImage, AsteriskImage })
        {
            if ((await Docker.RunAsync(["image", "inspect", image], TimeSpan.FromSeconds(30))).ExitCode != 0)
            {
                (int pulled, string output) = await Docker.RunAsync(["pull", image], TimeSpan.FromMinutes(10));
                if (pulled != 0)
                {
                    throw new InvalidOperationException($"docker pull {image} failed: {output}");
                }
            }
        }

        prefix = "hpd-lksip-" + Guid.NewGuid().ToString("N")[..8];
        string subnet = await CreateNetworkAsync();
        string redisIp = subnet + ".30";
        string serverIp = subnet + ".10";
        string asteriskIp = subnet + ".20";
        AsteriskIp = asteriskIp;

        await RunAsync(["run", "-d", "--rm", "--name", prefix + "-redis", "--network", network!, "--ip", redisIp, RedisImage]);

        int signal = LiveKitServerFixture.FreeTcpPort();
        int rtcStart = LiveKitServerFixture.FreeUdpRange(RtcPorts);
        int turn = LiveKitServerFixture.FreeUdpRange(1, avoid: (rtcStart, RtcPorts));
        string serverConfig = $"""
            port: 7880
            redis:
              address: {redisIp}:6379
            rtc:
              udp_port: {rtcStart}-{rtcStart + RtcPorts - 1}
              use_external_ip: false
              enable_loopback_candidate: true
              ips:
                includes:
                  - 127.0.0.0/8
                  - {subnet}.0/24
            turn:
              enabled: true
              udp_port: {turn}
            logging:
              level: debug
              pion_level: warn
            """;
        await RunAsync([
            "run", "-d", "--rm", "--name", prefix + "-server", "--network", network!, "--ip", serverIp,
            "-p", $"127.0.0.1:{signal}:7880/tcp",
            "-p", $"127.0.0.1:{rtcStart}-{rtcStart + RtcPorts - 1}:{rtcStart}-{rtcStart + RtcPorts - 1}/udp",
            "-p", $"127.0.0.1:{turn}:{turn}/udp",
            "-e", "LIVEKIT_CONFIG=" + serverConfig,
            ServerImage, "--dev", "--bind", "0.0.0.0"
        ]);
        Url = new Uri($"ws://127.0.0.1:{signal}");
        await WaitForServerAsync();

        // max_cpu_utilization 1 turns off LiveKit SIP's load admission (pkg/stats Monitor.Health): at its default 0.9 a CI runner busy
        // with the other suites refuses CreateSIPParticipant with 503 "cpu exhausted", which the call reports as Unreachable.
        string sipConfig = $"""
            api_key: {LiveKitServerFixture.ApiKey}
            api_secret: {LiveKitServerFixture.ApiSecret}
            ws_url: ws://{serverIp}:7880
            redis:
              address: {redisIp}:6379
            sip_port: 5060
            rtp_port: 20000-20199
            use_external_ip: false
            max_cpu_utilization: 1
            logging:
              level: debug
            """;
        await RunAsync(["run", "-d", "--rm", "--name", prefix + "-sip", "--network", network!, "--ip", subnet + ".11", "-e", "SIP_CONFIG_BODY=" + sipConfig, SipImage]);

        string config = Path.Combine(AppContext.BaseDirectory, "sip", "asterisk");
        await RunAsync([
            "run", "-d", "--rm", "--name", Asterisk, "--network", network!, "--ip", asteriskIp,
            "-e", "LIVEKIT_SIP_IP=" + subnet + ".11",
            "-v", config + ":/etc/hpd-asterisk:ro",
            "--entrypoint", "/bin/bash",
            AsteriskImage, "/etc/hpd-asterisk/start.sh"
        ]);

        await WaitForLogAsync(prefix + "-sip", "sip service ready", TimeSpan.FromSeconds(60));
        await WaitForLogAsync(Asterisk, "hpd: pjsip logger on", TimeSpan.FromSeconds(90));

        using JsonDocument outbound = await SipAdminAsync("CreateSIPOutboundTrunk",
            "{\"trunk\":{\"name\":\"asterisk\",\"address\":\"" + asteriskIp + ":5060\",\"numbers\":[\"" + TrunkNumber + "\"]}}");
        OutboundTrunkId = outbound.RootElement.GetProperty("sip_trunk_id").GetString()!;
        using JsonDocument inbound = await SipAdminAsync("CreateSIPInboundTrunk",
            "{\"trunk\":{\"name\":\"asterisk-in\",\"numbers\":[\"" + TrunkNumber + "\"],\"allowed_addresses\":[\"" + asteriskIp + "/32\"]}}");
        InboundTrunkId = inbound.RootElement.GetProperty("sip_trunk_id").GetString()!;
    }

    public async Task DisposeAsync()
    {
        foreach (string container in containers)
        {
            (_, string logs) = await Docker.RunAsync(["logs", container], TimeSpan.FromSeconds(30));
            string name = container[(prefix.Length + 1)..];
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"livekit-sip-{name}-{Environment.Version.Major}.log"), logs);
        }

        for (int i = containers.Count - 1; i >= 0; i--)
        {
            await Docker.RunAsync(["stop", "-t", "2", containers[i]], TimeSpan.FromSeconds(60));
        }

        containers.Clear();
        if (network is not null)
        {
            await Docker.RunAsync(["network", "rm", network], TimeSpan.FromSeconds(30));
            network = null;
        }
    }

    /// <summary>Creates a dispatch rule that puts every call of the inbound trunk into <paramref name="room"/>.</summary>
    public async Task<string> DispatchToRoomAsync(string room)
    {
        using JsonDocument rule = await SipAdminAsync("CreateSIPDispatchRule",
            "{\"dispatch_rule\":{\"name\":\"" + room + "\",\"trunk_ids\":[\"" + InboundTrunkId + "\"],\"rule\":{\"dispatch_rule_direct\":{\"room_name\":\"" + room + "\"}}}}");
        return rule.RootElement.GetProperty("sip_dispatch_rule_id").GetString()!;
    }

    /// <summary>Deletes a dispatch rule.</summary>
    public async Task DeleteDispatchRuleAsync(string id)
    {
        using JsonDocument _ = await SipAdminAsync("DeleteSIPDispatchRule", $$"""{"sip_dispatch_rule_id":"{{id}}"}""");
    }

    /// <summary>Runs an Asterisk CLI command and returns its output.</summary>
    public async Task<string> AsteriskCommandAsync(string command)
    {
        (int exit, string output) = await Docker.RunAsync(["exec", Asterisk, "asterisk", "-rx", command], TimeSpan.FromSeconds(30));
        Assert.True(exit == 0, $"asterisk -rx '{command}' failed: {output}");
        return output;
    }

    /// <summary>Hangs up every Asterisk channel (a test's leftovers, such as a transferred echo) and waits until none is left.</summary>
    public async Task ResetAsteriskAsync()
    {
        await AsteriskCommandAsync("channel request hangup all");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!(await AsteriskCommandAsync("core show channels count")).Contains("0 active channels", StringComparison.Ordinal))
        {
            Assert.True(DateTime.UtcNow < deadline, "Asterisk keeps channels after hanging them all up.");
            await Task.Delay(250);
        }
    }

    /// <summary>Gets Asterisk's log so far (its console, with every SIP message).</summary>
    public async Task<string> AsteriskLogAsync() => (await Docker.RunAsync(["logs", Asterisk], TimeSpan.FromSeconds(30))).Output;

    /// <summary>Copies a file out of the Asterisk container.</summary>
    public async Task<byte[]> AsteriskFileAsync(string path)
    {
        string local = Path.Combine(Path.GetTempPath(), "hpd-" + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try
        {
            (int exit, string output) = await Docker.RunAsync(["cp", Asterisk + ":" + path, local], TimeSpan.FromSeconds(30));
            Assert.True(exit == 0, $"docker cp {path} failed: {output}");
            return await File.ReadAllBytesAsync(local);
        }
        finally
        {
            File.Delete(local);
        }
    }

    /// <summary>Calls the SIP admin API with Twirp JSON and a token with the SIP admin grant.</summary>
    private async Task<JsonDocument> SipAdminAsync(string method, string json)
    {
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(LiveKitServerFixture.ApiKey, LiveKitServerFixture.ApiSecret), new LiveKitTokenOptions
        {
            Sip = new LiveKitSipGrant { Admin = true },
            TimeToLive = TimeSpan.FromMinutes(5)
        });
        using var http = new HttpClient();
        var httpUrl = new UriBuilder(Url) { Scheme = "http" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(httpUrl, "/twirp/livekit.SIP/" + method))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"SIP/{method} failed with {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body);
    }

    private async Task<string> CreateNetworkAsync()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            string subnet = $"172.30.{Random.Shared.Next(16, 250)}";
            (int exit, _) = await Docker.RunAsync(["network", "create", "--subnet", subnet + ".0/24", prefix], TimeSpan.FromSeconds(30));
            if (exit == 0)
            {
                network = prefix;
                return subnet;
            }
        }

        throw new InvalidOperationException("No free 172.30.x.0/24 subnet for the SIP interop network.");
    }

    private async Task RunAsync(IReadOnlyList<string> arguments)
    {
        (int exit, string output) = await Docker.RunAsync(arguments, TimeSpan.FromMinutes(2));
        if (exit != 0)
        {
            throw new InvalidOperationException($"docker {string.Join(' ', arguments.Take(6))} failed: {output}");
        }

        int name = arguments.ToList().IndexOf("--name");
        containers.Add(arguments[name + 1]);
    }

    private async Task WaitForServerAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var httpUrl = new UriBuilder(Url) { Scheme = "http" }.Uri;
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(60))
        {
            try
            {
                using HttpResponseMessage response = await http.GetAsync(httpUrl);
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

        throw new TimeoutException("The LiveKit server did not become ready.");
    }

    private static async Task WaitForLogAsync(string container, string text, TimeSpan within)
    {
        var started = Stopwatch.StartNew();
        string logs = "";
        while (started.Elapsed < within)
        {
            logs = (await Docker.RunAsync(["logs", container], TimeSpan.FromSeconds(30))).Output;
            if (logs.Contains(text, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"{container} did not log '{text}': {logs[^Math.Min(logs.Length, 4000)..]}");
    }
}

[CollectionDefinition(Name)]
public sealed class LiveKitSipCollection : ICollectionFixture<LiveKitSipFixture>
{
    public const string Name = "LiveKit SIP";
}
