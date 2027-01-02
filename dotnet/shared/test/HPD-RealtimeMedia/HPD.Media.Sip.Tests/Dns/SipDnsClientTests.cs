using System.Net;
using System.Net.Sockets;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>
/// The stub DNS client over UDP and TCP against the fake server: retries, failover, truncation, spoofing, EDNS.
/// </summary>
public sealed class SipDnsClientTests
{
    // The default timeout is long so a slow test host never causes a retransmission that a test counting queries would see;
    // timeout tests pass their own short value.
    private static SipDnsClient Client(IReadOnlyList<IPEndPoint> servers, int timeoutMs = 5000, int attempts = 2)
        => new(new SipNameServers(servers, TimeProvider.System), TimeSpan.FromMilliseconds(timeoutMs), attempts, TimeProvider.System);

    private static FakeSrv[] ManySrv(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new FakeSrv("_sip._udp.big.example.com", 300, 10, (ushort)i, 5060, $"a-rather-long-host-name-for-padding-{i:D3}.big.example.com"))];

    [Fact]
    public async Task Query_CarriesEdnsWith1232Payload()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        FakeDnsQuery query = Assert.Single(server.Queries);
        Assert.True(query.HasOpt);
        Assert.Equal(1232, query.OptPayloadSize);
        Assert.False(query.Tcp);
        Assert.Equal(server.EndPoint, result.Server);
        var address = Assert.IsType<SipDnsAddressRecord>(Assert.Single(result.Response!.Answers));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), address.Address);
    }

    [Fact]
    public async Task TruncatedResponse_IsRetriedOverTcp()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(ManySrv(40));

        SipDnsClient client = Client([server.EndPoint]);
        SipDnsQueryResult result = await client.QueryAsync("_sip._udp.big.example.com", SipDnsRecordType.Srv, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(40, result.Response!.Answers.Count);
        Assert.False(result.Response.Truncated);
        Assert.Equal(new[] { false, true }, server.Queries.Select(q => q.Tcp));
        Assert.Equal(1, client.TruncatedResponses);
    }

    [Fact]
    public async Task LargeSrvSet_ResolvesThroughTcpFallback()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(ManySrv(30));
        for (int i = 0; i < 30; i++)
        {
            server.Add(new FakeAddress($"a-rather-long-host-name-for-padding-{i:D3}.big.example.com", 300, IPAddress.Parse($"192.0.2.{i + 1}")));
        }

        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:big.example.com;transport=udp");

        Assert.Equal(30, targets.Count);
        Assert.Contains(server.Queries, q => q.Tcp && q.Type == FakeDnsType.Srv);
    }

    [Fact]
    public async Task SilentServer_TimesOutAndTheSecondServerAnswers()
    {
        await using FakeDnsServer silent = FakeDnsServer.Start();
        await using FakeDnsServer good = FakeDnsServer.Start();
        silent.Behavior = _ => new FakeDnsAction(Drop: true);
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsClient client = Client([silent.EndPoint, good.EndPoint], timeoutMs: 150);
        SipDnsQueryResult result = await client.QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(good.EndPoint, result.Server);
        Assert.Single(silent.Queries);
        Assert.Equal(1, client.Timeouts);
    }

    [Fact]
    public async Task AllServersSilent_RetriesRoundRobinThenTimesOut()
    {
        await using FakeDnsServer first = FakeDnsServer.Start();
        await using FakeDnsServer second = FakeDnsServer.Start();
        first.Behavior = _ => new FakeDnsAction(Drop: true);
        second.Behavior = _ => new FakeDnsAction(Drop: true);

        SipDnsQueryResult result = await Client([first.EndPoint, second.EndPoint], timeoutMs: 100, attempts: 3).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Timeout, result.Status);
        Assert.Equal(3, first.Queries.Count);
        Assert.Equal(3, second.Queries.Count);

        // A new identifier per attempt (RFC 5452 section 9.2).
        Assert.True(first.Queries.Select(q => q.Id).Concat(second.Queries.Select(q => q.Id)).Distinct().Count() >= 5);
    }

    [Fact]
    public async Task ServerFailure_MovesToTheNextServer()
    {
        await using FakeDnsServer failing = FakeDnsServer.Start();
        await using FakeDnsServer good = FakeDnsServer.Start();
        failing.Behavior = q => new FakeDnsAction(FakeDnsWire.Response(q, rcode: 2));
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([failing.EndPoint, good.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(good.EndPoint, result.Server);
    }

    [Fact]
    public async Task OnlyFailingServers_ReportServerFailure_RetryingServfailButNotRefused()
    {
        await using FakeDnsServer servfail = FakeDnsServer.Start();
        await using FakeDnsServer refused = FakeDnsServer.Start();
        servfail.Behavior = q => new FakeDnsAction(FakeDnsWire.Response(q, rcode: 2));
        refused.Behavior = q => new FakeDnsAction(FakeDnsWire.Response(q, rcode: 5));

        SipDnsQueryResult result = await Client([servfail.EndPoint, refused.EndPoint], attempts: 2).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.ServerFailure, result.Status);
        Assert.Equal(2, servfail.Queries.Count);
        Assert.Single(refused.Queries);
    }

    [Fact]
    public async Task NameError_IsAnAnswer()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync("missing.example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(SipDnsResponseCode.NameError, result.Response!.ResponseCode);
        Assert.IsType<SipDnsSoaRecord>(Assert.Single(result.Response.Authorities));
    }

    [Fact]
    public async Task WrongTransactionId_IsIgnoredAndTheRealAnswerAccepted()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = q => new FakeDnsAction(
            Reply: FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1"))]),
            SendFirst: [FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("198.51.100.66"))], id: (ushort)(q.Id ^ 0x5A5A))]);

        SipDnsClient client = Client([server.EndPoint]);
        SipDnsQueryResult result = await client.QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        var address = Assert.IsType<SipDnsAddressRecord>(Assert.Single(result.Response!.Answers));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), address.Address);
        Assert.Equal(1, client.ResponsesIgnored);
    }

    [Theory]
    [InlineData("other.example.com", FakeDnsType.A)]
    [InlineData("example.com", FakeDnsType.Aaaa)]
    public async Task MismatchedQuestion_IsIgnored(string questionName, ushort questionType)
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = q => new FakeDnsAction(
            Reply: FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1"))]),
            SendFirst: [FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("198.51.100.66"))], questionName: questionName, questionType: questionType)]);

        SipDnsClient client = Client([server.EndPoint]);
        SipDnsQueryResult result = await client.QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.IsType<SipDnsAddressRecord>(Assert.Single(result.Response!.Answers)).Address);
        Assert.Equal(1, client.ResponsesIgnored);
    }

    [Fact]
    public async Task QuestionCase_IsIgnoredWhenMatching()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = q => new FakeDnsAction(FakeDnsWire.Response(q, answers: [new FakeAddress("EXAMPLE.com", 300, IPAddress.Parse("192.0.2.1"))], questionName: "ExAmPlE.CoM"));

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
    }

    [Fact]
    public async Task ResponseFromAnotherPort_IsIgnored()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = q => new FakeDnsAction(FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("198.51.100.66"))]), FromOtherPort: true);

        SipDnsClient client = Client([server.EndPoint], timeoutMs: 150, attempts: 1);
        SipDnsQueryResult result = await client.QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Timeout, result.Status);
        Assert.Equal(1, client.ResponsesIgnored);
    }

    [Fact]
    public async Task PointerLoopInAnswer_IsRejected_AndTheNextServerAnswers()
    {
        await using FakeDnsServer bad = FakeDnsServer.Start();
        await using FakeDnsServer good = FakeDnsServer.Start();
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        bad.Behavior = q =>
        {
            byte[] reply = FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("198.51.100.1"))], compress: false);

            // Replace the answer's owner name with a pointer to itself.
            int answerOffset = 12 + FakeDnsWire.EncodeName(q.Name).Length + 4;
            byte[] looped = [.. reply[..answerOffset], (byte)(0xC0 | (answerOffset >> 8)), (byte)answerOffset, .. reply[(answerOffset + FakeDnsWire.EncodeName("example.com").Length)..]];
            return new FakeDnsAction(looped);
        };

        // The time of the first server is over once its answer was rejected, and not before: a slow host changes nothing.
        var time = new ConcurrentManualTime();
        var timeout = TimeSpan.FromSeconds(1);
        var client = new SipDnsClient(new SipNameServers([bad.EndPoint, good.EndPoint], time), timeout, attemptsPerServer: 1, time);
        Task<SipDnsQueryResult> query = client.QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);
        while (client.ResponsesIgnored == 0)
        {
            Assert.False(query.IsCompleted);
            await Task.Delay(1);
        }

        time.Advance(timeout);
        SipDnsQueryResult result = await query;

        Assert.Equal(good.EndPoint, result.Server);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Assert.IsType<SipDnsAddressRecord>(Assert.Single(result.Response!.Answers)).Address);
        Assert.Equal((1, 1), (client.ResponsesIgnored, client.Timeouts));
    }

    [Fact]
    public async Task ServerRejectingEdns_IsRetriedWithoutOpt()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.RejectEdns = true;
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(new[] { true, false }, server.Queries.Select(q => q.HasOpt));
        Assert.Null(result.Response!.Opt);
    }

    [Fact]
    public async Task ResponseOpt_IsDecoded()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.NotNull(result.Response!.Opt);
        Assert.Equal(1232, result.Response.Opt!.UdpPayloadSize);
    }

    [Fact]
    public async Task UnreachableServer_IsSkipped()
    {
        // A closed loopback port: ICMP unreachable or silence, depending on the platform.
        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedEndPoint = (IPEndPoint)closed.LocalEndPoint!;
        closed.Close();

        await using FakeDnsServer good = FakeDnsServer.Start();
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([closedEndPoint, good.EndPoint], timeoutMs: 150).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(good.EndPoint, result.Server);
    }

    [Fact]
    public async Task TcpServerClosingConnection_CountsAsFailure()
    {
        await using FakeDnsServer truncating = FakeDnsServer.Start();
        await using FakeDnsServer good = FakeDnsServer.Start();
        truncating.Behavior = q => q.Tcp ? new FakeDnsAction(Reply: [1, 2, 3]) : new FakeDnsAction(FakeDnsWire.Response(q, truncated: true));
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));

        SipDnsQueryResult result = await Client([truncating.EndPoint, good.EndPoint]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.Answered, result.Status);
        Assert.Equal(good.EndPoint, result.Server);
    }

    [Fact]
    public async Task NoServers_ReportsNoNameServers()
    {
        SipDnsQueryResult result = await Client([]).QueryAsync("example.com", SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.NoNameServers, result.Status);
    }

    [Theory]
    [InlineData("a..b")]
    [InlineData("this-label-is-way-too-long-for-dns-because-it-has-more-than-sixty-three-octets.example.com")]
    public async Task InvalidNames_AreRejectedWithoutQuerying(string name)
    {
        await using FakeDnsServer server = FakeDnsServer.Start();

        SipDnsQueryResult result = await Client([server.EndPoint]).QueryAsync(name, SipDnsRecordType.A, CancellationToken.None);

        Assert.Equal(SipDnsQueryStatus.InvalidName, result.Status);
        Assert.Empty(server.Queries);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = _ => new FakeDnsAction(Drop: true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client([server.EndPoint], timeoutMs: 5000).QueryAsync("example.com", SipDnsRecordType.A, cancel.Token));
    }
}
