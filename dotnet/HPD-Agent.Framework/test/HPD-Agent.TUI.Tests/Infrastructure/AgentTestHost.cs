using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Agent.Hosting.Data;
using HPD.Agent.AspNetCore;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Remote;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using HPD.TUI.Controllers;
using HPD.TUI.Flows;
using HPD.TUI.Components;
using HPD.TUI.Core;

namespace HPD.Agent.TUI.Tests.Infrastructure;

/// <summary>How a test host reaches its runtime: the services over it, or HTTP to a server hosting it.</summary>
public enum HostMode
{
    /// <summary><see cref="HPDAgentHostingServices.Create"/> over the runtime.</summary>
    InProcess,

    /// <summary><see cref="HPDAgentHostingServices"/>'s <c>ConnectAsync</c> over HTTP to an in-memory server hosting the runtime.</summary>
    Remote
}

/// <summary>
/// A runtime behind the hosting services (in-process, or remote over an in-memory server), a dispatcher, and optional
/// fakes around the services. Both modes serve the same agent and model, so a scenario runs unchanged in either.
/// </summary>
public sealed class AgentTestHost : IAsyncDisposable
{
    public const string AgentId = "assistant";

    private readonly IAsyncDisposable? _server;

    private AgentTestHost(
        HostMode mode,
        ScriptedChatClient chat,
        HPDAgentHost host,
        HPDAgentHostingServices services,
        ObservationFaultRegistry faults,
        IAsyncDisposable? server)
    {
        Mode = mode;
        Faults = faults;
        _server = server;
        Chat = chat;
        Host = host;
        Streaming = new RecordingStreaming(services.Streaming) { Faults = mode == HostMode.InProcess ? faults : null };
        Responses = new RecordingResponses(services.MiddlewareResponses);
        Services = services with { Streaming = Streaming, MiddlewareResponses = Responses };
    }

    public HostMode Mode { get; }

    /// <summary>The remote connection's handler (null in-process): delays or cuts event streams.</summary>
    internal SseFaultHandler? Connection { get; private init; }

    /// <summary>Cuts the open observations: as a lost connection, or as the server's fell-behind.</summary>
    public IObservationFaults Faults { get; }

    public ScriptedChatClient Chat { get; }

    public HPDAgentHost Host { get; }

    public AgentRuntime Runtime => Host.Runtime;

    public HPDAgentHostingServices Services { get; }

    public RecordingStreaming Streaming { get; }

    public RecordingResponses Responses { get; }

    public TestDispatcher Dispatcher { get; } = new();

    public static async Task<AgentTestHost> CreateAsync(
        Func<AgentConfig, AgentConfig>? configure = null,
        bool permissions = false,
        HostMode mode = HostMode.InProcess)
    {
        var chat = new ScriptedChatClient();
        var config = new AgentConfig
        {
            Name = AgentId,
            Clients = new AgentClientsConfig { Chat = TestProviders.Chat() },
            AgenticLoop = new AgenticLoopConfig { MaxTurnDuration = TimeSpan.FromMinutes(1) }
        };
        if (configure is not null) config = configure(config);
        if (mode == HostMode.Remote)
            return await CreateRemoteAsync(chat, config, permissions);
        var builder = new AgentRuntimeBuilder(TestProviders.Create(chat))
            .WithEventComposition(CoreAgentEventComposition.Instance)
            .WithInMemorySessionStore();
        if (permissions)
            builder.WithPermissions();
        var runtime = await builder.AddAgent(AgentId, config).BuildAsync();
        var host = new HPDAgentHost(runtime);
        return new AgentTestHost(mode, chat, host, HPDAgentHostingServices.Create(host), new ObservationFaultRegistry(), null);
    }

    /// <summary>
    /// The runtime is hosted by an in-memory server mapping the HTTP API; the services are connected to it over HTTP
    /// through a handler that can cut a thread's event stream.
    /// </summary>
    private static async Task<AgentTestHost> CreateRemoteAsync(ScriptedChatClient chat, AgentConfig config, bool permissions)
    {
        var providers = TestProviders.Create(chat);
        var inputs = AgentInputCompositionHost.ResolveDefault();
        var contentRoot = Path.Combine(Path.GetTempPath(), $"hpd-tui-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(contentRoot);
        var webHost = new WebHostBuilder()
            .UseContentRoot(contentRoot)
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddHPD(hpd => hpd
                    .UseProviderComposition(providers)
                    .UseEventComposition(CoreAgentEventComposition.Instance)
                    .UseInputComposition(inputs));
                services.AddHPDAgentRuntime(runtime =>
                {
                    runtime.WithEventComposition(CoreAgentEventComposition.Instance).WithInMemorySessionStore();
                    if (permissions)
                        runtime.WithPermissions();
                    runtime.AddAgent(AgentId, config, isDefault: true);
                });
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapGroup("").MapHPDAgent());
            });
        var server = new TestServer(webHost);
        var faults = new ObservationFaultRegistry();
        var handler = new SseFaultHandler(server.CreateHandler(), faults);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        try
        {
            var services = await HPDAgentHostingServices.ConnectAsync(new Uri("http://localhost/"), new RemoteHostingOptions
            {
                HttpClient = http,
                ProviderComposition = providers,
                EventComposition = CoreAgentEventComposition.Instance,
                InputComposition = inputs,
                Retry = new HpdAgentRetryOptions { MaxRetries = 1, InitialDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) }
            });
            var host = server.Services.GetRequiredService<HPDAgentHost>();
            return new AgentTestHost(HostMode.Remote, chat, host, services, faults, new RemoteServer(server, http)) { Connection = handler };
        }
        catch
        {
            http.Dispose();
            server.Dispose();
            throw;
        }
    }

    private sealed class RemoteServer(TestServer server, HttpClient http) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            http.Dispose();
            server.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A dialog service whose changes run on the dispatcher, and its host.</summary>
    public (DialogService Dialogs, DialogHost Host) CreateDialogs()
    {
        var host = new DialogHost(new Text("content"), new FocusManager());
        return (new DialogService(host, new DialogServiceOptions { Dispatcher = Dispatcher }), host);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
        await Host.DisposeAsync();
        Dispatcher.Dispose();
    }
}

/// <summary>Records calls, and can replace observations with scripted ones.</summary>
public sealed class RecordingStreaming(IAgentStreamingService inner) : IAgentStreamingService
{
    public int ObserveCalls;

    /// <summary>When set, each observation's read can be cut by the test (the in-process counterpart of cutting the stream).</summary>
    internal ObservationFaultRegistry? Faults { get; set; }

    public ConcurrentQueue<AgentInputEvent> Submitted { get; } = new();

    /// <summary>When set, each observation is made by this function from the real one.</summary>
    public Func<IThreadSetObservation, IThreadSetObservation>? WrapObservation { get; set; }

    /// <summary>When set, observations come from here instead of the runtime.</summary>
    public Func<ThreadKey, IThreadSetObservation>? Observe { get; set; }

    /// <summary>When set, replaces the thread state.</summary>
    public Func<ThreadKey, ThreadRuntimeStateDto>? State { get; set; }

    public async Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref ObserveCalls);
        if (Observe is { } observe)
            return AgentServiceResult<IThreadSetObservation>.Success(observe(anchor));
        var result = await inner.ObserveThreadEventsAsync(anchor, hierarchy, cancellationToken);
        if (result.Value is not { } observed)
            return result;
        if (WrapObservation is { } wrap)
            observed = wrap(observed);
        if (Faults is { } faults)
            observed = new FaultableObservation(observed, faults);
        return AgentServiceResult<IThreadSetObservation>.Success(observed);
    }

    public Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        Submitted.Enqueue(input);
        return inner.SubmitInputAsync(sessionId, threadId, input, cancellationToken);
    }

    public Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
        => State is { } state
            ? Task.FromResult(AgentServiceResult<ThreadRuntimeStateDto>.Success(state(anchor)))
            : inner.GetThreadStateAsync(anchor, hierarchy, cancellationToken);

    public Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default)
        => inner.EstimateContextUsageAsync(sessionId, threadId, runConfig, cancellationToken);

    public AgentInputEvent ApplyRouteScope(AgentInputEvent input, string sessionId, string threadId, string? threadExecutionId = null)
        => inner.ApplyRouteScope(input, sessionId, threadId, threadExecutionId);
}

/// <summary>Records answers; can accept them without a runtime.</summary>
public sealed class RecordingResponses(IAgentMiddlewareResponseService inner) : IAgentMiddlewareResponseService
{
    public ConcurrentQueue<(ThreadKey Thread, IAgentResponseEvent Response)> Answers { get; } = new();

    /// <summary>Accept every answer instead of sending it to the runtime.</summary>
    public bool AcceptAll { get; set; }

    public Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
        string sessionId,
        string threadId,
        IAgentResponseEvent response,
        CancellationToken cancellationToken = default)
    {
        Answers.Enqueue((new ThreadKey(sessionId, threadId), response));
        return AcceptAll
            ? Task.FromResult(AgentServiceResult<AgentRespondResult>.Success(new AgentRespondResult(AgentRespondStatus.Accepted, response.RequestId)))
            : inner.AnswerRequestAsync(sessionId, threadId, response, cancellationToken);
    }
}

/// <summary>An observation fed by the test.</summary>
public sealed class ScriptedObservation : IThreadSetObservation
{
    private readonly Channel<object> _items = Channel.CreateUnbounded<object>();
    private readonly ThreadKey _anchor;
    private ThreadSetCursor _cursor = ThreadSetCursor.Start;

    public ScriptedObservation(ThreadKey anchor)
    {
        _anchor = anchor;
        Scope = ThreadSetScope.Thread(anchor, AgentEventHierarchy.ThreadAndDescendants);
    }

    public ThreadSetScope Scope { get; }

    public AgentEventCodec EventCodec => throw new NotSupportedException();

    public volatile ThreadSetReadStart? ReadFrom;

    /// <summary>Sends an event raised by <paramref name="origin"/> (the anchor by default), beneath <paramref name="path"/>.</summary>
    public ScriptedObservation Send(AgentEvent evt, bool isLive = true, long sequence = 0, ThreadKey? origin = null, IReadOnlyList<ThreadKey>? path = null)
    {
        var from = origin ?? _anchor;
        evt = evt with { SessionId = from.SessionId, ThreadId = from.ThreadId, ThreadSequenceNumber = sequence };
        if (sequence > 0)
            _cursor = _cursor.With(from, new ThreadJournalCursor(sequence));
        _items.Writer.TryWrite(new ThreadSetDelivery(
            new AgentEventDelivery(evt, new AgentEventRoute(from, path ?? [from], null)),
            isLive,
            _cursor));
        return this;
    }

    /// <summary>Ends reading with <paramref name="exception"/>.</summary>
    public void Fail(Exception exception) => _items.Writer.TryWrite(exception);

    /// <summary>Ends reading as fallen behind at the last cursor sent.</summary>
    public void FallBehind() => Fail(new ThreadSetObservationFellBehindException(_cursor));

    public async IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
        ThreadSetReadStart? from = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ReadFrom = from;
        await foreach (var item in _items.Reader.ReadAllAsync(cancellationToken))
        {
            if (item is Exception exception)
                throw exception;
            yield return (ThreadSetDelivery)item;
        }
    }

    public ValueTask DisposeAsync()
    {
        _items.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
