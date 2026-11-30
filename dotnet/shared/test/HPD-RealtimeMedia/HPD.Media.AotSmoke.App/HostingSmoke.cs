#nullable enable

using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.Audio.Sip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>
/// The hosting block of the AOT smoke app: the generic host with <c>AddAudioCalls</c> and two SIP endpoints from in-memory
/// configuration (bound through the configuration binding source generator), one call from one endpoint to the other with
/// audio frames received on both sides, and the host's metrics recorded through the application's meter factory.
/// </summary>
internal static class HostingSmoke
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = timeout.Token;
        var connected = new List<AudioCall>();
        var heard = new TaskCompletionSource[] { new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously) };

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Callee:Name"] = "callee",
            ["Callee:Listen"] = "127.0.0.1:0",
            ["Callee:Transports:0"] = "Udp",
            ["Callee:AcceptCallsWithoutTrunk"] = "true",
            ["Callee:Media:BindAddress"] = "127.0.0.1",
            ["Callee:Media:Codecs:0"] = "PCMU",
            ["Caller:Name"] = "caller",
            ["Caller:Listen"] = "127.0.0.1:0",
            ["Caller:Transports:0"] = "Udp",
            ["Caller:Media:BindAddress"] = "127.0.0.1",
            ["Caller:Media:Codecs:0"] = "PCMU"
        });
        builder.Services.AddAudioCalls(async (call, ct) =>
            {
                int side;
                lock (connected)
                {
                    side = connected.Count;
                    connected.Add(call);
                }

                // Each side sends 20 ms frames and waits to hear the other side.
                var silence = new short[160];
                _ = Task.Run(async () =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await call.PlayAsync(silence, new HPD.Audio.Primitives.AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = HPD.Audio.Primitives.AudioSampleFormat.Pcm16 }, ct);
                    }
                }, ct);
                await foreach (HPD.Audio.Primitives.AudioFrame _ in call.ReadAudioAsync(ct))
                {
                    heard[Math.Min(side, 1)].TrySetResult();
                    break;
                }

                await call.WaitForEndAsync(ct);
            })
            .AddSip(builder.Configuration.GetSection("Callee"))
            .AddSip(builder.Configuration.GetSection("Caller"));
        using IHost host = builder.Build();

        IMeterFactory meters = host.Services.GetRequiredService<IMeterFactory>();
        long admitted = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Meter.Name == AudioCallDiagnostics.MeterName && instrument.Name == "hpd.calls.admitted")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref admitted, value));
        listener.Start();

        await host.StartAsync(token);
        SipEndpoint callee = host.Services.GetRequiredKeyedService<SipEndpoint>("callee");
        SipEndpoint caller = host.Services.GetRequiredKeyedService<SipEndpoint>("caller");
        int port = callee.Stack.Listeners[0].BoundEndPoint.Port;

        AudioCall call = await caller.DialAsync(new AudioCallDialRequest { To = $"sip:agent@127.0.0.1:{port}", From = "smoke" }, token);
        await call.WaitForConnectedAsync(token);
        await Task.WhenAll(heard[0].Task, heard[1].Task).WaitAsync(token);
        Require(Interlocked.Read(ref admitted) == 2, $"The host's metrics recorded {Interlocked.Read(ref admitted)} admitted calls, not 2.");
        Require(call.Route == "sip", "The placed call's route is not 'sip'.");

        await host.StopAsync(token);
        Require(call.End == AudioCallEnd.HostStopped, $"The call ended with {call.End}, not HostStopped.");
        Console.WriteLine("Hosting smoke passed: generic host, AddSip from configuration, one call between two endpoints, metrics through IMeterFactory.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
