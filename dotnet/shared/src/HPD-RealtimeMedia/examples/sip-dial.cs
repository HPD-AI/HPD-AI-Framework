#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj

// SIP dial: place a call, print how it progresses and its outcome, then talk to the other side.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs
//
// By default it calls sip:echo@127.0.0.1:5213, the address sip-answer.cs listens on, from its own
// endpoint on 127.0.0.1:5214. Start sip-answer.cs first. The console prints the progress
// ("Progress: Trying", "Progress: Ringing" when the far end rings), then "Outcome: connected" or the
// failure ("Outcome: remote_busy (SIP 486 Busy Here)", "Outcome: not_found (SIP 404 Not Found)", and
// so on). Connected, it plays a 440 Hz tone for 10 seconds and prints the level it hears back each
// second (sip-answer echoes the tone, so the level is well above zero), prints the keys the far
// end sends, then hangs up. A transfer the far end asks for (sip-transfer.cs) is accepted: the call
// moves to the transfer target and the console says so.
//
// With --check it tests a call end to end instead, against sip-answer.cs: the echo must come back,
// and the digits 42 followed by # must be read back as DTMF 42. It prints "Check passed" and exits
// with 0, or prints what failed and exits with 1.
//
// Settings come from the command line (--name value) or the environment:
//
//   --to      SIP_TO                  whom to call: a SIP URI, or a number with --trunk
//   --listen  SIP_LISTEN              address of this side's endpoint (default 127.0.0.1)
//   --port    SIP_PORT                SIP port of this side's endpoint (default 5214)
//   --trunk   SIP_TRUNK_ADDRESS       call through a trunk: host[:port], such as acme.pstn.twilio.com
//   --transport SIP_TRUNK_TRANSPORT   udp, tcp, or tls (default: RFC 3263 selection)
//   --from    SIP_FROM                caller ID: a number the trunk lets you present
//   --user    SIP_TRUNK_USER          user name for the trunk's digest challenges;
//             SIP_TRUNK_PASSWORD      its password (environment only)
//   --digits  SIP_DIGITS              DTMF to send once the call connects ('w' pauses 0.5 s)
//   --seconds SIP_SECONDS             how long to stay on the call (default 10)
//
// For example, a number through a provider trunk (the call fails with authentication_failed when
// the credentials are refused, with declined when the caller ID is not allowed):
//
//   export SIP_TRUNK_PASSWORD=...
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs -- --to +15551234567 \
//     --trunk acme.pstn.twilio.com --transport tls --from +15557654321 --user acme
//
// Calls through a provider need this side reachable for media (a public address); see the docs.
// In your own app, reference the package instead of the project:
//   dotnet add package HPD-RealtimeMedia
// Docs: /guides/sip-outbound-calls, /reference/sip-audio-call, /guides/sip-trunk-providers

using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia;

string to = Setting("to", "SIP_TO") ?? "sip:echo@127.0.0.1:5213";
IPAddress listen = IPAddress.Parse(Setting("listen", "SIP_LISTEN") ?? "127.0.0.1");
int port = int.Parse(Setting("port", "SIP_PORT") ?? "5214");
string? trunkAddress = Setting("trunk", "SIP_TRUNK_ADDRESS");
string? from = Setting("from", "SIP_FROM");
string? digitsAfterAnswer = Setting("digits", "SIP_DIGITS");
int seconds = int.Parse(Setting("seconds", "SIP_SECONDS") ?? "10");
bool check = args.Contains("--check");

// Every call of this endpoint runs through the host: the call placed here, and the new call of a
// transfer the far end asks for. The handler keeps each call up until it ends.
var transferredCalls = Channel.CreateUnbounded<SipAudioCall>();
await using var calls = new AudioCallHost(async (call, ct) =>
{
    if (call is SipAudioCall { Info.TransferredFrom: not null } transferred)
    {
        transferredCalls.Writer.TryWrite(transferred);
    }

    try
    {
        await Task.Delay(Timeout.Infinite, ct);
    }
    catch (OperationCanceledException)
    {
    }
});

var options = new SipEndpointOptions
{
    Listeners =
    [
        new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(listen, port) },
        new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(listen, port) }
    ],
    Trunks = trunkAddress is null ? [] : [Trunk(trunkAddress)],
    Calls = RealtimeMediaDefaults.Sip with { BindAddress = listen },
    TransferRequested = (request, _) =>
    {
        Console.WriteLine($"Transfer requested to {request.Target}: accepted");
        return ValueTask.FromResult(true);
    }
};
await using var endpoint = new SipEndpoint(calls, options);
await endpoint.StartAsync();

SipAudioCall call;
try
{
    call = await endpoint.PlaceCallAsync(new SipDialRequest { To = to, From = from, DigitsAfterAnswer = digitsAfterAnswer });
}
catch (AudioCallException exception)
{
    // Refused before an INVITE went out: a trunk limit, no free RTP ports, or SRTP over plain signaling.
    Console.WriteLine($"Outcome: {Wire(exception.Reason)} ({exception.Message})");
    return 1;
}

Console.WriteLine($"Calling {call.Info.CalledUri} from {call.Info.CallerUri}");
_ = Task.Run(async () =>
{
    await foreach (SipCallProgress progress in call.ReadProgressAsync())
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
    // The mapped reason, and the exact SIP outcome (status, Reason header) on Termination.
    SipSessionTermination? termination = call.Termination;
    string sip = termination?.StatusCode is { } status ? $"SIP {status} {termination.Response?.ReasonPhrase}" : termination?.Cause.ToString() ?? "no response";
    Console.WriteLine($"Outcome: {Wire(exception.Reason)} ({sip}{(termination?.Reason is { } reason ? $", Reason: {reason}" : "")})");
    return 1;
}

Console.WriteLine("Outcome: connected");
if (check)
{
    bool passed = await CheckAsync(call);
    await call.HangUpAsync();
    return passed ? 0 : 1;
}

using var done = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
SipAudioCall current = call;
while (!done.IsCancellationRequested)
{
    await TalkAsync(current, done.Token);
    if (current.End != AudioCallEnd.Transferred)
    {
        break;
    }

    // The far end transferred this call: the new call to the transfer target carries on.
    Console.WriteLine("The call was transferred; following the new call");
    try
    {
        current = await transferredCalls.Reader.ReadAsync(done.Token);
        await current.WaitForConnectedAsync(done.Token);
        Console.WriteLine($"Connected to {current.Info.CalledUri}");
    }
    catch (Exception exception) when (exception is OperationCanceledException or AudioCallException)
    {
        Console.WriteLine($"The transferred call did not connect: {current.Failure}");
        break;
    }
}

if (current.End is null)
{
    await current.HangUpAsync();
}

Console.WriteLine($"Call ended: {current.End} {current.Failure}");
return 0;

// Plays a tone and prints the level heard back each second, and the keys the far end sends, until
// the token fires or the call ends.
async Task TalkAsync(SipAudioCall talking, CancellationToken ct)
{
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    _ = talking.WaitForEndAsync().ContinueWith(_ => stop.Cancel(), TaskScheduler.Default);
    Task tone = PlayToneAsync(talking.OutboundAudio!, stop.Token);
    Task keys = Task.Run(async () =>
    {
        try
        {
            await foreach (DtmfEvent dtmf in talking.ReadDtmfAsync(stop.Token))
            {
                Console.WriteLine($"Key {DtmfDigits.ToChar(dtmf.Digit)} from the far end ({dtmf.Source})");
            }
        }
        catch (OperationCanceledException)
        {
        }
    });

    double loudest = 0;
    DateTime next = DateTime.UtcNow.AddSeconds(1);
    try
    {
        while (true)
        {
            AudioReadResult read = await talking.InboundAudio!.ReadAsync(stop.Token);
            if (!read.HasFrame)
            {
                break;
            }

            loudest = Math.Max(loudest, Rms(read.Frame));
            if (DateTime.UtcNow >= next)
            {
                Console.WriteLine($"Level heard: {loudest:F0}");
                loudest = 0;
                next = next.AddSeconds(1);
            }
        }
    }
    catch (OperationCanceledException)
    {
    }

    await stop.CancelAsync();
    await Task.WhenAll(tone, keys);
}

// The end-to-end check against sip-answer.cs: the echo comes back, and DTMF 42# is read back as 42.
async Task<bool> CheckAsync(SipAudioCall checking)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var toneStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
    Task tone = PlayToneAsync(checking.OutboundAudio!, toneStop.Token);
    double heard = 0;
    try
    {
        while (heard < 1000)
        {
            AudioReadResult read = await checking.InboundAudio!.ReadAsync(timeout.Token);
            heard = read.HasFrame ? Math.Max(heard, Rms(read.Frame)) : throw new OperationCanceledException();
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine($"Check failed: no echo came back (loudest level {heard:F0})");
        return false;
    }
    finally
    {
        await toneStop.CancelAsync();
        await tone;
    }

    Console.WriteLine($"Echo heard (level {heard:F0})");
    var readBack = new StringBuilder();
    Task reading = Task.Run(async () =>
    {
        await foreach (DtmfEvent dtmf in checking.ReadDtmfAsync(timeout.Token))
        {
            readBack.Append(DtmfDigits.ToChar(dtmf.Digit));
            if (readBack.Length == 2)
            {
                return;
            }
        }
    });
    try
    {
        await checking.SendDtmfAsync("42#", TimeSpan.FromMilliseconds(120), timeout.Token);
        await reading;
    }
    catch (OperationCanceledException)
    {
    }

    if (readBack.ToString() != "42")
    {
        Console.WriteLine($"Check failed: sent DTMF 42#, read back '{readBack}'");
        return false;
    }

    Console.WriteLine("DTMF 42 read back");
    Console.WriteLine("Check passed");
    return true;
}

async Task PlayToneAsync(IAudioSink sink, CancellationToken ct)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        for (int frame = 0; await timer.WaitForNextTickAsync(ct); frame++)
        {
            byte[] pcm = new byte[samples * 2 * format.ChannelCount];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * 440 * ((frame * samples) + i) / format.SampleRate) * 8000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            // Frames written before the call connects are dropped; the call sends nothing before the answer.
            sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
        }
    }
    catch (OperationCanceledException)
    {
    }
}

static double Rms(in AudioFrame frame)
{
    ReadOnlySpan<byte> data = frame.Data.Span;
    double sum = 0;
    int count = data.Length / 2;
    for (int i = 0; i < count; i++)
    {
        double sample = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
        sum += sample * sample;
    }

    return count == 0 ? 0 : Math.Sqrt(sum / count);
}

// The wire name of a failure reason, as problem documents and the docs write it: RemoteBusy is remote_busy.
static string Wire(AudioCallFailure reason) =>
    string.Concat(reason.ToString().Select((c, i) => char.IsUpper(c) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(c) : c.ToString()));

SipTrunk Trunk(string address)
{
    string? transport = Setting("transport", "SIP_TRUNK_TRANSPORT");
    string? user = Setting("user", "SIP_TRUNK_USER");
    return new SipTrunk
    {
        Name = "trunk",
        Outbound = new SipOutboundTrunk
        {
            Address = address,
            Transport = transport is null ? null : Enum.Parse<SipTransportProtocol>(transport, ignoreCase: true),
            Credentials = user is null ? null : new SipCredentials { UserName = user, Password = Environment.GetEnvironmentVariable("SIP_TRUNK_PASSWORD") },
            Numbers = from is null ? [] : [from]
        }
    };
}

string? Setting(string name, string variable)
{
    int index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : Environment.GetEnvironmentVariable(variable);
}
