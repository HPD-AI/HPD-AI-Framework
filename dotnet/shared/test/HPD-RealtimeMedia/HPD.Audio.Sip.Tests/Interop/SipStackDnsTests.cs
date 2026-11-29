#nullable enable

using System.Net;
using HPD.Media.Sip;
using Xunit.Abstractions;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// T-S6 PBX interop, RFC 3263 (design 5, 13.6): the compose's CoreDNS serves the zone <c>hpd.test</c> with NAPTR and SRV
/// records for <c>pbx.hpd.test</c> (Asterisk at priority 10, FreeSWITCH at 20). The stack resolves through it with
/// <see cref="SipDnsResolver"/>, reaches Asterisk, and fails over to FreeSWITCH while Asterisk is stopped. Shared by all
/// <c>HPD_PBX</c> values; it needs both PBXs and CoreDNS.
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipStackDnsTests(ITestOutputHelper output)
{
    [PbxFact(PbxKind.Any)]
    public Task NaptrSrv_PrefersAsterisk_FailsOverToFreeSwitchWhenStopped() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        PbxEnvironment pbx = scenario.Pbx;
        Assert.True(PbxEnvironment.Probe(pbx, new IPEndPoint(pbx.Host, pbx.AsteriskSipPort), pbx.AmiPort, "asterisk") is null, "The DNS scenario needs Asterisk running.");
        Assert.True(PbxEnvironment.Probe(pbx, new IPEndPoint(pbx.Host, pbx.FreeSwitchSipPort), pbx.EslPort, "freeswitch") is null, "The DNS scenario needs FreeSWITCH running.");

        var resolver = new SipDnsResolver(new SipDnsResolverOptions
        {
            NameServers = [new IPEndPoint(pbx.Host, pbx.DnsPort)],
            FailedTargetDemotion = TimeSpan.FromSeconds(30)
        });
        scenario.Own(resolver);

        // NAPTR (SIP+D2U first, then SIP+D2T) -> SRV -> A, in priority order.
        IReadOnlyList<SipTarget> targets = await resolver.ResolveAsync(SipUri.Parse("sip:pbx.hpd.test"), new SipResolveRequest(null, false), cancel.Token);
        scenario.Log("pbx.hpd.test -> " + string.Join(", ", targets.Select(t => $"{t.Protocol} {t.EndPoint}")));
        Assert.Equal(SipTransportProtocol.Udp, targets[0].Protocol);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, pbx.AsteriskSipPort), targets[0].EndPoint);
        Assert.Contains(targets, t => t.Protocol == SipTransportProtocol.Udp && t.EndPoint.Port == pbx.FreeSwitchSipPort);
        Assert.True(targets.ToList().FindIndex(t => t.EndPoint.Port == pbx.FreeSwitchSipPort) > 0, "FreeSWITCH (priority 20) must come after Asterisk.");

        // SRV without NAPTR (RFC 3263 section 4.1: SRV per transport).
        IReadOnlyList<SipTarget> srvOnly = await resolver.ResolveAsync(SipUri.Parse("sip:srv.hpd.test"), new SipResolveRequest([SipTransportProtocol.Udp], false), cancel.Token);
        scenario.Log("srv.hpd.test -> " + string.Join(", ", srvOnly.Select(t => $"{t.Protocol} {t.EndPoint}")));
        Assert.Equal(pbx.AsteriskSipPort, srvOnly[0].EndPoint.Port);

        // Short timers: Timer F (64*T1) is 6.4 s, so a silent target fails over quickly.
        PbxSipStack stack = await scenario.StartStackAsync("dns", options => options with
        {
            Resolver = resolver,
            Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100), T2 = TimeSpan.FromSeconds(1) }
        });
        SipResponse first = await PingAsync(stack, "sip:pbx.hpd.test", cancel.Token);
        string firstServer = Agent(first);
        scenario.Log($"OPTIONS sip:pbx.hpd.test -> {first.StatusCode} from {firstServer}");
        Assert.Contains("Asterisk", firstServer, StringComparison.Ordinal);

        await PbxControl.DockerAsync("stop", "hpd-interop-asterisk", cancel.Token);
        try
        {
            DateTime stopped = DateTime.UtcNow;
            SipResponse failover = await PingAsync(stack, "sip:pbx.hpd.test", cancel.Token);
            string failoverServer = Agent(failover);
            TimeSpan took = DateTime.UtcNow - stopped;
            scenario.Log($"Asterisk stopped: OPTIONS -> {failover.StatusCode} from {failoverServer} after {took.TotalSeconds:0.0} s; attempts: " +
                         string.Join(", ", stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "OPTIONS")).Skip(1).Select(e => $"{e.Protocol} {e.RemoteEndPoint}").Distinct()));
            Assert.Contains("FreeSWITCH", failoverServer, StringComparison.Ordinal);

            // The failed target is demoted: the next request goes to FreeSWITCH first.
            int sentBefore = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "OPTIONS") && t.Contains($":{pbx.AsteriskSipPort}", StringComparison.Ordinal)).Count();
            DateTime again = DateTime.UtcNow;
            SipResponse demoted = await PingAsync(stack, "sip:pbx.hpd.test", cancel.Token);
            scenario.Log($"next OPTIONS -> {demoted.StatusCode} from {Agent(demoted)} after {(DateTime.UtcNow - again).TotalMilliseconds:0} ms");
            Assert.Contains("FreeSWITCH", Agent(demoted), StringComparison.Ordinal);
            Assert.True(DateTime.UtcNow - again < TimeSpan.FromSeconds(3), "The demoted target was tried first again.");
        }
        finally
        {
            await PbxControl.DockerAsync("start", "hpd-interop-asterisk", CancellationToken.None);
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (PbxEnvironment.Probe(pbx, new IPEndPoint(pbx.Host, pbx.AsteriskSipPort), pbx.AmiPort, "asterisk") is not null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000, CancellationToken.None);
            }

            scenario.Log("Asterisk restarted");
        }
    });

    private static async Task<SipResponse> PingAsync(PbxSipStack stack, string uri, CancellationToken cancellationToken)
    {
        SipUri target = SipUri.Parse(uri);
        SipRequest options = stack.Stack.CreateRequest(SipMethod.Options, target, PbxUris.Address("sip:hpd@hpd.test"), new HPD.Media.Sip.SipNameAddress(target));
        return await stack.Stack.SendRequestAsync(options, cancellationToken: cancellationToken);
    }

    private static string Agent(SipResponse response) =>
        response.Headers.Get("Server") ?? response.Headers.Get("User-Agent") ?? "(no Server header)";
}
