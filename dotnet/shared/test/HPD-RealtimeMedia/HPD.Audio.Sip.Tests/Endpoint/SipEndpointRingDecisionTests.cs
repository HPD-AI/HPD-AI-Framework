#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Audio.Sip.Tests.Diagnostics;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// <see cref="SipCallDecision.Ring"/> needs a handler that starts on admission: under the default
/// <see cref="AudioCallHandlerStart.Connected"/> nothing could answer the ringing call, so the endpoint refuses it at once with
/// 500 and an Error event instead of letting it ring into <see cref="SipEndpointOptions.RingingTimeout"/>.
/// </summary>
public sealed class SipEndpointRingDecisionTests
{
    [Fact]
    public async Task RingUnderHandlerStartConnected_IsRefusedWith500_AndLoggedAsAnErrorOnce()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring),
            LoggerFactory = logs
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        for (int i = 0; i < 2; i++)
        {
            SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
            Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(call));
            Assert.Equal(500, call.Termination?.StatusCode);
            Assert.Equal("Ringing Needs HandlerStart Admitted", call.Termination?.Response?.ReasonPhrase);
            await ClosedAsync(call);
        }

        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(0, callee.Host.ActiveCalls);
        CapturedLog error = Assert.Single(logs.WithId(3060));
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Equal("SipRingNeedsAdmittedHandlerStart", error.EventId.Name);
        Assert.Contains("HandlerStart", error.Message, StringComparison.Ordinal);
        CapturedLog again = Assert.Single(logs.WithId(3061));
        Assert.Equal(LogLevel.Debug, again.Level);
    }

    [Fact]
    public async Task RingUnderHandlerStartAdmitted_Rings()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring),
            LoggerFactory = logs
        }, handlerStart: AudioCallHandlerStart.Admitted);
        callee.OnCall = async (call, token) =>
        {
            await Task.Delay(300, token);
            await ((SipAudioCall)call).AnswerAsync(token);
            await Task.Delay(Timeout.Infinite, token);
        };
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Null(await OutcomeAsync(call));
        Assert.NotEmpty(callee.Sent(text => CallKit.IsResponse(text, 180, "INVITE")));
        Assert.Empty(logs.WithId(3060));
        await call.HangUpAsync();
    }

    [Fact]
    public async Task AnswerUnderHandlerStartConnected_RunsTheHandlerOnceConnected()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Answer)
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Null(await OutcomeAsync(call));
        Assert.Equal(AudioCallState.Connected, (await callee.NextCallAsync()).State);
        await call.HangUpAsync();
    }
}
