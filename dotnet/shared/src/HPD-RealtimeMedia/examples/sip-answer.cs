#:sdk Microsoft.NET.Sdk.Worker
#:property TargetFramework=net10.0
#:package Microsoft.Extensions.Hosting@10.0.13
#:project ../src/HPD-RealtimeMedia.Hosting/HPD-RealtimeMedia.Hosting.csproj

// SIP answer: answer phone calls from a PBX, a SIP trunk, or a softphone, echo the caller, and run
// a DTMF menu, on the generic host with no web server.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-answer.cs
//
// With no trunk configured it listens on 127.0.0.1:5213 (UDP and TCP) and accepts calls from any
// SIP client on this machine. Call sip:echo@127.0.0.1:5213 from a softphone (or run sip-dial.cs):
// the console prints "Call from sip:... to sip:echo@127.0.0.1:5213 via sip", and you hear
// yourself. Keys on the caller's keypad print as "Key 4 (Rfc4733)" (or SipInfo). Digits build an
// entry; # reads the entry back to the caller as DTMF and prints "Entry 1234, sent back"; * turns
// the echo off and on; 0 hangs up. The host's log lines show each call admitted, connected, and
// ended. Ctrl+C stops the endpoint and ends its calls.
//
// To take calls from a trunk or PBX instead, configure the Sip section; the endpoint then accepts
// only calls that match a trunk (403 for other sources, 404 for other numbers). For example, a
// provider that sends from 203.0.113.0/24 to your public address:
//
//   export Sip__Listen=0.0.0.0:5060
//   export Sip__PublicAddress=198.51.100.7
//   export Sip__Media__Ports=10000-20000
//   export Sip__Trunks__0__Name=provider
//   export Sip__Trunks__0__AllowedSources__0=203.0.113.0/24
//   export Sip__Trunks__0__InboundNumbers__0=+15551234567
//
// Sip__Trunks__0__Authentication__UserName and __Password make the trunk prove a digest user
// instead; Sip__Trunks__0__Registrar=sip:pbx.example.com with __UserName and __Password registers
// as a PBX extension. Listening beyond localhost needs a trunk; the example refuses to start
// without one.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia.Hosting
//   dotnet add package Microsoft.Extensions.Hosting
// Docs: /getting-started/answer-a-sip-trunk, /guides/sip-calls, /guides/configuration,
// /reference/configuration-schema

using System.Net;
using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;

var builder = Host.CreateApplicationBuilder(args);
IConfigurationSection sip = builder.Configuration.GetSection("Sip");

// Defaults for a run on this machine; the configuration overrides each one. Without a trunk, any
// SIP client that reaches the listener may call: only on localhost.
sip["Listen"] ??= "127.0.0.1:5213";
sip["Media:BindAddress"] ??= IPEndPoint.Parse(sip["Listen"]!).Address.ToString();
bool trunks = sip.GetSection("Trunks").Exists();
if (!trunks && !IPAddress.IsLoopback(IPEndPoint.Parse(sip["Listen"]!).Address))
{
    Console.WriteLine("Listening beyond localhost needs a trunk: configure Sip:Trunks; see the comment at the top of sip-answer.cs.");
    return 1;
}

sip["AcceptCallsWithoutTrunk"] ??= (!trunks).ToString();

builder.Services.AddAudioCalls(AnswerAsync)
    .AddSip(sip);
builder.Build().Run();
return 0;

// Runs once each call connects; the call hangs up when it returns.
static async Task AnswerAsync(AudioCall call, CancellationToken ct)
{
    Console.WriteLine($"Call from {call.From} to {call.To} via {call.Route}");
    Console.WriteLine("Connected: you hear yourself; digits then # read them back, * toggles the echo, 0 hangs up");
    bool echo = true;

    // The echo: every inbound frame goes straight back out, in the call's format.
    Task echoing = Task.Run(async () =>
    {
        await foreach (AudioFrame frame in call.ReadAudioAsync())
        {
            if (Volatile.Read(ref echo))
            {
                call.OutboundAudio.TryWrite(frame);
            }
        }
    }, CancellationToken.None);

    var entry = new StringBuilder();
    try
    {
        // ReadDtmfAsync ends when the call closes; a digit sent both as RFC 4733 and SIP INFO arrives once.
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(ct))
        {
            char key = DtmfDigits.ToChar(dtmf.Digit);
            Console.WriteLine($"Key {key} ({dtmf.Source})");
            switch (key)
            {
                case '#' when entry.Length > 0:
                    string digits = entry.ToString();
                    entry.Clear();
                    await call.SendDtmfAsync(digits, TimeSpan.FromMilliseconds(120), ct);
                    Console.WriteLine($"Entry {digits}, sent back");
                    break;
                case '*':
                    Volatile.Write(ref echo, !Volatile.Read(ref echo));
                    if (!Volatile.Read(ref echo))
                    {
                        await call.ClearOutboundAudioAsync(ct);
                    }

                    Console.WriteLine($"Echo {(Volatile.Read(ref echo) ? "on" : "off")}");
                    break;
                case '0':
                    await call.HangUpAsync(cancellationToken: ct);
                    break;
                case '#':
                    break;
                default:
                    entry.Append(key);
                    break;
            }
        }
    }
    catch (Exception exception) when (exception is OperationCanceledException or AudioCallException)
    {
        // The call ended, possibly while digits were being sent back.
    }

    await echoing;
    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
}
