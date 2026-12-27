#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// The stack facade over real UDP and TCP sockets and over the loop network: start, stop, dispose without leaks,
/// out-of-dialog MESSAGE and OPTIONS between two stacks, inbound authentication, registration with a registrar on real
/// sockets (including TCP connection loss), route preloading, stray 2xx handling, and the INVITE entry points.
/// </summary>
public sealed class SipStackTests
{
    private static readonly SipTimerOptions FastTimers = new() { T1 = TimeSpan.FromMilliseconds(20), T2 = TimeSpan.FromMilliseconds(80), T4 = TimeSpan.FromMilliseconds(100) };

    private static ValueTask<SipStack> StartLoopback(Func<SipStackOptions, SipStackOptions>? configure = null)
    {
        var options = new SipStackOptions
        {
            Listeners =
            [
                new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) },
                new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }
            ],
            Resolver = new LoopResolver(),
            Timers = FastTimers,
            UserAgent = "HPD-Test"
        };
        return SipStack.StartAsync(configure?.Invoke(options) ?? options);
    }

    private static SipUri UriOf(SipStack stack, SipTransportProtocol protocol, string? user = "b")
    {
        SipListener listener = stack.Listeners.First(l => l.Protocol == protocol);
        string transport = protocol == SipTransportProtocol.Tcp ? ";transport=tcp" : "";
        string userPart = user is null ? "" : user + "@";
        return SipUri.Parse($"sip:{userPart}127.0.0.1:{listener.BoundEndPoint.Port}{transport}");
    }

    [Fact]
    public async Task StartsDisposesTwiceAndReleasesThePorts()
    {
        SipStack stack = await StartLoopback();
        Assert.Equal(2, stack.Listeners.Count);
        Assert.All(stack.Listeners, l => Assert.NotEqual(0, l.BoundEndPoint.Port));
        int udpPort = stack.Listeners.First(l => l.Protocol == SipTransportProtocol.Udp).BoundEndPoint.Port;
        int tcpPort = stack.Listeners.First(l => l.Protocol == SipTransportProtocol.Tcp).BoundEndPoint.Port;

        await stack.DisposeAsync();
        await stack.DisposeAsync();

        using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            udp.Bind(new IPEndPoint(IPAddress.Loopback, udpPort));
        }

        using (var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            tcp.Bind(new IPEndPoint(IPAddress.Loopback, tcpPort));
        }

        SipRequest request = stack.CreateRequest(SipMethod.Options, SipUri.Parse("sip:127.0.0.1:9"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:b@example.com>"));
        Assert.Throws<ObjectDisposedException>(() => stack.SendRequest(request));
        Assert.Throws<ObjectDisposedException>(() => stack.CreateOptionsPinger(new SipOptionsPingerOptions { Target = SipUri.Parse("sip:127.0.0.1:9") }));
    }

    [Fact]
    public async Task BindFailureLeavesNothingBound()
    {
        using var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        blocker.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        blocker.Listen();
        int taken = ((IPEndPoint)blocker.LocalEndPoint!).Port;
        await Assert.ThrowsAnyAsync<SocketException>(() => StartLoopback(o => o with
        {
            Listeners =
            [
                new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) },
                new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, taken) }
            ]
        }).AsTask());
    }

    [Theory]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    public async Task MessageAndOptionsBetweenTwoStacksWithoutLeaks(SipTransportProtocol protocol)
    {
        SipStack a = await StartLoopback();
        SipStack b = await StartLoopback();
        try
        {
            var received = new TaskCompletionSource<SipIncomingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MapRequest(SipMethod.Message, async (request, token) =>
            {
                await request.RespondAsync(200, cancellationToken: token);
                received.TrySetResult(request);
            });

            SipUri target = UriOf(b, protocol);
            SipRequest message = a.CreateRequest(SipMethod.Message, target, SipNameAddress.Parse("<sip:a@example.com>"), new SipNameAddress(target));
            message.SetBody(new SipBody("text/plain", Encoding.UTF8.GetBytes("hello over " + protocol)));
            SipResponse answer = await a.SendRequestAsync(message).WithTimeout();
            Assert.Equal(200, answer.StatusCode);
            SipIncomingRequest arrived = await received.Task.WithTimeout();
            Assert.Equal("hello over " + protocol, arrived.Request.GetBody()!.GetText());
            Assert.Equal(protocol, arrived.Source.Protocol);
            Assert.Null(message.Headers.Get("Contact"));   // MESSAGE carries no Contact

            SipRequest options = a.CreateRequest(SipMethod.Options, target, SipNameAddress.Parse("<sip:a@example.com>"), new SipNameAddress(target));
            Assert.NotNull(options.Headers.Get("Contact"));
            SipResponse capabilities = await a.SendRequestAsync(options).WithTimeout();
            Assert.Equal(200, capabilities.StatusCode);
            Assert.Contains("MESSAGE", string.Join(", ", capabilities.Headers.GetAll("Allow")), StringComparison.Ordinal);
            Assert.Equal("HPD-Test", capabilities.Headers.Get("Server"));

            // Every transaction ends with its timers (J, K with the fast T1/T4): nothing leaks.
            await UaWait.UntilAsync(() => a.Transactions.TablesEmpty && b.Transactions.TablesEmpty, 15_000);
            Assert.Equal(0, a.Dialogs.DialogCount);
            // Retransmissions count too (T1 is 20 ms here), so at least one of each.
            Assert.True(a.Statistics.GetRequestsSent(SipMethod.Message) >= 1);
            Assert.True(a.Statistics.GetRequestsSent(SipMethod.Options) >= 1);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task ObservableSendSeesProvisionalsThenTheFinal()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { Timers = FastTimers });
        int answered = 0;
        PeerMessage? subscribeReceived = null;
        harness.Peer.Reply = m =>
        {
            if (m.Method != "SUBSCRIBE" || Interlocked.Exchange(ref answered, 1) != 0)
            {
                return [];
            }

            // Only the provisional goes back now. The statistics count a datagram when it arrives, before the transaction hands it
            // to the reader, so they cannot say when the provisional was delivered; the final is sent once the reader has it.
            Volatile.Write(ref subscribeReceived, m);
            return [LoopPeer.Respond(m.Request, 180, "p")];
        };
        SipRequest subscribe = harness.Stack.CreateRequest(SipMethod.Subscribe, SipUri.Parse("sip:bob@192.0.2.10"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:bob@example.com>"));
        subscribe.Headers.Add("Event", "presence");
        SipOutgoingRequest outgoing = harness.Stack.SendRequest(subscribe);
        var statuses = new List<int>();
        await foreach (SipResponse response in outgoing.ReadResponsesAsync())
        {
            statuses.Add(response.StatusCode);
            if (response.StatusCode == 180)
            {
                PeerMessage received = Volatile.Read(ref subscribeReceived)!;
                harness.Peer.Send(received.Source, LoopPeer.Respond(received.Request, 202, "p"));
            }
        }

        Assert.Equal([180, 202], statuses);
        Assert.Equal(202, (await outgoing.FinalResponse.WithTimeout()).StatusCode);
        Assert.Equal(SipClientTransactionFailure.None, outgoing.Failure);
        Assert.NotNull(outgoing.Transport);
    }

    [Fact]
    public async Task InboundAuthenticationChallengesAndVerifies()
    {
        var digest = new SipDigestServer(new SipDigestServerOptions { Realm = "hpd.test", Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray() });
        SipStack a = await StartLoopback();
        SipStack b = await StartLoopback(o => o with
        {
            InboundAuthentication = new SipInboundAuthenticationOptions
            {
                Server = digest,
                Lookup = (user, realm, _) => ValueTask.FromResult<SipDigestSecret?>(user == "alice" ? new SipDigestSecret { Password = "s3cret" } : null),
                Methods = [SipMethod.Message]
            }
        });
        try
        {
            string? user = null;
            b.MapRequest(SipMethod.Message, async (request, token) =>
            {
                user = request.AuthenticatedUserName;
                await request.RespondAsync(200, cancellationToken: token);
            });
            SipUri target = UriOf(b, SipTransportProtocol.Udp);

            SipRequest anonymous = a.CreateRequest(SipMethod.Message, target, SipNameAddress.Parse("<sip:alice@example.com>"), new SipNameAddress(target));
            SipResponse challenge = await a.SendRequestAsync(anonymous).WithTimeout();
            Assert.Equal(401, challenge.StatusCode);
            Assert.Contains("realm=\"hpd.test\"", challenge.Headers.Get("WWW-Authenticate"), StringComparison.Ordinal);

            SipRequest authenticated = a.CreateRequest(SipMethod.Message, target, SipNameAddress.Parse("<sip:alice@example.com>"), new SipNameAddress(target));
            SipResponse ok = await a.SendRequestAsync(authenticated, new SipSendOptions { Credentials = new SipCredentials { UserName = "alice", Password = "s3cret" } }).WithTimeout();
            Assert.Equal(200, ok.StatusCode);
            Assert.Equal("alice", user);
            Assert.Equal(1, b.Statistics.GetAuthenticationVerifications(SipDigestVerificationStatus.Valid));
            Assert.True(b.Statistics.GetAuthenticationVerifications(SipDigestVerificationStatus.Missing) >= 2);

            SipRequest wrong = a.CreateRequest(SipMethod.Message, target, SipNameAddress.Parse("<sip:alice@example.com>"), new SipNameAddress(target));
            await Assert.ThrowsAsync<SipAuthenticationFailedException>(() =>
                a.SendRequestAsync(wrong, new SipSendOptions { Credentials = new SipCredentials { UserName = "alice", Password = "nope" } }).AsTask()).WithTimeout();
            Assert.True(b.Statistics.GetAuthenticationVerifications(SipDigestVerificationStatus.WrongResponse) >= 1);

            // OPTIONS is not in the authenticated methods.
            SipRequest options = a.CreateRequest(SipMethod.Options, target, SipNameAddress.Parse("<sip:alice@example.com>"), new SipNameAddress(target));
            Assert.Equal(200, (await a.SendRequestAsync(options).WithTimeout()).StatusCode);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    public async Task RegistersWithARegistrarOverRealSockets(SipTransportProtocol protocol)
    {
        SipStack client = await StartLoopback();
        SipStack registrar = await StartLoopback();
        try
        {
            var bindings = new List<(SipUri Contact, string? ConnectionId)>();
            registrar.MapRequest(SipMethod.Register, async (request, token) =>
            {
                SipResponse response = request.CreateResponse(200);
                foreach (SipContact contact in request.Request.Contact)
                {
                    if (contact.Expires != 0)
                    {
                        response.Headers.Add("Contact", contact.Address!.ToString());
                        lock (bindings)
                        {
                            bindings.Add((contact.Address.Uri, request.Source.ConnectionId));
                        }
                    }
                }

                await request.SendResponseAsync(response, token);
            });

            SipRegistration registration = client.CreateRegistration(new SipRegistrationOptions
            {
                Registrar = UriOf(registrar, protocol, user: null),
                AddressOfRecord = SipNameAddress.Parse("<sip:alice@example.com>"),
                Expires = TimeSpan.FromSeconds(300)
            });
            await registration.StartAsync().WithTimeout();
            Assert.Equal(SipRegistrationState.Registered, registration.State);
            Assert.Equal("127.0.0.1", registration.Contact!.Host);
            Assert.Equal(client.Listeners.First(l => l.Protocol == protocol).BoundEndPoint.Port, registration.Contact.Port);
            if (protocol == SipTransportProtocol.Tcp)
            {
                Assert.Equal("tcp", registration.Contact.Transport);

                // A registration-pinned connection gets CRLF keep-alives in Auto mode (decision 12).
                SipKeepAlive flow = Assert.IsAssignableFrom<SipKeepAlive>(registration.KeepAliveFlow);
                Assert.Equal(SipKeepAliveKind.Crlf, flow.Options.Kind);
                Assert.Equal(SipTransportProtocol.Tcp, flow.Options.Protocol);
            }
            else
            {
                Assert.Null(registration.KeepAliveFlow);
            }

            await registration.DisposeAsync();
            Assert.Equal(SipRegistrationState.Unregistered, registration.State);
        }
        finally
        {
            await client.DisposeAsync();
            await registrar.DisposeAsync();
        }
    }

    [Fact]
    public async Task LostTcpConnectionReRegistersAtOnceOnANewConnection()
    {
        SipStack client = await StartLoopback();
        SipStack registrar = await StartLoopback();
        try
        {
            var connections = new List<string>();
            registrar.MapRequest(SipMethod.Register, async (request, token) =>
            {
                lock (connections)
                {
                    connections.Add(request.Source.ConnectionId!);
                }

                SipResponse response = request.CreateResponse(200);
                foreach (SipContact contact in request.Request.Contact)
                {
                    response.Headers.Add("Contact", contact.Address!.ToString());
                }

                await request.SendResponseAsync(response, token);
            });
            SipRegistration registration = client.CreateRegistration(new SipRegistrationOptions
            {
                Registrar = UriOf(registrar, SipTransportProtocol.Tcp, user: null),
                AddressOfRecord = SipNameAddress.Parse("<sip:alice@example.com>"),
                Expires = TimeSpan.FromSeconds(3600)
            });
            await registration.StartAsync().WithTimeout();
            string first;
            lock (connections)
            {
                first = connections[0];
            }

            Assert.True(registrar.Transport.TryGetConnection(first, out SipStreamConnection? connection));
            await connection.CloseAsync(drain: false);

            await UaWait.UntilAsync(() =>
            {
                lock (connections)
                {
                    return connections.Count >= 2;
                }
            });
            await UaWait.UntilAsync(() => registration.State == SipRegistrationState.Registered && registration.KeepAliveFlow is not null);
            lock (connections)
            {
                Assert.NotEqual(first, connections[1]);
            }
        }
        finally
        {
            await client.DisposeAsync();
            await registrar.DisposeAsync();
        }
    }

    [Fact]
    public async Task AConnectionClosedRightAfterTheOkIsReplacedAtOnce()
    {
        SipStack client = await StartLoopback();
        SipStack registrar = await StartLoopback();
        try
        {
            int registers = 0;
            registrar.MapRequest(SipMethod.Register, async (request, token) =>
            {
                SipResponse response = request.CreateResponse(200);
                foreach (SipContact contact in request.Request.Contact)
                {
                    response.Headers.Add("Contact", contact.Address!.ToString());
                }

                bool first = Interlocked.Increment(ref registers) == 1;
                await request.SendResponseAsync(response, token);
                if (first && registrar.Transport.TryGetConnection(request.Source.ConnectionId!, out SipStreamConnection? connection))
                {
                    _ = connection.CloseAsync(drain: true);
                }
            });
            SipRegistration registration = client.CreateRegistration(new SipRegistrationOptions
            {
                Registrar = UriOf(registrar, SipTransportProtocol.Tcp, user: null),
                AddressOfRecord = SipNameAddress.Parse("<sip:alice@example.com>"),
                Expires = TimeSpan.FromSeconds(3600)
            });
            await registration.StartAsync().WithTimeout();

            // Not at the refresh, most of an hour later.
            await UaWait.UntilAsync(() => Volatile.Read(ref registers) >= 2);
            await UaWait.UntilAsync(() => registration.State == SipRegistrationState.Registered && registration.KeepAliveFlow is { IsFailed: false });
        }
        finally
        {
            await client.DisposeAsync();
            await registrar.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposingTheStackUnregistersItsRegistrations()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? [LoopPeer.Respond(m.Request, 200, "r", m.Request.Contact.Where(c => c.Expires != 0).Select(c => "Contact: " + c.Address).ToArray())]
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = SipUri.Parse("sip:192.0.2.10"),
            AddressOfRecord = SipNameAddress.Parse("<sip:alice@example.com>")
        });
        await registration.StartAsync().WithTimeout();
        await harness.Stack.DisposeAsync();
        SipRequest last = harness.Peer.Requests("REGISTER").Last().Request;
        Assert.Equal("0", last.Headers.Get("Expires"));
        Assert.Equal(0u, Assert.Single(last.Contact).Expires);
    }

    [Fact]
    public async Task OutboundProxyIsPreloadedOnOutOfDialogRequests()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { OutboundProxy = SipUri.Parse("sip:192.0.2.10;lr") });
        harness.Peer.Reply = m => m.Method == "MESSAGE" ? [LoopPeer.Respond(m.Request, 200, "p")] : [];
        SipRequest message = harness.Stack.CreateRequest(SipMethod.Message, SipUri.Parse("sip:bob@far.example.com"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:bob@far.example.com>"));
        Assert.Equal(200, (await harness.Stack.SendRequestAsync(message).WithTimeout()).StatusCode);
        SipRequest sent = harness.Peer.Requests("MESSAGE").Single().Request;
        Assert.Equal("sip:bob@far.example.com", sent.RequestUri.ToString());
        Assert.Equal("sip:192.0.2.10;lr", Assert.Single(sent.Route).Uri.ToString());
    }

    [Fact]
    public async Task StrictOutboundProxyBecomesTheRequestUri()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { OutboundProxy = SipUri.Parse("sip:192.0.2.10") });
        harness.Peer.Reply = m => m.Method == "MESSAGE" ? [LoopPeer.Respond(m.Request, 200, "p")] : [];
        SipRequest message = harness.Stack.CreateRequest(SipMethod.Message, SipUri.Parse("sip:bob@far.example.com"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:bob@far.example.com>"));
        Assert.Equal(200, (await harness.Stack.SendRequestAsync(message).WithTimeout()).StatusCode);
        SipRequest sent = harness.Peer.Requests("MESSAGE").Single().Request;
        Assert.Equal("sip:192.0.2.10", sent.RequestUri.ToString());
        Assert.Equal("sip:bob@far.example.com", sent.Route.Last().Uri.ToString());
    }

    [Fact]
    public async Task Stray2xxToInviteIsAcknowledgedAndEndedOnce()
    {
        await using StackHarness harness = StackHarness.Create();
        string branch = "z9hG4bK" + new string('a', 26);
        string ok =
            "SIP/2.0 200 OK\n" +
            $"Via: SIP/2.0/UDP 192.0.2.1:5060;branch={branch};rport=5060\n" +
            "From: <sip:alice@example.com>;tag=gone\n" +
            "To: <sip:bob@example.com>;tag=fork2\n" +
            "Call-ID: stray-1\n" +
            "CSeq: 7 INVITE\n" +
            "Contact: <sip:bob@192.0.2.10:5060>\n" +
            "Record-Route: <sip:192.0.2.10;lr>\n" +
            "Content-Length: 0\n\n";
        harness.SendToStack(ok);
        PeerMessage ack = await harness.Peer.WaitForAsync(m => m.Method == "ACK");
        PeerMessage bye = await harness.Peer.WaitForAsync(m => m.Method == "BYE");
        Assert.Equal(7u, ack.Request.CSeq.Number);
        Assert.Equal(8u, bye.Request.CSeq.Number);
        Assert.Equal("fork2", bye.Request.To.Tag);
        Assert.Equal("gone", bye.Request.From.Tag);
        Assert.Equal("sip:bob@192.0.2.10:5060", bye.Request.RequestUri.ToString());
        Assert.Equal("sip:192.0.2.10;lr", Assert.Single(bye.Request.Route).Uri.ToString());

        harness.SendToStack(ok);
        await harness.Peer.WaitForCountAsync(m => m.Method == "ACK", 2);
        await Task.Delay(100);
        Assert.Single(harness.Peer.Requests("BYE"));
        Assert.Equal(2, harness.Stack.Statistics.StrayResponsesAcknowledged);
    }

    [Fact]
    public async Task Stray2xxWithAForeignBranchIsDropped()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(
            "SIP/2.0 200 OK\nVia: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKforged\nFrom: <sip:a@x>;tag=1\nTo: <sip:b@x>;tag=2\n" +
            "Call-ID: forged\nCSeq: 1 INVITE\nContact: <sip:victim@198.51.100.50>\nContent-Length: 0\n\n");
        await UaWait.UntilAsync(() => harness.Stack.Statistics.UnmatchedResponses == 1);
        Assert.Empty(harness.Peer.Received);
    }

    [Fact]
    public async Task ReplacesLookupFollowsPjsipCodes()
    {
        await using StackHarness harness = StackHarness.Create();
        SipRequest none = SipMessageParser.Parse(StackHarness.Crlf(StackHarness.Request("INVITE")), SipParseMode.Datagram).Message as SipRequest ?? throw new InvalidOperationException();
        Assert.False(harness.Stack.TryFindDialogForReplaces(none, out _, out int status));
        Assert.Equal(0, status);

        SipRequest two = (SipRequest)SipMessageParser.Parse(StackHarness.Crlf(StackHarness.Request("INVITE", extraHeaders: "Replaces: a@b;to-tag=1;from-tag=2\nReplaces: c@d;to-tag=3;from-tag=4")), SipParseMode.Datagram).Message!;
        Assert.False(harness.Stack.TryFindDialogForReplaces(two, out _, out status));
        Assert.Equal(400, status);

        SipRequest unknown = (SipRequest)SipMessageParser.Parse(StackHarness.Crlf(StackHarness.Request("INVITE", extraHeaders: "Replaces: nosuch@b;to-tag=1;from-tag=2")), SipParseMode.Datagram).Message!;
        Assert.False(harness.Stack.TryFindDialogForReplaces(unknown, out _, out status));
        Assert.Equal(481, status);
        Assert.Null(harness.Stack.FindDialogForReplaces(new SipReplaces("nosuch@b", "1", "2")));
    }

    [Fact]
    public async Task IncomingInviteReachesTheHandlerAndCanBeRejected()
    {
        await using StackHarness harness = StackHarness.Create();
        var seen = new TaskCompletionSource<SipIncomingInvite>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Stack.IncomingInvite = async (invite, token) =>
        {
            seen.TrySetResult(invite);
            await invite.RejectAsync(486);
        };
        harness.SendToStack(StackHarness.Request("INVITE", callId: "inv-486"));
        SipIncomingInvite incoming = await seen.Task.WithTimeout();
        Assert.Equal("inv-486", incoming.Request.CallId);
        Assert.Equal(StackHarness.PeerEndPoint, incoming.Source.RemoteEndPoint);
        PeerMessage answer = await harness.Peer.WaitForAsync(m => m.Status >= 200);
        Assert.Equal(486, answer.Status);
        await harness.Peer.WaitForAsync(m => m.Status == 100);
    }

    [Fact]
    public async Task ThrowingInviteHandlerGets500()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Stack.IncomingInvite = (_, _) => throw new InvalidOperationException("app bug");
        harness.SendToStack(StackHarness.Request("INVITE", callId: "inv-500"));
        Assert.Equal(500, (await harness.Peer.WaitForAsync(m => m.Status >= 200)).Status);
    }

    [Fact]
    public async Task SessionTimerRequirementsAreCheckedBeforeTheHandler()
    {
        await using (StackHarness off = StackHarness.Create(o => o with { SessionTimers = new SipSessionTimerOptions { Mode = SipSessionTimerMode.Off } }))
        {
            off.Stack.IncomingInvite = (invite, _) => invite.RejectAsync(603);
            off.SendToStack(StackHarness.Request("INVITE", callId: "inv-420", extraHeaders: "Require: timer\nSession-Expires: 1800"));
            PeerMessage answer = await off.Peer.WaitForAsync(m => m.Status >= 200);
            Assert.Equal(420, answer.Status);
            Assert.Equal("timer", answer.Response.Headers.Get("Unsupported"));
        }

        await using StackHarness on = StackHarness.Create();
        on.Stack.IncomingInvite = (invite, _) => invite.RejectAsync(603);
        on.SendToStack(StackHarness.Request("INVITE", callId: "inv-422", extraHeaders: "Supported: timer\nSession-Expires: 30"));
        PeerMessage tooSmall = await on.Peer.WaitForAsync(m => m.Status >= 200);
        Assert.Equal(422, tooSmall.Status);
        Assert.NotNull(tooSmall.Response.Headers.Get("Min-SE"));
    }

    [Fact]
    public async Task InviteSessionBetweenTwoStacksConnectsAndEnds()
    {
        var network = new SipLoopNetwork(TimeProvider.System);
        var resolver = new LoopResolver();
        var aEndPoint = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5060);
        var bEndPoint = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 5060);
        SipStack a = SipStack.Start(new SipStackOptions { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = aEndPoint }] }, network.CreateTransport(aEndPoint), resolver);
        SipStack b = SipStack.Start(new SipStackOptions { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = bEndPoint }] }, network.CreateTransport(bEndPoint), resolver);
        try
        {
            var answered = new TaskCompletionSource<SipInviteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.IncomingInvite = (invite, token) =>
            {
                SipInviteSession session = invite.Accept(new EchoDescriptions());
                answered.TrySetResult(session);
                _ = session.AcceptAsync().AsTask();
                return ValueTask.CompletedTask;
            };

            SipInviteSession caller = a.CreateInvite(
                new SipInviteOptions { Target = SipUri.Parse("sip:bob@192.0.2.2"), From = SipNameAddress.Parse("<sip:alice@example.com>") },
                new EchoDescriptions());
            SipInviteOutcome outcome = await caller.InviteAsync().WithTimeout();
            Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
            SipInviteSession callee = await answered.Task.WithTimeout();
            Assert.Equal("192.0.2.1", caller.LocalContact.Uri.Host);
            Assert.Equal("192.0.2.2", callee.LocalContact.Uri.Host);
            Assert.Equal(1, a.Statistics.SessionsActive);
            Assert.Equal(1, a.Statistics.SessionsCreated);
            await UaWait.UntilAsync(() => callee.State == SipInviteSessionState.Confirmed);

            await caller.EndAsync().WithTimeout();
            await UaWait.UntilAsync(() => callee.State == SipInviteSessionState.Terminated);
            Assert.Equal(0, a.Statistics.SessionsActive);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposingTheStackEndsLiveSessions()
    {
        var network = new SipLoopNetwork(TimeProvider.System);
        var resolver = new LoopResolver();
        var aEndPoint = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5060);
        var bEndPoint = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 5060);
        SipStack a = SipStack.Start(new SipStackOptions { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = aEndPoint }] }, network.CreateTransport(aEndPoint), resolver);
        SipStack b = SipStack.Start(new SipStackOptions { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = bEndPoint }] }, network.CreateTransport(bEndPoint), resolver);
        try
        {
            var answered = new TaskCompletionSource<SipInviteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.IncomingInvite = (invite, token) =>
            {
                SipInviteSession session = invite.Accept(new EchoDescriptions());
                answered.TrySetResult(session);
                _ = session.AcceptAsync().AsTask();
                return ValueTask.CompletedTask;
            };
            SipInviteSession caller = a.CreateInvite(
                new SipInviteOptions { Target = SipUri.Parse("sip:bob@192.0.2.2"), From = SipNameAddress.Parse("<sip:alice@example.com>") },
                new EchoDescriptions());
            Assert.Equal(SipInviteOutcomeKind.Connected, (await caller.InviteAsync().WithTimeout()).Kind);
            SipInviteSession callee = await answered.Task.WithTimeout();
            await UaWait.UntilAsync(() => callee.State == SipInviteSessionState.Confirmed);

            await a.DisposeAsync().AsTask().WithTimeout(15_000);
            Assert.Equal(SipInviteSessionState.Terminated, caller.State);
            await UaWait.UntilAsync(() => callee.State == SipInviteSessionState.Terminated);
            Assert.Equal(SipSessionEndedBy.Remote, callee.Termination!.EndedBy);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task ParseFailuresAreCountedByKind()
    {
        await using StackHarness harness = StackHarness.Create();
        string badVersion = StackHarness.Request("OPTIONS", callId: "parse-version").Replace("sip:ua@192.0.2.1 SIP/2.0", "sip:ua@192.0.2.1 SIP/3.0", StringComparison.Ordinal);
        string noCallId = string.Join('\n', StackHarness.Request("OPTIONS", callId: "parse-missing").Split('\n').Where(line => !line.StartsWith("Call-ID:", StringComparison.Ordinal)));
        string badCSeq = StackHarness.Request("OPTIONS", callId: "parse-cseq").Replace("CSeq: 1 OPTIONS", "CSeq: 1 INVITE", StringComparison.Ordinal);

        harness.SendToStack(badVersion);
        harness.SendToStack(noCallId);
        harness.SendToStack(noCallId.Replace("z9hG4bK", "z9hG4bKx", StringComparison.Ordinal));
        harness.SendToStack(badCSeq);
        await UaWait.UntilAsync(() => harness.Stack.Statistics.ParseFailures == 4);

        SipStackStatistics statistics = harness.Stack.Statistics;
        Assert.Equal(1, statistics.GetParseFailures(SipParseErrorKind.UnsupportedVersion));
        Assert.Equal(2, statistics.GetParseFailures(SipParseErrorKind.MissingHeader));
        Assert.Equal(1, statistics.GetParseFailures(SipParseErrorKind.CSeqMethodMismatch));
        Assert.Equal(0, statistics.GetParseFailures(SipParseErrorKind.MessageTooLarge));
        Assert.Equal(statistics.ParseFailures, Enum.GetValues<SipParseErrorKind>().Sum(statistics.GetParseFailures));
        Assert.Equal(0, statistics.GetParseFailures((SipParseErrorKind)999));
        await harness.Peer.WaitForAsync(m => m.Status == 505);
    }

    /// <summary>A description handler that offers and answers a fixed SDP body.</summary>
    private sealed class EchoDescriptions : ISipSessionDescriptionHandler
    {
        private static readonly SipBody Sdp = SipBody.Sdp("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n");

        public IReadOnlyList<string> ContentTypes { get; } = ["application/sdp"];

        public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Sdp);

        public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(SipAnswerResult.Accept(Sdp));

        public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(SipApplyResult.Accept());

        public void OfferFailed(SipOfferContext context, SipResponse? response)
        {
        }

        public void AnswerDiscarded(SipOfferContext context)
        {
        }
    }
}
