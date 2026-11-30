#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Answer a phone call: answer calls to a Twilio number, print who called, echo the caller, and
// hang up when they press #.
//
// You need a Twilio account with a voice number, and a public HTTPS tunnel to this server (for
// example `ngrok http 5211` or `cloudflared tunnel --url http://localhost:5211`). The settings are
// configuration, here from environment variables:
//
//   export Twilio__AccountSid=AC...                          # Twilio console, Account Info
//   export Twilio__AuthToken=...                             # Twilio console, Account Info
//   export Twilio__PublicBaseUrl=https://<your-tunnel-host>
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/answer-phone-call.cs
//
// In the Twilio console, set the number's voice webhook ("A call comes in") to
// POST {PublicBaseUrl}/phone/twilio, then call the number from a phone. The console prints
// "Call from +15551234567 to +15557654321", you hear your own voice, and # hangs up.
// Twilio signs each webhook over the public URL, so PublicBaseUrl must match the tunnel exactly; a
// mismatch shows as 403 responses in the tunnel's log. A missing setting stops the server at
// startup with a message naming its key, such as Twilio:AuthToken.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /getting-started/answer-a-phone-call, /guides/configuration, /guides/call-identity

using HPD.Audio.Calls;
using HPD.Audio.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5211");

builder.Services.AddAudioCalls(async (call, ct) =>
{
    // The call is connected here. From and To hold the numbers whatever the route.
    Console.WriteLine($"Call from {call.From} to {call.To}");
    _ = Task.Run(async () =>
    {
        await foreach (DtmfEvent key in call.ReadDtmfAsync(ct))
        {
            if (key.Digit == DtmfDigit.Pound)
            {
                await call.HangUpAsync();
            }
        }
    }, ct);

    await foreach (AudioFrame frame in call.ReadAudioAsync(ct))
    {
        call.OutboundAudio.TryWrite(frame);
    }
})
    .AddTwilio(builder.Configuration.GetSection("Twilio"));

var app = builder.Build();
app.UseWebSockets(); // Twilio's media stream is a WebSocket
app.MapAudioCalls(); // POST /phone/twilio, its media socket, and /phone/twilio/status
app.Run();
