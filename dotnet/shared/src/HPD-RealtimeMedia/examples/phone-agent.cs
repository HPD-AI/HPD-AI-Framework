#:sdk Microsoft.NET.Sdk.Worker
#:property TargetFramework=net10.0
#:package Microsoft.Extensions.Hosting@10.0.13
#:project ../src/HPD-RealtimeMedia.Hosting/HPD-RealtimeMedia.Hosting.csproj

// Phone agent: a phone service on the generic host, with no web server. A handler class with
// services from dependency injection greets each caller with a WAV file, then echoes them; the SIP
// trunk comes from configuration.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/phone-agent.cs
//
// With no trunk configured it listens on 127.0.0.1:5218 and accepts calls from any SIP client on
// this machine. Call sip:agent@127.0.0.1:5218 from a softphone, or with sip-dial.cs:
//
//   Dial__To=sip:agent@127.0.0.1:5218 dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// The host logs each call admitted, connected, and ended, and the agent logs "Call sip-... from
// sip:127.0.0.1 via sip". The caller hears the greeting, then their own voice. Set
// Agent__Greeting to a 16-bit PCM WAV file (mono or stereo, 8 to 48 kHz) to greet with it;
// without it the agent plays a two-note chime. A file it cannot play stops it at startup.
//
// To answer a Telnyx number instead, configure the trunk, with the preset filling in Telnyx's
// addresses (the agent then accepts only calls that match the trunk):
//
//   export Sip__Listen=0.0.0.0:5060
//   export Sip__PublicAddress=198.51.100.7
//   export Sip__Media__Ports=10000-20000
//   export Sip__Trunks__0__Name=telnyx
//   export Sip__Trunks__0__Preset=Telnyx
//   export Sip__Trunks__0__UserName=acme
//   export Sip__Trunks__0__Password=...
//   export Sip__Trunks__0__Numbers__0=+15557654321
//
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia.Hosting
//   dotnet add package Microsoft.Extensions.Hosting
// Docs: /getting-started/answer-a-sip-trunk, /guides/generic-host, /guides/play-audio,
// /guides/sip-trunk-providers, /guides/deploy-a-phone-service

using HPD.Audio.Calls;
using HPD.Audio.Primitives;

var builder = Host.CreateApplicationBuilder(args);
IConfigurationSection sip = builder.Configuration.GetSection("Sip");

// Defaults for a run on this machine; the configuration overrides each one.
sip["Listen"] ??= "127.0.0.1:5218";
sip["Media:BindAddress"] ??= "127.0.0.1";
sip["AcceptCallsWithoutTrunk"] ??= (!sip.GetSection("Trunks").Exists()).ToString();

string? greeting = builder.Configuration["Agent:Greeting"];
if (greeting is not null)
{
    // Read the header once now, so a file the agent cannot play stops it at startup.
    await using var wav = new WavAudioSource(greeting);
    if (wav.Format.SampleRate is not (8000 or 16000 or 24000 or 32000 or 44100 or 48000))
    {
        throw new NotSupportedException($"{greeting}: {wav.Format.SampleRate} Hz is not a rate calls play; use 8, 16, 24, 32, 44.1, or 48 kHz.");
    }
}

builder.Services.AddSingleton(new Greeting(greeting));
builder.Services.AddAudioCalls<Agent>()
    .AddSip(sip);
builder.Build().Run();

// One instance per call, from a scope the host creates for the call and disposes after it.
sealed class Agent(ILogger<Agent> log, Greeting greeting) : IAudioCallHandler
{
    public async Task HandleAsync(AudioCall call, CancellationToken ct)
    {
        log.LogInformation("Call {Id} from {From} via {Route}", call.Id, call.From, call.Route);
        await greeting.PlayAsync(call, ct);
        await foreach (AudioFrame frame in call.ReadAudioAsync(ct))
        {
            call.OutboundAudio.TryWrite(frame);
        }
    }
}

// The application's own service: plays the greeting, converted to the call's format.
sealed class Greeting(string? path)
{
    private static readonly AudioFormat Chime = new() { SampleRate = 16000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };

    public async Task PlayAsync(AudioCall call, CancellationToken ct)
    {
        if (path is not null)
        {
            await using var wav = new WavAudioSource(path);
            await call.PlayAsync(wav, ct);
            return;
        }

        foreach (double hz in (double[])[660, 880])
        {
            await using IAudioSource note = AudioSources.Tone(hz, Chime, TimeSpan.FromMilliseconds(250));
            await call.PlayAsync(note, ct);
        }
    }
}
