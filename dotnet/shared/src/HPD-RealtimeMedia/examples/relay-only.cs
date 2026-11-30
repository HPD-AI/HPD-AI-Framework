#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Relay only: every call goes through a TURN server, and the answer carries only relay
// candidates, so the server's own address never appears in the SDP.
//
//   export WebRtc__IceServers__0__Url=turn:host:3478
//   export WebRtc__IceServers__0__UserName=<username>
//   export WebRtc__IceServers__0__Credential=<password>
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/relay-only.cs
//
// The URL takes any RFC 7065 form: turn:host[:port] reaches the TURN server over UDP (also written
// turn:host:3478?transport=udp), turn:host:3478?transport=tcp over TCP, and turns:host:5349 or
// turns:host:443?transport=tcp over TLS. Without a port, turn: uses 3478 and turns: 5349; an IPv6
// host goes in brackets. Any other form, such as turn://host, stops the app at startup with the
// reason. Add WebRtc__IceServers__1__Url and so on for more servers; the call keeps one relay per
// transport and prefers UDP, then TCP, then TLS. The relay always reaches the browser over UDP.
//
// The WebRtc section configures the route (WebRtc__IcePolicy is RelayOnly unless you set it). Then
// open http://localhost:5209/ in Chrome and click Call. The server prints the answer's candidates:
// only `typ relay`, each with `raddr 0.0.0.0 rport 0`. You hear yourself through the relay.
// The page gets the first TURN server for its own peer connection, filled in when the page is served.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/turn-and-relay, /guides/configuration, /guides/network-scenarios

using System.Text;
using System.Text.Json;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5209");

IConfigurationSection webRtc = builder.Configuration.GetSection("WebRtc");
webRtc["IcePolicy"] ??= "RelayOnly";
string? url = webRtc["IceServers:0:Url"];
string? username = webRtc["IceServers:0:UserName"];
string? password = webRtc["IceServers:0:Credential"];
if (url is null ||
    !(url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)) ||
    string.IsNullOrEmpty(username) ||
    string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("""
        Set WebRtc__IceServers__0__Url to a TURN server, such as turn:host:3478, turn:host:3478?transport=tcp,
        or turns:host:5349, and set WebRtc__IceServers__0__UserName and WebRtc__IceServers__0__Credential;
        see the comment at the top of relay-only.cs.
        """);
    return 1;
}

builder.Services.AddAudioCalls(async (call, ct) =>
{
    // The answer is the call's local description: it holds only the relay candidate.
    Console.WriteLine("Call connected through the relay; answer candidates:");
    foreach (string line in ((WebRtcAudioCall)call).LocalDescription.Split("\r\n"))
    {
        if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
        {
            Console.WriteLine("  " + line);
        }
    }

    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        call.OutboundAudio.TryWrite(frame);
    }

    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddWebRtc(webRtc, route => route with { OpenApi = true });
var app = builder.Build();

// The browser needs a TURN server of its own: the relay forwards only from addresses the browser
// signals, and Chrome's host candidates are mDNS names. The credentials go into the page at request
// time, never into the source.
string iceServers = IceServersJson(url, username, password);
app.MapGet("/", () => Results.Content(Page.Replace("ICE_SERVERS_JSON", iceServers), "text/html"));
app.MapAudioCalls(); // POST, PATCH, and DELETE /offer
app.Run();
return 0;

static string IceServersJson(string url, string username, string password)
{
    // Utf8JsonWriter escapes <, >, and & by default, so the JSON is safe inside a <script> element.
    using var buffer = new MemoryStream();
    using (var json = new Utf8JsonWriter(buffer))
    {
        json.WriteStartArray();
        json.WriteStartObject();
        json.WriteString("urls", url);
        json.WriteString("username", username);
        json.WriteString("credential", password);
        json.WriteEndObject();
        json.WriteEndArray();
    }

    return Encoding.UTF8.GetString(buffer.ToArray());
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Relay-only call</title>
        <button id="call">Call</button>
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const iceServers = ICE_SERVERS_JSON;
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc;

        document.getElementById('call').onclick = async () => {
          pc = new RTCPeerConnection({ iceServers });
          pc.onconnectionstatechange = () => log('connection: ' + pc.connectionState);
          pc.ontrack = event => {
            document.getElementById('remote').srcObject = event.streams[0] ?? new MediaStream([event.track]);
          };

          const microphone = await navigator.mediaDevices.getUserMedia({ audio: true });
          microphone.getTracks().forEach(track => pc.addTrack(track, microphone));

          await pc.setLocalDescription(await pc.createOffer());
          // A TURN allocation takes longer than host gathering, so wait up to 3 s, not 1 s.
          await new Promise(resolve => {
            if (pc.iceGatheringState === 'complete') return resolve();
            pc.onicegatheringstatechange = () => pc.iceGatheringState === 'complete' && resolve();
            setTimeout(resolve, 3000);
          });
          const types = [...pc.localDescription.sdp.matchAll(/ typ (\w+)/g)].map(match => match[1]);
          log('offer candidate types: ' + (types.join(', ') || 'none'));

          const response = await fetch('/offer', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ sdp: pc.localDescription.sdp, type: 'offer', pc_id: null }),
          });
          const body = await response.json();
          if (!response.ok) return log(`refused (${response.status}): ${body.reason}: ${body.detail}`);
          log('pc_id: ' + body.pc_id);
          log(body.sdp.split('\r\n').filter(line => line.startsWith('a=candidate:')).join('\n'));
          await pc.setRemoteDescription({ type: body.type, sdp: body.sdp });
        };
        </script>
        """;
}
