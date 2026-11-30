#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary><c>AddSip</c> with a real host: the endpoints start and stop with the application.</summary>
public sealed class SipEndpointHostingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task AddSip_StartsWithTheHost_RunsCallsThroughTheHostsHandler_StopsWithTheHost()
    {
        var handled = new ConcurrentQueue<AudioCall>();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddAudioCalls(async (call, token) =>
            {
                handled.Enqueue(call);
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            })
            .AddSip(_ => Options() with { Name = "first" })
            .AddSip(_ => Options() with { Name = "second" });

        using IHost host = builder.Build();
        SipEndpoint[] endpoints = [.. host.Services.GetServices<SipEndpoint>()];
        Assert.Equal(2, endpoints.Length);
        Assert.NotSame(endpoints[0], endpoints[1]);
        Assert.Same(endpoints[1], host.Services.GetRequiredService<SipEndpoint>());
        Assert.Same(endpoints[0], host.Services.GetRequiredKeyedService<SipEndpoint>("first"));
        Assert.Same(endpoints[1], host.Services.GetRequiredKeyedService<SipEndpoint>("second"));
        Assert.Null(host.Services.GetKeyedService<SipEndpoint>("third"));
        Assert.Throws<InvalidOperationException>(() => endpoints[0].Stack);

        await host.StartAsync();
        int port = endpoints[0].Stack.Listeners[0].BoundEndPoint.Port;
        Assert.NotEqual(0, port);

        SipAudioCall outgoing = await endpoints[1].PlaceCallAsync(new SipDialRequest { To = $"sip:bob@127.0.0.1:{port}", From = "alice" });
        await outgoing.WaitForConnectedAsync().WaitAsync(Timeout);
        await Eventually(() => handled.Count == 2, "the host's handler runs both calls");
        SipAudioCall incoming = handled.OfType<SipAudioCall>().Single(call => call.Direction == AudioCallDirection.Inbound);
        Assert.Equal("bob", incoming.Info.CalledUri.User);

        // Routes stop in reverse order: the second endpoint ends its call (BYE), which the first one's call hears.
        await host.StopAsync();
        Assert.Equal(AudioCallEnd.HostStopped, outgoing.End);
        Assert.Equal(AudioCallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(AudioCallState.Closed, incoming.State);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await endpoints[0].PlaceCallAsync(new SipDialRequest { To = "sip:bob@127.0.0.1" }));
    }

    [Fact]
    public async Task AddSip_InvalidOptions_FailTheHostStart()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddSip(_ => Options() with { Listeners = [] });

        using IHost host = builder.Build();
        await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync());
    }

    private static SipEndpointOptions Options() => new()
    {
        Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
        AcceptCallsWithoutTrunk = true,
        Calls = new SipAudioCallOptions { BindAddress = IPAddress.Loopback, Inactivity = null }
    };

    private static async Task Eventually(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(20);
        }
    }
}
