#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj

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
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-dial.cs -- --to sip:desk@127.0.0.1:5217 --digits 1
//
// This console prints "Key 1", "Transferring to sip:echo@127.0.0.1:5213", then
// "Transfer: Succeeded (200)" and "Call ended: Transferred". sip-dial accepts the transfer, places
// a new call to sip-answer, and from then on hears its echo. A transfer that does not complete
// (the target is busy, the caller's side refuses REFER, no answer within 30 s) prints its outcome
// and the call goes on.
//
// Settings come from the command line (--name value) or the environment:
//
//   --port    SIP_PORT                SIP port (default 5217)
//   --target  SIP_TRANSFER_TARGET     where to transfer: a SIP URI (default sip:echo@127.0.0.1:5213)
// In your own app, reference the package instead of the project:
//   dotnet add package HPD-RealtimeMedia
// Docs: /guides/sip-transfer-and-hold, /reference/sip-audio-call

using System.Buffers.Binary;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia;

int port = int.Parse(Setting("port", "SIP_PORT") ?? "5217");
string target = Setting("target", "SIP_TRANSFER_TARGET") ?? "sip:echo@127.0.0.1:5213";

await using var calls = new AudioCallHost(async (call, ct) =>
{
    var sip = (SipAudioCall)call;
    try
    {
        await call.WaitForConnectedAsync(ct);
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"Call not connected: {exception.Reason}");
        return;
    }

    Console.WriteLine($"Connected: {sip.Info.CallerUri} called {sip.Info.CalledUri}; press 1 to be transferred");
    using var beeping = CancellationTokenSource.CreateLinkedTokenSource(ct);
    Task beeps = BeepAsync(call.OutboundAudio!, beeping.Token);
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
            SipTransferOutcome outcome = await sip.TransferAsync(target, cancellationToken: ct);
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
});

var options = new SipEndpointOptions
{
    Listeners =
    [
        new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, port) },
        new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, port) }
    ],

    // Any SIP client on this machine may call; a deployment configures trunks instead.
    AcceptCallsWithoutTrunk = true,
    Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Loopback }
};
await using var endpoint = new SipEndpoint(calls, options);
await endpoint.StartAsync();
Console.WriteLine($"Answering SIP calls on 127.0.0.1:{port}; pressing 1 transfers the caller to {target}. Ctrl+C stops.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (OperationCanceledException)
{
}

// A 200 ms, 660 Hz beep every two seconds, so the caller knows the call is up.
static async Task BeepAsync(IAudioSink sink, CancellationToken ct)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        for (int frame = 0; await timer.WaitForNextTickAsync(ct); frame++)
        {
            if (frame % 100 >= 10)
            {
                continue; // silence between beeps: the call's idle fill keeps RTP flowing
            }

            byte[] pcm = new byte[samples * 2 * format.ChannelCount];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * 660 * ((frame * samples) + i) / format.SampleRate) * 6000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
        }
    }
    catch (OperationCanceledException)
    {
    }
}

string? Setting(string name, string variable)
{
    int index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : Environment.GetEnvironmentVariable(variable);
}
