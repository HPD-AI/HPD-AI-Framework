#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>
/// A transaction layer double for dialog tests: it records every request and ACK, and lets the test answer each client
/// transaction. It implements the wave-0 contract (<c>Transactions/SipTransactionContracts.cs</c>) and nothing else.
/// </summary>
internal sealed class FakeTransactionLayer : ISipTransactionLayer
{
    private sealed class NoWatch : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private readonly ConcurrentQueue<FakeClientTransaction> sent = new();
    private readonly ConcurrentQueue<(SipRequest Ack, SipSendOptions? Options)> acks = new();
    private readonly Channel<FakeClientTransaction> sentChannel = Channel.CreateUnbounded<FakeClientTransaction>();

    /// <summary>Gets or sets a responder that answers each new transaction at once (null leaves them pending).</summary>
    public Func<FakeClientTransaction, SipResponse?>? AutoRespond { get; set; }

    /// <summary>Gets or sets the task each ACK send waits on (null completes at once).</summary>
    public Func<SipRequest, Task>? AckGate { get; set; }

    public IReadOnlyList<FakeClientTransaction> Sent => sent.ToArray();

    public IReadOnlyList<(SipRequest Ack, SipSendOptions? Options)> Acks => acks.ToArray();

    public ISipClientTransaction SendRequest(SipRequest request, SipSendOptions? options)
    {
        Assert.NotEqual(SipMethod.Ack, request.Method);
        var transaction = new FakeClientTransaction(request, options);
        sent.Enqueue(transaction);
        sentChannel.Writer.TryWrite(transaction);
        if (AutoRespond?.Invoke(transaction) is { } response)
        {
            transaction.Respond(response);
        }

        return transaction;
    }

    public async ValueTask SendAckAsync(SipRequest ack, SipSendOptions? options, CancellationToken cancellationToken)
    {
        Assert.Equal(SipMethod.Ack, ack.Method);
        if (AckGate?.Invoke(ack) is { } gate)
        {
            await gate.WaitAsync(cancellationToken);
        }

        acks.Enqueue((ack, options));
    }

    public IDisposable WatchBye(string callId, string localTag, Action onBye) => new NoWatch();

    /// <summary>Waits for the next request sent through the layer.</summary>
    public async Task<FakeClientTransaction> NextSentAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await sentChannel.Reader.ReadAsync(timeout.Token);
    }
}

/// <summary>A client transaction the test answers.</summary>
internal sealed class FakeClientTransaction(SipRequest request, SipSendOptions? options) : ISipClientTransaction
{
    private readonly TaskCompletionSource<SipResponse> final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<SipResponse> responses = Channel.CreateUnbounded<SipResponse>();

    public SipRequest Request { get; } = request;

    public SipSendOptions? Options { get; } = options;

    public SipClientTransactionState State { get; private set; } = SipClientTransactionState.Trying;

    public SipClientTransactionFailure Failure { get; private set; }

    public SipTransportInfo? Transport { get; } = new(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, 5060), new IPEndPoint(IPAddress.Loopback, 5070));

    public Task<SipResponse> FinalResponse => final.Task;

    public SipReason? CancelReason { get; private set; }

    public IAsyncEnumerable<SipResponse> ReadResponsesAsync(CancellationToken cancellationToken) => responses.Reader.ReadAllAsync(cancellationToken);

    public ValueTask CancelAsync(SipReason? reason)
    {
        CancelReason = reason;
        return ValueTask.CompletedTask;
    }

    /// <summary>Answers with a response built from the request.</summary>
    public SipResponse Respond(int statusCode, Action<SipResponse>? decorate = null, string? toTag = "peer")
    {
        SipResponse response = SipResponse.Create(Request, statusCode);
        if (toTag is not null && response.To.Tag is null)
        {
            response.Headers.Set(SipHeaderNames.To, response.To.WithTag(toTag).ToString());
        }

        decorate?.Invoke(response);
        Respond(response);
        return response;
    }

    public void Respond(SipResponse response)
    {
        responses.Writer.TryWrite(response);
        if (response.IsFinal)
        {
            State = SipClientTransactionState.Completed;
            final.TrySetResult(response);
            responses.Writer.TryComplete();
        }
        else
        {
            State = SipClientTransactionState.Proceeding;
        }
    }

    /// <summary>Ends without a peer response: a synthesized 408 for a timeout, 503 otherwise.</summary>
    public void Fail(SipClientTransactionFailure failure)
    {
        Failure = failure;
        Respond(SipResponse.Create(Request, failure == SipClientTransactionFailure.Timeout ? 408 : 503));
    }
}

/// <summary>A server transaction double: it records the responses sent.</summary>
internal sealed class FakeServerTransaction : ISipServerTransaction
{
    private readonly ConcurrentQueue<SipResponse> responses = new();
    private readonly TaskCompletionSource<SipResponse> final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource cancelled = new();

    public FakeServerTransaction(SipRequest request, SipTransportInfo? source = null, string toTag = "uas-tag")
    {
        Request = request;
        Source = source ?? request.Transport ?? DialogMessages.Udp;
        ToTag = toTag;
    }

    public SipRequest Request { get; }

    public SipTransportInfo Source { get; }

    public string ToTag { get; }

    public SipServerTransactionState State { get; private set; } = SipServerTransactionState.Proceeding;

    public CancellationToken Cancelled => cancelled.Token;

    public SipRequest? CancelRequest { get; private set; }

    public SipResponse? LastResponse { get; private set; }

    /// <summary>Cancels like a matched CANCEL: records it, then fires <see cref="Cancelled"/>.</summary>
    public void Cancel(SipRequest cancel)
    {
        CancelRequest = cancel;
        cancelled.Cancel();
    }

    public IReadOnlyList<SipResponse> Responses => responses.ToArray();

    /// <summary>Gets a task that completes with the first final response sent.</summary>
    public Task<SipResponse> Final => final.Task;

    public SipResponse CreateResponse(int statusCode, string? reasonPhrase = null)
    {
        SipResponse response = SipResponse.Create(Request, statusCode, reasonPhrase);
        if (statusCode > 100 && response.To.Tag is null)
        {
            response.Headers.Set(SipHeaderNames.To, response.To.WithTag(ToTag).ToString());
        }

        return response;
    }

    public ValueTask SendResponseAsync(SipResponse response, CancellationToken cancellationToken)
    {
        responses.Enqueue(response);
        LastResponse = response;
        if (response.IsFinal)
        {
            State = response.IsSuccess && Request.Method == SipMethod.Invite ? SipServerTransactionState.Accepted : SipServerTransactionState.Completed;
            final.TrySetResult(response);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ResendFinalResponseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Waits for the first final response.</summary>
    public async Task<SipResponse> WaitFinalAsync() => await final.Task.WaitAsync(TimeSpan.FromSeconds(10));
}

/// <summary>Records what the dialog layer delivers; answers requests 200 through the dialog unless told otherwise.</summary>
internal sealed class RecordingDialogHandler : ISipDialogHandler
{
    private readonly ConcurrentQueue<string> events = new();
    private int running;

    public ConcurrentQueue<(SipDialog Dialog, ISipServerTransaction Transaction)> Requests { get; } = new();

    public ConcurrentQueue<(SipDialog Dialog, SipRequest Ack)> Acks { get; } = new();

    public ConcurrentQueue<(SipDialogResponseResult Result, SipResponse Response)> Unmatched { get; } = new();

    public ConcurrentQueue<(SipDialog Dialog, SipServerTransactionFailure Failure)> Failures { get; } = new();

    public ConcurrentQueue<(SipDialog Dialog, SipRequest Request, SipResponse Response)> UsageFailures { get; } = new();

    public ConcurrentQueue<(SipDialog Dialog, SipDialogTerminationReason Reason)> Terminations { get; } = new();

    /// <summary>Gets or sets how requests are handled (null: 200 through the dialog).</summary>
    public Func<SipDialog, ISipServerTransaction, CancellationToken, ValueTask>? OnRequest { get; set; }

    /// <summary>Gets the event log in delivery order.</summary>
    public IReadOnlyList<string> Events => events.ToArray();

    /// <summary>Gets whether two callbacks ever overlapped (they must not).</summary>
    public bool Overlapped { get; private set; }

    public async ValueTask OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            Requests.Enqueue((dialog, transaction));
            events.Enqueue("request " + transaction.Request.Method + " " + transaction.Request.CSeq.Number);
            if (OnRequest is { } custom)
            {
                await custom(dialog, transaction, cancellationToken);
            }
            else
            {
                await dialog.SendResponseAsync(transaction, transaction.CreateResponse(200), cancellationToken);
            }
        }
        finally
        {
            Exit();
        }
    }

    public ValueTask OnAckAsync(SipDialog dialog, SipRequest ack, ISipServerTransaction? inviteTransaction, CancellationToken cancellationToken)
    {
        Enter();
        Acks.Enqueue((dialog, ack));
        events.Enqueue("ack " + ack.CSeq.Number);
        Exit();
        return ValueTask.CompletedTask;
    }

    public ValueTask OnUnmatchedResponseAsync(SipDialogSet dialogSet, SipDialogResponseResult result, SipResponse response, CancellationToken cancellationToken)
    {
        Enter();
        Unmatched.Enqueue((result, response));
        events.Enqueue("unmatched " + result.Kind + " " + response.StatusCode);
        Exit();
        return ValueTask.CompletedTask;
    }

    public ValueTask OnServerTransactionFailedAsync(SipDialog dialog, ISipServerTransaction transaction, SipServerTransactionFailure failure, CancellationToken cancellationToken)
    {
        Enter();
        Failures.Enqueue((dialog, failure));
        events.Enqueue("failed " + failure);
        Exit();
        return ValueTask.CompletedTask;
    }

    public ValueTask OnUsageFailedAsync(SipDialog dialog, SipRequest request, SipResponse response, CancellationToken cancellationToken)
    {
        Enter();
        UsageFailures.Enqueue((dialog, request, response));
        events.Enqueue("usage-failed " + request.Method + " " + response.StatusCode);
        Exit();
        return ValueTask.CompletedTask;
    }

    public ValueTask OnTerminatedAsync(SipDialog dialog, SipDialogTerminationReason reason, CancellationToken cancellationToken)
    {
        Enter();
        Terminations.Enqueue((dialog, reason));
        events.Enqueue("terminated " + (dialog.Id.RemoteTag ?? "-") + " " + reason);
        Exit();
        return ValueTask.CompletedTask;
    }

    private void Enter()
    {
        if (Interlocked.Increment(ref running) != 1)
        {
            Overlapped = true;
        }
    }

    private void Exit() => Interlocked.Decrement(ref running);
}

/// <summary>Builds the messages of dialog tests: wire text parsed as received messages, and requests built locally.</summary>
internal static class DialogMessages
{
    public static readonly SipTransportInfo Udp = new(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, 5060), new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5060));

    public static readonly SipTransportInfo Tls = new(SipTransportProtocol.Tls, new IPEndPoint(IPAddress.Loopback, 5061), new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5061), "tls-1");

    public const string CallId = "a84b4c76e66710@pc33.atlanta.com";

    /// <summary>Parses text written with '\n' line ends as a received message.</summary>
    public static SipMessage Parse(string text, SipTransportInfo? transport = null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
        SipParseResult result = SipMessageParser.Parse(bytes, SipParseMode.Datagram, null, transport ?? Udp);
        Assert.True(result.Status == SipParseStatus.Success, result.Error?.ToString());
        return result.Message!;
    }

    public static SipRequest ParseRequest(string text, SipTransportInfo? transport = null) => Assert.IsType<SipRequest>(Parse(text, transport));

    public static SipResponse ParseResponse(string text, SipTransportInfo? transport = null) => Assert.IsType<SipResponse>(Parse(text, transport));

    /// <summary>An INVITE received from Alice (the peer), as a user agent server sees it.</summary>
    public static SipRequest IncomingInvite(
        string requestUri = "sip:bob@biloxi.com",
        string contact = "<sip:alice@pc33.atlanta.com>",
        string? recordRoute = null,
        uint cseq = 314159,
        string fromTag = "1928301774",
        SipTransportInfo? transport = null)
    {
        string rr = recordRoute is null ? string.Empty : recordRoute + "\n";
        string contactLine = contact.Length == 0 ? string.Empty : "Contact: " + contact + "\n";
        return ParseRequest(
            $"INVITE {requestUri} SIP/2.0\n" +
            "Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bK776asdhds\n" +
            "Max-Forwards: 70\n" +
            "To: Bob <sip:bob@biloxi.com>\n" +
            $"From: Alice <sip:alice@atlanta.com>;tag={fromTag}\n" +
            $"Call-ID: {CallId}\n" +
            $"CSeq: {cseq} INVITE\n" +
            contactLine +
            rr +
            "Content-Length: 0\n\n",
            transport);
    }

    /// <summary>An in-dialog request received from the peer of a user agent server's dialog (To tag = local tag).</summary>
    public static SipRequest IncomingInDialog(
        string method,
        uint cseq,
        string localTag = "uas-tag",
        string remoteTag = "1928301774",
        string? contact = null,
        string? extra = null,
        string callId = CallId)
    {
        string contactLine = contact is null ? string.Empty : "Contact: " + contact + "\n";
        string extraLines = extra is null ? string.Empty : extra + "\n";
        return ParseRequest(
            $"{method} sip:bob@192.0.2.4 SIP/2.0\n" +
            $"Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bK{method.ToLowerInvariant()}{cseq}\n" +
            "Max-Forwards: 70\n" +
            $"To: Bob <sip:bob@biloxi.com>;tag={localTag}\n" +
            $"From: Alice <sip:alice@atlanta.com>;tag={remoteTag}\n" +
            $"Call-ID: {callId}\n" +
            $"CSeq: {cseq} {method}\n" +
            contactLine +
            extraLines +
            "Content-Length: 0\n\n");
    }

    /// <summary>An INVITE the local side (Alice) sends, as a user agent client builds it.</summary>
    public static SipRequest OutgoingInvite(string requestUri = "sip:bob@biloxi.com", uint cseq = 101, string localTag = "uac-tag", string contact = "sip:alice@pc33.atlanta.com")
    {
        SipRequest request = SipRequest.Create(
            SipMethod.Invite,
            SipUri.Parse(requestUri),
            SipNameAddress.Parse("Alice <sip:alice@atlanta.com>").WithTag(localTag),
            SipNameAddress.Parse("Bob <sip:bob@biloxi.com>"),
            CallId,
            new SipCSeq(cseq, SipMethod.Invite));
        request.Headers.Add(SipHeaderNames.Contact, "<" + contact + ">");
        return request;
    }

    /// <summary>A response to the local side's INVITE, as received.</summary>
    public static SipResponse IncomingResponse(
        SipRequest invite,
        int status,
        string? toTag,
        string? contact = null,
        string? recordRoute = null,
        SipTransportInfo? transport = null)
    {
        var builder = new StringBuilder();
        builder.Append($"SIP/2.0 {status} {SipStatusCodes.GetReasonPhrase(status)}\n");
        builder.Append("Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bKnashds8\n");
        builder.Append($"From: {invite.From}\n");
        builder.Append(toTag is null ? $"To: {invite.To}\n" : $"To: {invite.To.WithTag(toTag)}\n");
        builder.Append($"Call-ID: {invite.CallId}\n");
        builder.Append($"CSeq: {invite.CSeq}\n");
        if (contact is not null)
        {
            builder.Append($"Contact: {contact}\n");
        }

        if (recordRoute is not null)
        {
            builder.Append(recordRoute).Append('\n');
        }

        builder.Append("Content-Length: 0\n\n");
        return ParseResponse(builder.ToString(), transport);
    }
}

/// <summary>Helpers shared by the dialog tests.</summary>
internal static class DialogTestHelpers
{
    /// <summary>Waits until every item queued on the executor so far, and items those queue in turn, have run.</summary>
    public static async Task FlushAsync(SipSerialExecutor executor)
    {
        for (int i = 0; i < 4; i++)
        {
            await executor.InvokeAsync(static _ => ValueTask.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>Runs <paramref name="action"/> on the executor and waits for it.</summary>
    public static Task OnExecutorAsync(SipSerialExecutor executor, Action action) =>
        executor.InvokeAsync(_ =>
        {
            action();
            return ValueTask.CompletedTask;
        }).WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Runs <paramref name="func"/> on the executor and returns its result.</summary>
    public static Task<T> OnExecutorAsync<T>(SipSerialExecutor executor, Func<T> func) =>
        executor.InvokeAsync(_ => ValueTask.FromResult(func())).WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Creates a user agent server's dialog for an incoming INVITE answered with <paramref name="status"/>.</summary>
    public static (SipDialog Dialog, FakeServerTransaction Transaction) CreateUasDialog(
        SipDialogLayer layer,
        RecordingDialogHandler handler,
        SipRequest? invite = null,
        int status = 200,
        string localContact = "<sip:bob@192.0.2.4>",
        SipTransportInfo? source = null,
        SipDialogOptions? options = null,
        string toTag = "uas-tag")
    {
        invite ??= DialogMessages.IncomingInvite();
        var transaction = new FakeServerTransaction(invite, source, toTag);
        SipResponse response = transaction.CreateResponse(status);
        response.Headers.Add(SipHeaderNames.Contact, localContact);
        Assert.True(layer.TryCreateUasDialog(transaction, response, handler, options, out SipDialog? dialog, out int reject), "reject " + reject);
        return (dialog, transaction);
    }

    public static async Task<T> WithTimeout<T>(this Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(10));

    public static async Task WithTimeout(this Task task) => await task.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Polls until <paramref name="condition"/> holds.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? text = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + text);
            }

            await Task.Delay(5);
        }
    }
}
