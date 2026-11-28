#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Own signaling: serves the signaling API from System.Net.HttpListener instead of ASP.NET Core,
// by calling WebRtcAudioCallEndpoint directly, and echoes each caller's audio.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/own-signaling.cs
//
// Then open http://localhost:5207/ in Chrome and click Call. Wear headphones: you hear your own
// voice. Press Ctrl+C to stop the server; the host ends every call. The ASP.NET Core project is
// referenced only for AudioCallProblem, the problem body for refusals.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/other-web-frameworks, /reference/signaling-api, /reference/failure-reasons

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

// One host runs the calls; one endpoint serves every request, since a new instance would know no calls.
await using var calls = new AudioCallHost(EchoAsync);
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc);

using var listener = new HttpListener();
listener.Prefixes.Add("http://localhost:5207/");
listener.Start();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; listener.Stop(); };
Console.WriteLine("Listening on http://localhost:5207/ (signaling at /offer). Press Ctrl+C to stop.");

while (true)
{
    HttpListenerContext context;
    try
    {
        context = await listener.GetContextAsync();
    }
    catch (Exception) when (!listener.IsListening)
    {
        break; // Ctrl+C stopped the listener.
    }

    _ = Task.Run(() => HandleAsync(context, webrtc));
}

Console.WriteLine("Stopped; ending calls");
return; // await using disposes the endpoint and the host, which ends every call.

static async Task HandleAsync(HttpListenerContext context, WebRtcAudioCallEndpoint webrtc)
{
    HttpListenerRequest request = context.Request;
    HttpListenerResponse response = context.Response;
    try
    {
        switch (request.Url?.AbsolutePath, request.HttpMethod)
        {
            case ("/", "GET"):
                byte[] page = Encoding.UTF8.GetBytes(Page);
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = page.Length;
                await response.OutputStream.WriteAsync(page);
                break;

            case ("/offer", "POST"):
                WebRtcOfferRequest offer = await ReadAsync(request, WebRtcAudioCallJsonContext.Default.WebRtcOfferRequest);
                WebRtcOfferResponse answer = await webrtc.HandleOfferAsync(offer);
                await WriteAsync(response, 200, "application/json", answer, WebRtcAudioCallJsonContext.Default.WebRtcOfferResponse);
                break;

            case ("/offer", "PATCH"):
                WebRtcCandidateRequest candidates = await ReadAsync(request, WebRtcAudioCallJsonContext.Default.WebRtcCandidateRequest);
                await webrtc.HandleCandidatesAsync(candidates);
                response.StatusCode = 204;
                break;

            case ("/offer", _):
                response.StatusCode = 405;
                break;

            default:
                response.StatusCode = 404;
                break;
        }
    }
    catch (AudioCallException exception)
    {
        // A refusal: the same problem body and status that MapWebRtcAudioCalls writes.
        AudioCallProblem problem = AudioCallProblem.From(exception);
        Console.WriteLine($"{request.HttpMethod} {request.Url?.AbsolutePath}: {problem.Status} {problem.Title}");
        await WriteAsync(response, problem.Status, "application/problem+json", problem, AudioCallProblemJsonContext.Default.AudioCallProblem);
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Signaling failed: {exception}");
        response.StatusCode = 500;
    }
    finally
    {
        response.Close();
    }
}

// The endpoint never sees a body that failed to parse, so invalid JSON, an empty body, a missing
// required member, or a null body becomes invalid_request here, as clients expect.
static async Task<T> ReadAsync<T>(HttpListenerRequest request, JsonTypeInfo<T> type)
    where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync(request.InputStream, type)
            ?? throw new JsonException("The request body was null.");
    }
    catch (JsonException exception)
    {
        throw new AudioCallException(
            AudioCallFailure.InvalidRequest,
            "The request body is not valid signaling JSON: " + exception.Message);
    }
}

// Source-generated JSON keeps the server trim-safe for Native AOT.
static async Task WriteAsync<T>(HttpListenerResponse response, int status, string contentType, T body, JsonTypeInfo<T> type)
{
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, type);
    response.StatusCode = status;
    response.ContentType = contentType;
    response.ContentLength64 = json.Length;
    await response.OutputStream.WriteAsync(json);
}

// The host runs this for each call and hangs up when it returns.
static async Task EchoAsync(AudioCall call, CancellationToken ct)
{
    try
    {
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine("Call connected");
        while (await call.InboundAudio!.ReadAsync() is { HasFrame: true } read)
        {
            call.OutboundAudio!.TryWrite(read.Frame);
        }

        Console.WriteLine(call.Failure is { } reason ? $"Call ended: {reason}" : "Call ended");
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"Call not connected: {exception.Reason}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Call failed: {exception.Message}");
    }
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Own signaling</title>
        <button id="call">Call</button>
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc;

        document.getElementById('call').onclick = async () => {
          pc = new RTCPeerConnection();
          pc.onconnectionstatechange = () => log('connection: ' + pc.connectionState);
          pc.ontrack = event => {
            document.getElementById('remote').srcObject = event.streams[0] ?? new MediaStream([event.track]);
          };

          const microphone = await navigator.mediaDevices.getUserMedia({ audio: true });
          microphone.getTracks().forEach(track => pc.addTrack(track, microphone));

          await pc.setLocalDescription(await pc.createOffer());
          await new Promise(resolve => {
            if (pc.iceGatheringState === 'complete') return resolve();
            pc.onicegatheringstatechange = () => pc.iceGatheringState === 'complete' && resolve();
            setTimeout(resolve, 1000);
          });

          const response = await fetch('/offer', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ sdp: pc.localDescription.sdp, type: 'offer', pc_id: null }),
          });
          const body = await response.json();
          if (!response.ok) return log(`refused (${response.status}): ${body.reason}: ${body.detail}`);
          log('pc_id: ' + body.pc_id);
          await pc.setRemoteDescription({ type: body.type, sdp: body.sdp });
        };
        </script>
        """;
}
