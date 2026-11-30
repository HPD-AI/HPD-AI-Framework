#:sdk Microsoft.NET.Sdk.Worker
#:property TargetFramework=net10.0
#:package Microsoft.Extensions.Hosting@10.0.13
#:project ../src/HPD-RealtimeMedia.Hosting/HPD-RealtimeMedia.Hosting.csproj

// SIP transfer: answer a call, then hand the caller to someone else (a blind transfer with REFER)
// when the caller presses 1.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-transfer.cs
//
// It listens on 127.0.0.1:5217 (UDP and TCP) and accepts calls from any SIP client on this machine.
// A caller hears a short beep every two seconds until they press 1; the call is then transferred
// to sip:echo@127.0.0.1:5213, the address sip-answer.cs listens on. To try it on one machine, start
// sip-answer.cs, then this example, then call it with sip-dial.cs:
//
//   Dial__To=sip:desk@127.0.0.1:5217 Dial__Digits=1 dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// This console prints "Key 1", "Transferring to sip:echo@127.0.0.1:5213", then
// "Transfer: Succeeded (200)" and "Call ended: Transferred". sip-dial accepts the transfer, places
// a new call to sip-answer, and from then on hears its echo. A transfer that does not complete
// (the target is busy, the caller's side refuses REFER, no answer within 30 s) prints its outcome
// and the call goes on.
//
// Settings are configuration, here from environment variables: Transfer__Target is where to
// transfer (a SIP URI, default sip:echo@127.0.0.1:5213), and Sip__Listen is this side's endpoint
// (default 127.0.0.1:5217).
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia.Hosting
//   dotnet add package Microsoft.Extensions.Hosting
// Docs: /guides/sip-transfer-and-hold, /reference/sip-audio-call

using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;

var builder = Host.CreateApplicationBuilder(args);
IConfigurationSection sip = builder.Configuration.GetSection("Sip");

// Any SIP client on this machine may call; a deployment configures trunks instead.
sip["Listen"] ??= "127.0.0.1:5217";
sip["Media:BindAddress"] ??= "127.0.0.1";
sip["AcceptCallsWithoutTrunk"] ??= "true";
string target = builder.Configuration["Transfer:Target"] ?? "sip:echo@127.0.0.1:5213";

builder.Services.AddAudioCalls(async (call, ct) =>
{
    // Transfer is a SIP member: cast for it.
    var sipCall = (SipAudioCall)call;
    Console.WriteLine($"Connected: {call.From} called {call.To}; press 1 to be transferred");
    using var beeping = CancellationTokenSource.CreateLinkedTokenSource(ct);
    Task beeps = BeepAsync(call, beeping.Token);
    try
    {
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(ct))
        {
            char key = DtmfDigits.ToChar(dtmf.Digit);
            Console.WriteLine($"Key {key}");
            if (key != '1')
            {
                continue;
            }

            Console.WriteLine($"Transferring to {target}");
            await beeping.CancelAsync();

            // Sends REFER and waits for the final NOTIFY from the caller's side. Succeeded ends this
            // call with AudioCallEnd.Transferred; any other outcome leaves the call connected.
            SipTransferOutcome outcome = await sipCall.TransferAsync(target, cancellationToken: ct);
            Console.WriteLine($"Transfer: {outcome.Kind}{(outcome.StatusCode is { } status ? $" ({status})" : "")}");
            if (outcome.Transferred)
            {
                break;
            }
        }
    }
    catch (Exception exception) when (exception is OperationCanceledException or AudioCallException or ObjectDisposedException)
    {
    }

    await beeping.CancelAsync();
    await beeps;
    await call.WaitForEndAsync(CancellationToken.None);
    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddSip(sip);
builder.Build().Run();

// A 200 ms, 660 Hz beep every two seconds, so the caller knows the call is up. Between beeps the
// call's idle fill keeps RTP flowing.
static async Task BeepAsync(AudioCall call, CancellationToken ct)
{
    var format = new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
    try
    {
        while (true)
        {
            await using IAudioSource beep = AudioSources.Tone(660, format, TimeSpan.FromMilliseconds(200), levelDbfs: -15);
            if ((await call.PlayAsync(beep, ct)).Outcome != AudioPlaybackOutcome.Completed)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1800), ct);
        }
    }
    catch (Exception exception) when (exception is OperationCanceledException or AudioCallException)
    {
        // Stopped, or the call ended between beeps.
    }
}
