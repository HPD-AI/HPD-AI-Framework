#:sdk Microsoft.NET.Sdk.Worker
#:property TargetFramework=net10.0
#:package Microsoft.Extensions.Hosting@10.0.13
#:project ../src/HPD-RealtimeMedia.Hosting/HPD-RealtimeMedia.Hosting.csproj

// SIP dial: place a call with IAudioCallDialer, print its progress and outcome, then talk.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// It calls sip:echo@127.0.0.1:5213, where sip-answer.cs listens (start it first), from its own
// endpoint on 127.0.0.1:5214, and prints "Progress: Trying", then "Outcome: connected" or the failure,
// such as "Outcome: RemoteBusy (SIP 486 Busy Here)". Connected, it plays a 440 Hz tone for 10 s,
// prints the level heard back each second (sip-answer echoes it) and the far end's keys, then hangs up
// ("Call ended: HungUp"). A transfer the far end asks for (sip-transfer.cs) is accepted, and the new
// call carries on the same way. With --check it also tests the call against sip-answer.cs: the echo
// must come back and DTMF 42# must be read back as 42; it prints "Check passed" and exits with 0, or
// prints what failed and exits with 1.
//
// Settings are configuration, here from environment variables: Dial__To (a SIP URI, or a number
// through a trunk), Dial__From (caller ID), Dial__Digits (DTMF to send on answer), Dial__Seconds
// (default 10), Sip__Listen (default 127.0.0.1:5214), and a trunk, which every call then goes
// through. For example, Twilio Elastic SIP Trunking (with a public address for media):
//
//   export Sip__Trunks__0__Name=twilio Sip__Trunks__0__Preset=Twilio Sip__Trunks__0__TerminationName=acme
//   export Sip__Trunks__0__UserName=acme Sip__Trunks__0__Password=... Sip__PublicAddress=198.51.100.7
//   Dial__To=+15551234567 Dial__From=+15557654321 dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia.Hosting
//   dotnet add package Microsoft.Extensions.Hosting
// Docs: /getting-started/place-a-phone-call, /guides/sip-outbound-calls, /reference/audio-call-dialer

using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;

bool check = args.Contains("--check");

// No args: --check is this example's switch, not configuration.
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning); // this console prints its own progress
IConfigurationSection sip = builder.Configuration.GetSection("Sip");
sip["Listen"] ??= "127.0.0.1:5214";
sip["Media:BindAddress"] ??= IPEndPoint.Parse(sip["Listen"]!).Address.ToString();
IConfigurationSection dial = builder.Configuration.GetSection("Dial");

// Every call runs this once it connects: the call placed here, and the new call of a transfer the far
// end asks for. It talks until the call ends: a tone out, the level heard back each second, and the
// far end's keys.
var echoHeard = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
builder.Services.AddAudioCalls(async (call, ct) =>
{
    if (call is SipAudioCall { Info.TransferredFrom: not null })
    {
        Console.WriteLine($"The call was transferred: connected to {call.To}");
    }

    await using IAudioSource tone = AudioSources.Tone(440, new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 });
    Task playing = call.PlayAsync(tone, ct);
    _ = Task.Run(async () =>
    {
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync())
        {
            Console.WriteLine($"Key {DtmfDigits.ToChar(dtmf.Digit)} from the far end ({dtmf.Source})");
        }
    });
    while (await LoudestAsync(call, TimeSpan.FromSeconds(1), ct) is { } level)
    {
        Console.WriteLine($"Level heard: {level:F0}");
        if (level >= 1000)
        {
            echoHeard.TrySetResult(level);
        }
    }

    await playing;
    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddSip(sip, options => options with
    {
        TransferRequested = (request, _) =>
        {
            Console.WriteLine($"Transfer requested to {request.Target}: accepted");
            return ValueTask.FromResult(true);
        }
    });
using IHost host = builder.Build();
await host.StartAsync();

AudioCall call;
try
{
    var request = new AudioCallDialRequest { To = dial["To"] ?? "sip:echo@127.0.0.1:5213", From = dial["From"], DigitsAfterAnswer = dial["Digits"] };
    call = await host.Services.GetRequiredService<IAudioCallDialer>().DialAsync(request);
}
catch (AudioCallException exception)
{
    // Refused before an INVITE went out: a trunk limit, no free RTP ports, or SRTP over plain signaling.
    Console.WriteLine($"Outcome: {exception.Reason} ({exception.Message})");
    return 1;
}

// Progress and the SIP outcome are SIP members: cast for them.
var placed = (SipAudioCall)call;
Console.WriteLine($"Calling {call.To} from {call.From} via {call.Route}");
_ = Task.Run(async () =>
{
    await foreach (SipCallProgress progress in placed.ReadProgressAsync())
    {
        if (progress != SipCallProgress.None)
        {
            Console.WriteLine($"Progress: {progress}");
        }
    }
});

try
{
    await call.WaitForConnectedAsync();
}
catch (AudioCallException exception)
{
    SipSessionTermination? end = placed.Termination;
    string status = end?.StatusCode is { } code ? $"SIP {code} {end.Response?.ReasonPhrase}" : end?.Cause.ToString() ?? "no response";
    Console.WriteLine($"Outcome: {exception.Reason} ({status}{(end?.Reason is { } reason ? $", Reason: {reason}" : "")})");
    return 1;
}

Console.WriteLine("Outcome: connected");
bool passed = !check || await CheckAsync(call, echoHeard.Task);
if (!check)
{
    // Stay on the call, or on the call a transfer moves it to, for the configured time.
    using var done = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(dial["Seconds"] ?? "10")));
    try
    {
        await call.WaitForEndAsync(done.Token);
        await Task.Delay(call.End == AudioCallEnd.Transferred ? Timeout.Infinite : 0, done.Token);
    }
    catch (OperationCanceledException)
    {
    }
}

await call.HangUpAsync();
await host.StopAsync(); // ends the call a transfer moved to
return passed ? 0 : 1;

// The end-to-end check against sip-answer.cs: the tone's echo comes back, and DTMF 42# is read back as 42.
static async Task<bool> CheckAsync(AudioCall call, Task<double> echoHeard)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        Console.WriteLine($"Echo heard (level {await echoHeard.WaitAsync(timeout.Token):F0})");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("Check failed: no echo came back");
        return false;
    }

    var readBack = new StringBuilder();
    Task reading = Task.Run(async () =>
    {
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(timeout.Token))
        {
            if (readBack.Append(DtmfDigits.ToChar(dtmf.Digit)).Length == 2)
            {
                return;
            }
        }
    });
    try
    {
        await call.SendDtmfAsync("42#", TimeSpan.FromMilliseconds(120), timeout.Token);
        await reading;
    }
    catch (OperationCanceledException)
    {
    }

    Console.WriteLine(readBack.ToString() == "42" ? "DTMF 42 read back\nCheck passed" : $"Check failed: sent DTMF 42#, read back '{readBack}'");
    return readBack.ToString() == "42";
}

// The loudest frame (RMS of its samples) heard within the window, or null once the call's audio ends.
static async Task<double?> LoudestAsync(AudioCall call, TimeSpan window, CancellationToken cancellationToken)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(window);
    double loudest = 0;
    try
    {
        await foreach (AudioFrame frame in call.ReadAudioAsync(timeout.Token))
        {
            ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(frame.Data.Span); // PCM16, little-endian
            double sum = 0;
            foreach (short sample in samples)
            {
                sum += (double)sample * sample;
            }

            loudest = Math.Max(loudest, samples.IsEmpty ? 0 : Math.Sqrt(sum / samples.Length));
        }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return loudest; // the window is over
    }
    catch (OperationCanceledException)
    {
    }

    return null;
}
