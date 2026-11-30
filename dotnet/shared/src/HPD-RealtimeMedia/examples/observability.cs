#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Observability: the logs, metrics, traces, and health checks an echo server gets with no code of
// its own in the call path, printed to the console.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/observability.cs
//
// It answers browser calls on http://localhost:5219/ and SIP calls on 127.0.0.1:5220, and echoes
// both. Open the page in Chrome and click Call, or call it over SIP:
//
//   Dial__To=sip:echo@127.0.0.1:5220 dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// The host logs each call admitted, connected after so many ms, and ended; lines logged while a
// call runs carry its scope ("=> CallId:sip-... Route:sip Direction:Inbound"). Each measurement
// prints as it is recorded ("metric hpd.calls.admitted +1 {call} route=sip direction=inbound", then
// hpd.call.setup.duration, hpd.calls.ended, and hpd.call.duration), and each call setup span prints
// when it stops ("trace call.setup 90 ms Ok hpd.call.id=sip-... hpd.call.route=sip ..."). Tags hold
// routes, directions, and outcomes, never numbers or addresses. http://localhost:5219/health lists
// the health checks: audio-calls-host and sip-sip, each Healthy.
//
// The console here comes from in-box listeners (MeterListener, ActivityListener) and the console
// logger, so the example needs no other package. In production, export the same meter and
// activity source, both named HPD.RealtimeMedia, with OpenTelemetry:
//   builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("HPD.RealtimeMedia")).WithTracing(t => t.AddSource("HPD.RealtimeMedia"));
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/observability, /reference/metrics-and-events, /guides/deploy-a-phone-service

using System.Diagnostics;
using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5219");

// One line per log entry, with the scope each call opens around its own lines.
builder.Logging.AddSimpleConsole(console =>
{
    console.SingleLine = true;
    console.IncludeScopes = true;
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// Any SIP client on this machine may call.
IConfigurationSection sip = builder.Configuration.GetSection("Sip");
sip["Listen"] ??= "127.0.0.1:5220";
sip["Media:BindAddress"] ??= "127.0.0.1";
sip["AcceptCallsWithoutTrunk"] ??= "true";

builder.Services.AddAudioCalls(async (call, ct) =>
{
    await foreach (AudioFrame frame in call.ReadAudioAsync(ct))
    {
        call.OutboundAudio.TryWrite(frame);
    }
})
    .AddWebRtc()
    .AddSip(sip);
builder.Services.AddHealthChecks().AddAudioCalls();

var app = builder.Build();
app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapAudioCalls(); // POST, PATCH, and DELETE /offer
app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = (context, report) => context.Response.WriteAsync(
        string.Join('\n', report.Entries.Select(entry => $"{entry.Key}: {entry.Value.Status} {entry.Value.Description}")) + '\n')
});

using MeterListener metrics = ListenToMetrics();
using ActivityListener traces = ListenToTraces();
app.Run();

// Prints every measurement of the library's instruments as it is recorded. An exporter would add
// them up instead; the instruments record per call, never per packet.
static MeterListener ListenToMetrics()
{
    var listener = new MeterListener
    {
        InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AudioCallDiagnostics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        Console.WriteLine($"metric {instrument.Name} {value:+0;-0} {instrument.Unit} {Tags(tags.ToArray())}"));
    listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        Console.WriteLine($"metric {instrument.Name} {value:F3} {instrument.Unit} {Tags(tags.ToArray())}"));
    listener.Start();

    // Observable gauges, such as hpd.sip.trunk.registered, report only when read: an exporter reads
    // them on its own schedule.
    _ = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync())
        {
            listener.RecordObservableInstruments();
        }
    });
    return listener;
}

// Prints each call setup span when it stops: from admission (or dial) until connected or failed.
static ActivityListener ListenToTraces()
{
    var listener = new ActivityListener
    {
        ShouldListenTo = source => source.Name == AudioCallDiagnostics.ActivitySourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = activity => Console.WriteLine(
            $"trace {activity.OperationName} {activity.Duration.TotalMilliseconds:F0} ms {activity.Status} {Tags(activity.TagObjects)}")
    };
    ActivitySource.AddActivityListener(listener);
    return listener;
}

static string Tags(IEnumerable<KeyValuePair<string, object?>> tags) => string.Join(' ', tags.Select(tag => $"{tag.Key}={tag.Value}"));

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Observability</title>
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
