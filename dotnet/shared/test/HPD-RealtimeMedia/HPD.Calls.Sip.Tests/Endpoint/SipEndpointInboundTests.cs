#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using HPD.Calls;
using HPD.Calls.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Calls.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Calls.Sip.Tests.Endpoint;

/// <summary>
/// Design 12.2, incoming calls through a <see cref="SipEndpoint"/> (design section 6.1): answer, ring then answer or reject,
/// ring timeout, redirect, caller CANCEL, capacity, trunk match, digest, caller filter, offer check, and the decision hook.
/// A second endpoint places the calls through an outbound trunk.
/// </summary>
public sealed class SipEndpointInboundTests
{
    [Theory]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    [InlineData(SipTransportProtocol.Tls)]
    public async Task Answer_ConnectsWithTrunkIdentityAndAudio_HangUpEndsBothSides(SipTransportProtocol protocol)
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", protocol, o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", protocol, o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallDirection.Outbound, outgoing.Direction);
        Assert.Same(outgoing, await caller.NextCallAsync());
        SipCall incoming = await callee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        await incoming.WaitForConnectedAsync().WithTimeout();

        Assert.Equal(CallDirection.Inbound, incoming.Direction);
        Assert.Equal("loopback", incoming.Info.Trunk?.Name);
        Assert.True(Number("+15552220000").Matches(incoming.Info.CalledNumber));
        Assert.True(Number("+15551110000").Matches(incoming.Info.CallerNumber));
        Assert.Equal("peer", outgoing.Info.Trunk?.Name);
        if (protocol != SipTransportProtocol.Udp)
        {
            Assert.Equal(protocol, incoming.Info.Request.Transport?.Protocol);
        }

        // Audio both ways.
        await using (AudioTap atCallee = AudioTap.Of(incoming))
        await using (AudioTap atCaller = AudioTap.Of(outgoing))
        {
            Assert.True(await CallKit.CarriesToneAsync(outgoing, atCallee, 440), "the callee did not hear the caller");
            Assert.True(await CallKit.CarriesToneAsync(incoming, atCaller, 660), "the caller did not hear the callee");
        }

        await outgoing.HangUpAsync();
        await ClosedAsync(incoming);
        Assert.Equal(CallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(CallEnd.HungUp, outgoing.End);
        await DrainedAsync(caller);
        await DrainedAsync(callee);
        Assert.Equal(0, caller.Endpoint.Trunks[0].ActiveCalls);
        Assert.Equal(0, callee.Endpoint.Trunks[0].ActiveCalls);
    }

    [Fact]
    public async Task Ring_ThenAnswerFromTheHandler_ConnectsAfterRinging()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: CallHandlerStart.Admitted);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        var ringingSeen = new TaskCompletionSource();
        CallState? handlerSaw = null;
        SipCallProgress? handlerSawProgress = null;
        callee.OnCall = async (call, token) =>
        {
            handlerSaw = call.State;
            handlerSawProgress = ((SipCall)call).Progress;
            await ringingSeen.Task.WaitAsync(token);
            await ((SipCall)call).AnswerAsync(token);
            await Task.Delay(Timeout.Infinite, token);
        };

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "the caller hears ringing");
        Assert.Equal(SipCallProgress.Ringing, incoming.Progress);
        Assert.Equal(CallState.Connecting, incoming.State);
        ringingSeen.SetResult();

        await outgoing.WaitForConnectedAsync().WithTimeout();
        await incoming.WaitForConnectedAsync().WithTimeout();
        // The handler starts on a call that is already ringing (design 6.1 step 7).
        Assert.Equal(CallState.Connecting, handlerSaw);
        Assert.Equal(SipCallProgress.Ringing, handlerSawProgress);
        Assert.Single(callee.Sent(text => CallKit.IsResponse(text, 180, "INVITE")).DistinctBy(text => CallKit.Header(text, "Via")));
        await outgoing.HangUpAsync();
        await ClosedAsync(incoming);
    }

    [Fact]
    public async Task Ring_ThenRejectFromTheHandler_CallerSeesBusyAndTheCallEndsRejected()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: CallHandlerStart.Admitted);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        callee.OnCall = async (call, token) =>
        {
            await ((SipCall)call).RejectAsync(486, cancellationToken: token);
            await Task.Delay(Timeout.Infinite, token);
        };

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        Assert.Equal(CallFailure.RemoteBusy, await OutcomeAsync(outgoing));
        Assert.Equal(486, outgoing.Termination?.StatusCode);
        await ClosedAsync(incoming);
        Assert.Equal(CallEnd.Rejected, incoming.End);
        await DrainedAsync(callee);
        await DrainedAsync(caller);
    }

    [Fact]
    public async Task Ring_NotAnsweredWithinTheRingingTimeout_Refused480NoAnswer()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            RingingTimeout = TimeSpan.FromSeconds(1),
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: CallHandlerStart.Admitted);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        Assert.Equal(CallFailure.NoAnswer, await OutcomeAsync(outgoing));
        Assert.Equal(480, outgoing.Termination?.StatusCode);
        await ClosedAsync(incoming);
        Assert.Equal(CallFailure.NoAnswer, incoming.Failure);
        Assert.Equal(CallEnd.Failed, incoming.End);
        await DrainedAsync(callee);
    }

    [Fact]
    public async Task Redirect_CallerFollowsTheContactToAnotherEndpoint()
    {
        await using EndpointNode target = await EndpointNode.StartAsync("target", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Redirect(SipUri.Parse(target.Uri("moved"))))
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall reached = await target.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        Assert.Equal("moved", reached.Info.CalledUri.User);
        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(200)), "a redirected call is never admitted");
        Assert.Single(callee.Sent(text => CallKit.IsResponse(text, 302, "INVITE") && CallKit.Header(text, "Contact")!.Contains("moved@127.0.0.1", StringComparison.Ordinal)).DistinctBy(text => CallKit.Header(text, "Via")));
        await outgoing.HangUpAsync();
        await ClosedAsync(reached);
    }

    [Fact]
    public async Task Redirect_NotFollowed_CallerFailsUnreachableWithTheContactOnTermination()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Redirect(SipUri.Parse("sip:elsewhere@192.0.2.10"), 301))
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo()],
            Calls = SipMediaDefaults with { FollowRedirects = false }
        });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Unreachable, await OutcomeAsync(outgoing));
        Assert.Equal(301, outgoing.Termination?.StatusCode);
        Assert.Contains("elsewhere@192.0.2.10", outgoing.Termination?.Response?.Headers.GetAll(SipHeaderNames.Contact).Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HangingUpJustAfterThePeersByeWasAnswered_KeepsRemoteHungUp()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        await incoming.WaitForConnectedAsync().WithTimeout();

        // Returns once the callee has answered the BYE, which it does only after its session has recorded it. Its call may
        // not have acted on that yet: ending it now, as a stopping host does, must still report the peer's hang-up.
        await outgoing.HangUpAsync();
        await incoming.HangUpAsync(CallEnd.HostStopped);

        Assert.Equal(CallEnd.RemoteHungUp, incoming.End);
    }

    [Fact]
    public async Task HangingUpJustAfterThePeersCancelWasAnswered_KeepsRemoteHungUp()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: CallHandlerStart.Admitted);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "the caller hears ringing");

        // Returns once the callee's 487 to the INVITE is in, which it sends only after the cancel is on record. Its session
        // and its call may not have acted on it yet: ending the call now, as a stopping host does, must still report the
        // caller giving up.
        await outgoing.HangUpAsync();
        await incoming.HangUpAsync(CallEnd.HostStopped);

        Assert.Equal(CallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(SipSessionEndCause.RemoteCancel, incoming.Termination?.Cause);
    }

    [Fact]
    public async Task CallerCancelWhileRinging_CallEndsRemoteHungUpAndTheHandlerTokenFires()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: CallHandlerStart.Admitted);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        var tokenFired = new TaskCompletionSource();
        callee.OnCall = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => tokenFired.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
        };

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "the caller hears ringing");
        await outgoing.HangUpAsync();

        await ClosedAsync(incoming);
        Assert.Equal(CallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(SipSessionEndCause.RemoteCancel, incoming.Termination?.Cause);
        await tokenFired.Task.WithTimeout();
        Assert.Equal(CallEnd.HungUp, outgoing.End);
        Assert.NotEmpty(callee.Sent(text => CallKit.IsResponse(text, 487, "INVITE")));
        await DrainedAsync(callee);
    }

    [Fact]
    public async Task HostFull_Refused503WithRetryAfter()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] }, maxCalls: 1);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await first.WaitForConnectedAsync().WithTimeout();
        SipCall second = await caller.Endpoint.PlaceCallAsync(Dial("+15552220001"));
        CallFailure? outcome = await OutcomeAsync(second);
        string seen = $"outcome {outcome}, first {first.State}, callee host {callee.Host.ActiveCalls} calls, termination {second.Termination}, response:\n{second.Termination?.Response}";
        Assert.True(outcome == CallFailure.Unreachable && second.Termination?.StatusCode == 503, seen);
        Assert.True(second.Termination?.Response?.Headers.GetAll(SipHeaderNames.RetryAfter) is ["5"], seen);
        await first.HangUpAsync();
    }

    [Fact]
    public async Task TrunkFull_Refused503WithRetryAfter_SlotReturnsWhenTheCallEnds()
    {
        SipTrunk limited = LoopbackInbound() with { Outbound = new SipOutboundTrunk { Address = "127.0.0.1:9", MaxConcurrentCalls = 1 } };
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [limited] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await first.WaitForConnectedAsync().WithTimeout();
        Assert.Equal(1, callee.Endpoint.Trunks[0].ActiveCalls);
        SipCall second = await caller.Endpoint.PlaceCallAsync(Dial("+15552220001"));
        Assert.Equal(CallFailure.Unreachable, await OutcomeAsync(second));
        Assert.Equal(503, second.Termination?.StatusCode);
        Assert.Equal("5", second.Termination?.Response?.Headers.GetAll(SipHeaderNames.RetryAfter).Single());
        Assert.Equal(1, callee.Endpoint.Trunks[0].RefusedCalls);

        await first.HangUpAsync();
        await DrainedAsync(callee);
        Assert.Equal(0, callee.Endpoint.Trunks[0].ActiveCalls);
        SipCall third = await caller.Endpoint.PlaceCallAsync(Dial("+15552220002"));
        await third.WaitForConnectedAsync().WithTimeout();
        await third.HangUpAsync();
    }

    [Fact]
    public async Task UnknownSource_Refused403_UnknownNumber_Refused404()
    {
        SipTrunk elsewhere = new() { Name = "elsewhere", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("10.0.0.0/8")] } };
        await using EndpointNode strict = await EndpointNode.StartAsync("strict", configure: o => o with { Trunks = [elsewhere] });
        SipTrunk numbered = LoopbackInbound(configure: inbound => inbound with { Numbers = ["+15550001111"] });
        await using EndpointNode numberedCallee = await EndpointNode.StartAsync("numbered", configure: o => o with { Trunks = [numbered] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [strict.TrunkTo("strict"), numberedCallee.TrunkTo("numbered")]
        });

        SipCall unknownSource = await caller.Endpoint.PlaceCallAsync(Dial("+15550001111", "strict"));
        Assert.Equal(CallFailure.Declined, await OutcomeAsync(unknownSource));
        Assert.Equal(403, unknownSource.Termination?.StatusCode);

        SipCall unknownNumber = await caller.Endpoint.PlaceCallAsync(Dial("+15550002222", "numbered"));
        Assert.Equal(CallFailure.NotFound, await OutcomeAsync(unknownNumber));
        Assert.Equal(404, unknownNumber.Termination?.StatusCode);

        SipCall known = await caller.Endpoint.PlaceCallAsync(Dial("15550001111", "numbered"));
        await known.WaitForConnectedAsync().WithTimeout();
        await known.HangUpAsync();
        Assert.False(await strict.AnyCallAsync(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task AcceptCallsWithoutTrunk_UnmatchedCallIsAnsweredWithoutATrunk()
    {
        SipTrunk elsewhere = new() { Name = "elsewhere", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("10.0.0.0/8")] } };
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [elsewhere], AcceptCallsWithoutTrunk = true });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipCall incoming = await callee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        Assert.Null(incoming.Info.Trunk);
        await outgoing.HangUpAsync();
    }

    [Fact]
    public async Task CallerNotAllowed_Refused403()
    {
        SipTrunk filtered = LoopbackInbound(configure: inbound => inbound with { AllowedCallers = ["+15559999999"] });
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [filtered] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Declined, await OutcomeAsync(outgoing));
        Assert.Equal(403, outgoing.Termination?.StatusCode);
    }

    [Theory]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    public async Task Digest_401RoundTrip_ThenAnswered(SipTransportProtocol protocol)
    {
        SipTrunk authenticated = LoopbackInbound(configure: inbound => inbound with
        {
            Authentication = Credentials("trunk-user", "s3cret"),
            Realm = "trunk.test"
        });
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", protocol, o => o with { Trunks = [authenticated] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", protocol, o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = Credentials("trunk-user", "s3cret") })]
        });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await outgoing.WaitForConnectedAsync().WithTimeout();
        string challenge = Assert.Single(callee.Sent(text => CallKit.IsResponse(text, 401, "INVITE")).DistinctBy(text => CallKit.Header(text, "Via")));
        Assert.Contains("realm=\"trunk.test\"", CallKit.Header(challenge, "WWW-Authenticate"), StringComparison.Ordinal);
        Assert.Contains(caller.Sent(text => CallKit.IsRequest(text, "INVITE") && CallKit.Header(text, "Authorization") is not null), _ => true);
        SipCall incoming = await callee.NextSipCallAsync();
        Assert.Equal("loopback", incoming.Info.Trunk?.Name);
        await outgoing.HangUpAsync();
    }

    [Fact]
    public async Task Digest_WrongPassword_Refused403AfterTheRetry()
    {
        SipTrunk authenticated = LoopbackInbound(configure: inbound => inbound with { Authentication = Credentials("trunk-user", "s3cret") });
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [authenticated] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = Credentials("trunk-user", "wrong") })]
        });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Declined, await OutcomeAsync(outgoing));
        Assert.Equal(403, outgoing.Termination?.StatusCode);
        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task Digest_NoCredentials_CallerFailsAuthenticationFailed()
    {
        SipTrunk authenticated = LoopbackInbound(configure: inbound => inbound with { Authentication = Credentials("trunk-user", "s3cret") });
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [authenticated] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.AuthenticationFailed, await OutcomeAsync(outgoing));
        Assert.Equal(401, outgoing.Termination?.StatusCode);
    }

    [Fact]
    public async Task NoCommonCodec_Refused488WithWarning_NeverAdmitted()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            Calls = SipMediaDefaults with { Codecs = [HPD.Calls.Rtp.RtpAudioCodec.Pcmu()] }
        });
        SipTrunk alawOnly = callee.TrunkTo() with { Media = SipMediaDefaults with { Codecs = [HPD.Calls.Rtp.RtpAudioCodec.Pcma()] } };
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [alawOnly] });

        SipCall outgoing = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.NotAcceptable, await OutcomeAsync(outgoing));
        Assert.Equal(488, outgoing.Termination?.StatusCode);
        Assert.StartsWith("305 ", outgoing.Termination?.Response?.Headers.GetAll(SipHeaderNames.Warning).Single(), StringComparison.Ordinal);
        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task DecisionHook_SeesTheCallAndRejects_TimesOutOrThrows500()
    {
        SipIncomingCall? seen = null;
        int calls = 0;
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            DecisionTimeout = TimeSpan.FromMilliseconds(300),
            IncomingCall = async (incoming, token) =>
            {
                seen = incoming;
                switch (Interlocked.Increment(ref calls))
                {
                    case 1:
                        return SipCallDecision.Reject(603, "Not Today");
                    case 2:
                        await Task.Delay(Timeout.Infinite, token);
                        return SipCallDecision.Answer;
                    default:
                        throw new InvalidOperationException("hook failure");
                }
            }
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipCall declined = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Declined, await OutcomeAsync(declined));
        Assert.Equal(603, declined.Termination?.StatusCode);
        Assert.Equal("Not Today", declined.Termination?.Response?.ReasonPhrase);
        Assert.Equal("loopback", seen?.Trunk?.Name);
        Assert.True(Number("+15552220000").Matches(seen?.CalledNumber));
        Assert.Equal(SipTransportProtocol.Udp, seen?.Source.Protocol);

        SipCall timedOut = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Unreachable, await OutcomeAsync(timedOut));
        Assert.Equal(500, timedOut.Termination?.StatusCode);

        SipCall thrown = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(CallFailure.Unreachable, await OutcomeAsync(thrown));
        Assert.Equal(500, thrown.Termination?.StatusCode);
        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(0, callee.Endpoint.Trunks[0].ActiveCalls);
    }

    internal static PhoneNumber Number(string text) => PhoneNumber.TryParse(text, out PhoneNumber? number) ? number : throw new FormatException(text);
}
