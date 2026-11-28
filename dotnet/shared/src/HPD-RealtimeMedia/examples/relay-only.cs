#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Relay only: every call goes through a TURN server, and the answer carries only the relay
// candidate, so the server's own address never appears in the SDP.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/relay-only.cs -- turn:host:3478 <username> <password>
//
// or set HPD_TURN_URL (turn:host:port), HPD_TURN_USERNAME, and HPD_TURN_PASSWORD and leave out the
// arguments. Point it at your TURN server; both this server and the browser must reach it over UDP.
// Then open http://localhost:5209/ in Chrome and click Call. The server prints the answer's
// candidates: only `typ relay`, each with `raddr 0.0.0.0 rport 0`. You hear yourself through the relay.
// The page gets the same TURN server for its own peer connection, filled in when the page is served.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/turn-and-relay, /guides/network-scenarios, /guides/containers

using System.Text;
using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

string? url = args.ElementAtOrDefault(0) ?? Environment.GetEnvironmentVariable("HPD_TURN_URL");
string? username = args.ElementAtOrDefault(1) ?? Environment.GetEnvironmentVariable("HPD_TURN_USERNAME");
string? password = args.ElementAtOrDefault(2) ?? Environment.GetEnvironmentVariable("HPD_TURN_PASSWORD");
if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)
    || !url.StartsWith("turn:", StringComparison.Ordinal) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? turnUri))
{
    Console.Error.WriteLine("""
        Usage: dotnet run relay-only.cs -- turn:host:port <username> <password>
           or: set HPD_TURN_URL=turn:host:port, HPD_TURN_USERNAME, and HPD_TURN_PASSWORD

        Give the URL as turn:host:port and nothing more (no ?transport=...).
        """);
    return 1;
}

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://localhost:5209");
builder.Services.AddWebRtcAudioCallOpenApi();
var app = builder.Build();

WebRtcAudioCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    IceServers = new[] { new IceServerOptions { Uri = turnUri, Username = username, Credential = password } },
    IcePolicy = IceGatheringPolicy.RelayOnly
};

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        // The handler starts after the answer is written, so LocalDescription is the answer.
        Console.WriteLine("Answer candidates:");
        foreach (string line in ((WebRtcAudioCall)call).LocalDescription.Split("\r\n"))
        {
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                Console.WriteLine("  " + line);
            }
        }

        await call.WaitForConnectedAsync(ct);
        Console.WriteLine("Call connected through the relay");
        while (await call.InboundAudio!.ReadAsync() is { HasFrame: true } read)
        {
            call.OutboundAudio!.TryWrite(read.Frame);
        }

        Console.WriteLine($"Call ended: {call.State} {call.Failure}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Call failed: {exception.GetType().Name}: {exception.Message}");
    }
});
await using var webrtc = new WebRtcAudioCallEndpoint(calls, options);

// The browser needs a TURN server of its own: the relay forwards only from addresses the browser
// signals, and Chrome's host candidates are mDNS names. The credentials go into the page at request
// time, never into the source.
string iceServers = IceServersJson(url, username, password);
app.MapGet("/", () => Results.Content(Page.Replace("ICE_SERVERS_JSON", iceServers), "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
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
