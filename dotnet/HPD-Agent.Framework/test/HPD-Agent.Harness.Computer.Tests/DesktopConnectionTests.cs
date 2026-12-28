using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using static HPD.Agent.ToolHarness.Computer.Tests.ActRunnerTests;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What agents on one desktop share (<see cref="DesktopConnection"/>), and what stays each one's own.</summary>
public sealed class DesktopConnectionTests
{
    [Fact]
    public void By_default_Act_alone_is_offered_others_are_added_and_the_first_look_reads_the_settings_from_the_definition()
    {
        static AgentConfig With(ComputerHarnessConfig settings) => new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>(o => o.Configure(settings));
        static string[] Offered(AgentConfig? config)
        {
            static Microsoft.Extensions.AI.AITool Tool(string name, string harness) => HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>(null),
                new HPDAIFunctionFactoryOptions { Name = name, AdditionalProperties = new() { ["ToolHarnessName"] = harness } });
            List<Microsoft.Extensions.AI.AITool> tools = [Tool("Observe", "ComputerToolHarness"), Tool("Act", "ComputerToolHarness"), Tool("Capture", "ComputerToolHarness"), Tool("Capture", "Camera")];
            ComputerDesktops.HideLooking(tools, ComputerHarnessConfig.Offered(config));
            return [.. tools.Select(t => $"{t.AdditionalProperties["ToolHarnessName"]}.{t.Name}")];
        }

        string[] all = ["ComputerToolHarness.Observe", "ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture"];
        var automatic = new ComputerHarnessConfig { Opening = OpeningView.Text };
        Offered(With(automatic)).Should().Equal("ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(automatic).WithTool<ComputerToolHarness>("Act").WithTool<ComputerToolHarness>("Capture")).Should().Equal(["ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture"], "what the definition names is not taken away");
        Offered(new AgentConfig { Name = "plain" }.WithToolHarness<ComputerToolHarness>()).Should().Equal("ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { OfferObserve = true })).Should().Equal("ComputerToolHarness.Observe", "ComputerToolHarness.Act", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { OfferCapture = true })).Should().Equal("ComputerToolHarness.Act", "ComputerToolHarness.Capture", "Camera.Capture");
        Offered(With(new ComputerHarnessConfig { AutomaticView = false })).Should().Equal(all);
        Offered(new AgentConfig { Name = "none" }).Should().Equal(all);

        ComputerHarnessConfig.In(With(automatic)).Should().Be(automatic);
        ComputerHarnessConfig.In(new AgentConfig { Name = "plain" }.WithToolHarness<ComputerToolHarness>()).Should().Be(new ComputerHarnessConfig());
        ComputerHarnessConfig.In(new AgentConfig { Name = "none" }).Should().BeNull();
        Settings.Describe<ComputerHarnessConfig>().Should().NotBeNull();
        ComputerHarnessConfig.Members.Should().NotContain(m => m.RunSettable, "the first look reads the definition, so a run must not be able to say otherwise");
    }

    [Fact]
    public async Task Registering_the_harness_is_all_it_takes_to_get_its_desktop_resource()
    {
        await using var runtime = await new AgentRuntimeBuilder().BuildAsync();
        var config = new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>();
        var build = new AgentInstanceBuilder(config, runtime, "computer", sourceDirectory: null);
        build.ResolveConfigToolHarnesses();

        var factory = build._selectedToolHarnessFactories.Should().ContainSingle(f => f.Name == nameof(ComputerToolHarness)).Subject;
        var resource = factory.AgentResources.Should().ContainSingle().Subject;
        resource.ResourceType.Should().Be(typeof(ComputerDesktops));
        resource.Factory().Should().BeOfType<ComputerDesktops>().And.BeAssignableTo<IAgentMiddleware>("it shows the desktop between the agent's steps");
        var observe = factory.FunctionDeclarations!.Should().ContainSingle(f => f.FunctionName == nameof(ComputerToolHarness.Observe)).Subject;
        observe.ActionNames.Should().BeEquivalentTo(["windows", "tree", "find", "read", "text", "table", "wait", "clipboard"]);
        factory.FunctionDeclarations!.Should().ContainSingle(f => f.FunctionName == nameof(ComputerToolHarness.Act));
    }

    [Fact]
    public async Task The_helper_starts_once_on_first_use_for_every_agent()
    {
        var starts = 0;
        await using var desktop = new FakeDesktop();
        await using var connection = await desktop.AttachAsync((_, _) => new ValueTask<DesktopConnection>(new DesktopConnection(async _ =>
        {
            Interlocked.Increment(ref starts);
            await Task.Delay(50);
            return (await RemoteTests.ConnectAsync()).Desktop;
        })));
        starts.Should().Be(0, "attaching starts nothing");
        connection.Running.Should().BeNull();
        (await DesktopConnection.OfAsync(desktop, null, default)).Should().BeSameAs(connection);

        using var impatient = new CancellationTokenSource();
        var first = connection.HelperAsync(impatient.Token);
        var second = connection.HelperAsync();
        await impatient.CancelAsync();
        await first.Invoking(f => f).Should().ThrowAsync<OperationCanceledException>();
        var helper = await second;                                       // one caller that gives up does not stop it for the other
        (await helper.Accessibility!.ListWindowsAsync(Soon())).Windows.Should().ContainSingle();
        (await connection.HelperAsync()).Should().BeSameAs(helper);
        connection.Running.Should().BeSameAs(helper);
        starts.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_start_is_reported_and_tried_again_next_time()
    {
        var attempts = 0;
        await using var connection = new DesktopConnection(async _ =>
            Interlocked.Increment(ref attempts) == 1 ? throw new IOException("the helper did not answer hello") : (await RemoteTests.ConnectAsync()).Desktop);
        await connection.Invoking(c => c.HelperAsync()).Should().ThrowAsync<IOException>().WithMessage("*hello*");
        (await connection.HelperAsync()).Accessibility.Should().NotBeNull();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_new_helper_takes_the_place_of_one_that_ended_and_all_else_stays()
    {
        var helpers = new List<(RemoteDesktop Desktop, Pipe Out)>();
        await using var connection = new DesktopConnection(async _ => { var h = await ExitableHelperAsync(); helpers.Add(h); return h.Desktop; });
        var first = await connection.HelperAsync();
        var (w1, e1) = (connection.Refs.Window(new WindowId("w")), connection.Refs.Element(Element("save")));
        var conversation = connection.Conversation(new("s", "t", "a"));
        var done = new ActResult { Ok = true, Completed = 1, Total = 1, NotAttempted = 0, InputEmitted = true, Steps = [] };
        connection.Act.Replay.Keep("call-1", done);
        var app = new FakeProcess();
        connection.Act.Opened!(app);

        await helpers[0].Out.Writer.CompleteAsync();                     // the helper exits: its stdout closes
        await first.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        connection.Running.Should().BeNull();
        var second = await connection.HelperAsync();

        second.Should().NotBeSameAs(first);
        (await second.Accessibility!.ListWindowsAsync(Soon())).Windows.Should().ContainSingle();
        connection.Refs.TryWindow(w1, out var window).Should().BeTrue();
        window.Should().Be(new WindowId("w"));
        connection.Refs.LookUp(e1, out var save).Should().Be(RefLookup.Found);
        save.NativeId.Should().Be("save", "the ref still names what the model saw");
        connection.Conversation(new("s", "t", "a")).Should().BeSameAs(conversation);
        connection.Act.Replay.Find("call-1", out var kept).Should().Be(ReplayLookup.Stored, "a call run again after the restart must not act twice");
        kept.Should().BeSameAs(done);
        app.Disposed.Should().BeFalse("an app outlives the helper that opened it");
    }

    [Fact]
    public async Task Opened_apps_and_the_helper_end_with_the_desktop()
    {
        var connection = new DesktopConnection(async _ => (await RemoteTests.ConnectAsync()).Desktop);
        var helper = await connection.HelperAsync();
        var (ended, running) = (new FakeProcess(), new FakeProcess());
        connection.Act.Opened!(ended);
        connection.Act.Opened!(running);
        ended.End();
        await WaitUntilAsync(() => ended.Disposed);
        running.Disposed.Should().BeFalse();

        await connection.DisposeAsync();
        running.Disposed.Should().BeTrue();
        helper.Closed.Should().NotBeNull();
        await connection.Invoking(c => c.HelperAsync()).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Closing_waits_for_a_helper_that_is_starting_and_stops_it()
    {
        var (asked, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        RemoteDesktop? started = null;
        var connection = new DesktopConnection(async _ => { asked.SetResult(); await go.Task; return started = (await RemoteTests.ConnectAsync()).Desktop; });
        var waiting = connection.HelperAsync();
        await asked.Task;
        var closing = connection.DisposeAsync().AsTask();
        await Task.Delay(50);
        closing.IsCompleted.Should().BeFalse();
        go.SetResult();
        await closing;
        started!.Closed.Should().NotBeNull();
        await waiting;
    }

    [Fact]
    public async Task What_was_told_is_kept_for_each_agent_in_each_thread_of_each_session()
    {
        await using var connection = Idle();
        ConversationKey[] keys = [new("s1", "main", "a"), new("s2", "main", "a"), new("s1", "main", "b"), new("s1", "other", "a"), new(null, null, null)];
        var states = keys.Select(connection.Conversation).ToList();
        states.Distinct().Should().HaveCount(keys.Length);
        keys.Select(connection.Conversation).Should().Equal(states);
        states.Should().OnlyContain(s => s.Refs == connection.Refs, "a ref means the same to all of them");
    }

    [Fact]
    public async Task A_conversation_in_use_is_not_forgotten_for_the_number_of_others()
    {
        var time = new Clock();
        await using var connection = Idle(time);
        var used = connection.Conversation(new("s", "used", "a"));
        var idle = connection.Conversation(new("s", "idle", "a"));
        for (var i = 0; i < 3 * DesktopConnection.Kept; i++) connection.Conversation(new("s", $"t{i}", "a"));
        connection.Conversation(new("s", "used", "a")).Should().BeSameAs(used);

        time.Now += DesktopConnection.Idle;
        var late = connection.Conversation(new("s", "late", "a"));
        connection.Conversation(new("s", "used", "a")).Should().BeSameAs(used, "it is among the last ones used");
        connection.Conversation(new("s", "idle", "a")).Should().NotBeSameAs(idle, "it was idle, and there are many");
        connection.Conversation(new("s", "late", "a")).Should().BeSameAs(late);

        for (var i = 0; i < DesktopConnection.Most; i++) connection.Conversation(new("s", $"n{i}", "a"));
        connection.Conversation(new("s", "late", "a")).Should().NotBeSameAs(late, "there is a limit whatever is in use");
    }

    [Fact]
    public async Task The_helper_is_told_the_desktops_own_directories_and_may_read_its_own()
    {
        await using var desktop = new FakeDesktop { Folders = ["/work/it's: a, \"folder\"\n"] };
        var services = new Services(new ComputerHostOptions { HelperPath = "/opt/tools/helper" });
        var connection = await DesktopConnection.OfAsync(desktop, services, default);
        await connection.Invoking(c => c.HelperAsync()).Should().ThrowAsync<IOException>();

        var client = desktop.Clients.Should().ContainSingle().Subject;
        client.FileName.Should().Be("/opt/tools/helper");
        client.ReadablePaths.Should().Equal(Path.GetDirectoryName(Path.GetFullPath("/opt/tools/helper")));
        JsonDocument.Parse(client.Environment[DocumentScope.Variable]!).RootElement.EnumerateArray().Select(d => d.GetString())
            .Should().Equal("/home/agent", desktop.Folders[0]);
    }

    // ------------------------------------------------------------------ two agents of one runtime

    [Theory]
    [InlineData("careful", "free")]
    [InlineData("free", "careful")]
    public async Task Agents_on_one_desktop_keep_their_own_settings_whoever_comes_first(string first, string second)
    {
        await using var world = await World.StartAsync(opens: true);
        await world.RunAsync(first);
        await world.RunAsync(second);

        world.Starts.Should().Be(1, "they share one helper");
        world.Results["careful"][0].Should().Contain("One call takes 1 step", "it may take one step a call").And.NotContain("\"ok\":true");
        world.Results["free"][0].Should().Contain("\"ok\":true");
        world.Results["careful"][1].Should().Contain("app_not_declared").And.NotContain("terminal,").And.Contain("Declared apps: editor");
        world.Results["free"][1].Should().NotContain("app_not_declared");
        world.Desktop.Started.Should().Equal("terminal");
    }

    [Fact]
    public async Task A_call_id_that_a_model_uses_again_is_another_call()
    {
        await using var world = await World.StartAsync();
        var session = await world.RunAsync("free");
        var once = world.Desk.Performed.Count;
        once.Should().BePositive();
        await world.RunAsync("free", session);
        world.Desk.Performed.Should().HaveCount(2 * once);
        world.Results["free"].Should().NotContain(r => r.Contains("\"replayed\":true"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_that_runs_again_sends_its_input_once(bool breaksOff)
    {
        var again = new Again();
        await using var world = await World.StartAsync(middleware: again);
        if (breaksOff) world.Desk.OnPerform = again.First.Cancel;
        await world.RunAsync("free");

        again.Results.Should().HaveCount(2);
        if (breaksOff)
        {
            world.Desk.Performed.Should().ContainSingle("the first attempt broke off after its first step, and nothing says how far it got");
            again.Results[1].Should().BeOfType<ActResult>().Which.Error!.Code.Should().Be("replay_unknown");
            return;
        }
        world.Desk.Performed.Should().HaveCount(2, "the call has two steps");
        again.Results[0].Should().BeOfType<ActResult>().Which.Replayed.Should().NotBe(true);
        again.Results[1].Should().BeOfType<ActResult>().Which.Replayed.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, "desktop_unavailable")]
    [InlineData(false, "helper_unavailable")]
    public async Task A_start_that_was_cancelled_or_took_too_long_is_an_answer_and_does_not_end_the_run(bool desktop, string code)
    {
        await using var world = await World.StartAsync();
        Func<Exception> late = () => new TaskCanceledException("It took too long to start.");
        if (desktop) world.Desktop.OnOpen = late; else world.HelperFails = late;
        var session = await world.RunAsync("free");
        world.Results["free"].Should().ContainSingle().Which.Should().Contain(code).And.Contain("It took too long to start.");

        world.Desktop.OnOpen = world.HelperFails = null;
        await world.RunAsync("free", session);
        world.Results["free"][1].Should().Contain("\"ok\":true", "the next call tries again");
    }

    [Fact]
    public async Task What_a_thread_had_is_forgotten_with_it_or_when_it_was_long_idle()
    {
        var clock = new Clock();
        await using var world = await World.StartAsync(services: new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider());
        var told = new ConcurrentQueue<EnvironmentPartReplacedEvent>();
        using var subscription = world.Runtime.Subscribe<EnvironmentPartReplacedEvent>(told.Enqueue);
        var environment = world.Runtime.Environment!;
        var (deleted, idle, thread) = (await world.RunAsync("free"), await world.RunAsync("free"), await world.RunAsync("free"));
        environment.RememberedCount.Should().Be(3);
        await world.Runtime.DeleteSessionAsync(deleted);
        environment.RememberedCount.Should().Be(2);
        await world.Runtime.DeleteThreadAsync(thread, (await world.Runtime.SessionStore.CollectThreadDescriptorsAsync(thread)).Single().Key.ThreadId);
        environment.RememberedCount.Should().Be(1);

        clock.Now = RuntimeEnvironment.Remembered - TimeSpan.FromMinutes(1);
        var recent = await world.RunAsync("free");
        environment.RememberedCount.Should().Be(2, "a day has not passed");
        clock.Now = RuntimeEnvironment.Remembered + TimeSpan.FromHours(1);
        await world.RunAsync("free", recent);
        environment.RememberedCount.Should().Be(1);

        await world.ReplaceDesktopAsync();
        await world.RunAsync("free", idle);
        told.Should().BeEmpty("nothing says any more which desktop it had");
        await world.RunAsync("free", recent);
        told.Should().ContainSingle();
    }

    [Fact]
    public async Task Removing_an_agent_leaves_the_desktop_to_the_others()
    {
        await using var world = await World.StartAsync();
        await world.RunAsync("free");
        var helper = world.Connection.Running;
        helper.Should().NotBeNull();
        await world.Runtime.Agents.CreateAsync("guest", World.Guest());
        await world.RunAsync("guest");
        world.Results["guest"].Should().ContainSingle();
        await world.Runtime.Agents.DeleteAsync("guest");
        world.Connection.Running.Should().BeSameAs(helper);
        await world.RunAsync("careful");
        world.Starts.Should().Be(1);
    }

    [Fact]
    public async Task An_agent_is_told_once_that_its_desktop_was_replaced()
    {
        await using var world = await World.StartAsync();
        var told = new ConcurrentQueue<EnvironmentPartReplacedEvent>();
        using var subscription = world.Runtime.Subscribe<EnvironmentPartReplacedEvent>(told.Enqueue);
        var session = await world.RunAsync("free");
        told.Should().BeEmpty();

        await world.ReplaceDesktopAsync();
        await world.RunAsync("free", session);
        told.Should().ContainSingle().Which.Should().Match<EnvironmentPartReplacedEvent>(e => e.PartKind == EnvironmentPartKinds.Desktop && e.PartName == "qa");

        await world.RunAsync("free", session);
        await world.RunAsync("free");
        told.Should().ContainSingle("nothing was replaced since, and another conversation never had the old one");
        world.Starts.Should().Be(2);
    }

    [Fact]
    public async Task A_desktop_that_ends_during_a_run_ends_the_run_and_the_next_one_works()
    {
        await using var world = await World.StartAsync(opens: true);
        world.Desktop.OnStart = () =>
        {
            world.Desk.OpenOther();
            world.Desktop.Ended = true;
        };
        var run = () => world.RunAsync("free");
        (await run.Should().ThrowAsync<AgentEnvironmentException>()).Which.Code.Should().Be(EnvironmentErrorCodes.Lost);

        await world.ReplaceDesktopAsync();
        await world.RunAsync("free");
        world.Results["free"].Should().NotBeEmpty();
    }

    [Fact]
    public async Task An_app_the_desktop_does_not_have_is_refused_when_the_agent_is_added()
    {
        await using var desktop = new FakeDesktop("editor");
        var build = () => new AgentRuntimeBuilder().WithEnvironment(new FakeEnvironment(desktop))
            .AddAgent("computer", World.Agent(new ComputerHarnessConfig { Apps = ["editor", "browser"] }, new Script([], []))).BuildAsync();
        (await build.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("computer.apps names 'browser'").And.Contain("It has editor.").And.NotContain("names 'editor'");
    }

    /// <summary>A runtime with one desktop and two agents: one that may take a step a call and open the editor, and one without limits.</summary>
    private sealed class World(bool opens) : IAsyncDisposable
    {
        private static readonly object[] Two = [new { step = "press", find = new { name = "Save" } }, new { step = "press", find = new { name = "Save" } }];
        private static readonly object[] Open = [new { step = "open", app = "terminal" }];
        private readonly FakeEnvironment _environment = new(new FakeDesktop("editor", "terminal"));
        private int _starts;

        /// <summary>Why the helper does not start; null when it does.</summary>
        public Func<Exception>? HelperFails { get; set; }

        public Desk Desk { get; } = new();
        public FakeDesktop Desktop => _environment.Desktop;
        public DesktopConnection Connection { get; private set; } = null!;
        public AgentRuntime Runtime { get; private set; } = null!;
        public Dictionary<string, List<string>> Results { get; } = [];
        public int Starts => _starts;

        /// <param name="opens">Whether the agents also open an app, after their two steps.</param>
        public static async Task<World> StartAsync(bool opens = false, IAgentMiddleware? middleware = null, IServiceProvider? services = null)
        {
            var world = new World(opens);
            await world.ConnectAsync();
            var builder = new AgentRuntimeBuilder(ScriptedProvider.Composition(world.Model("guest")));
            if (middleware is not null) builder.WithMiddleware(middleware);
            if (services is not null) builder.WithServiceProvider(services);
            world.Runtime = await builder.AddSecretResolver(new Key()).WithEnvironment(world._environment)
                .AddAgent("careful", Agent(new ComputerHarnessConfig { MaxStepsPerAct = 1, Apps = ["editor"] }, world.Model("careful")))
                .AddAgent("free", Agent(new ComputerHarnessConfig(), world.Model("free")), isDefault: true)
                .BuildAsync();
            return world;
        }

        private async Task ConnectAsync()
        {
            Desktop.OnStart = Desk.OpenOther;
            Connection = await Desktop.AttachAsync((d, closing) => new ValueTask<DesktopConnection>(new DesktopConnection(async stop =>
            {
                if (HelperFails is { } fails) throw fails();
                Interlocked.Increment(ref _starts);
                var (toServer, toClient) = (new Pipe(), new Pipe());
                _ = Task.Run(() => new RemoteDesktopServer(Desk, Desk, null).RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
                return await RemoteDesktop.ConnectAsync(toClient.Reader.AsStream(), toServer.Writer.AsStream(), Soon());
            }, d.StartAppAsync)));
        }

        /// <summary>The desktop ends, and the environment has another one of the same name.</summary>
        public async Task ReplaceDesktopAsync()
        {
            var old = Desktop;
            old.Ended = true;
            _environment.Desktop = new FakeDesktop("editor", "terminal");
            await old.DisposeAsync();
            await ConnectAsync();
        }

        public static AgentConfig Agent(ComputerHarnessConfig settings, IChatClient model) => new AgentConfig { Name = "computer", MaxAgenticIterations = 8 }
            .WithToolHarness<ComputerToolHarness>(o => o.Configure(settings)).UseEnvironment(e => e.Desktop("qa")).WithChatClient(model);

        /// <summary>One that can be stored and removed: its model comes from the provider.</summary>
        public static AgentConfig Guest() => new AgentConfig { Name = "guest", MaxAgenticIterations = 8 }
            .WithToolHarness<ComputerToolHarness>().UseEnvironment(e => e.Desktop("qa")).WithProvider(ScriptedProvider.Key, "scripted-model");

        public Script Model(string agent) => new(opens ? [Two, Open] : [Two], Results[agent] = []);

        public async Task<string> RunAsync(string agent, string? session = null)
        {
            session ??= (await Runtime.CreateSessionAsync()).SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Runtime.RunAsync("Go.", session, agentId: agent, cancellationToken: timeout.Token);
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await Desktop.DisposeAsync();
        }
    }

    /// <summary>A model that opens the computer tools and calls Act with each list of steps. It numbers its calls anew in each turn.</summary>
    private sealed class Script(object[][] calls, List<string> results) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var turn = messages.Reverse().TakeWhile(m => m.Role != ChatRole.User || !m.Text.Contains("Go.")).Reverse().SelectMany(m => m.Contents).ToList();
            var answers = turn.OfType<FunctionResultContent>().Where(r => r.CallId.StartsWith("act-")).ToList();
            var next = answers.Count;
            if (next > 0 && results.Count % calls.Length == (next - 1) % calls.Length && options?.Tools?.Any(t => t.Name == "Act") == true) results.Add(JsonSerializer.Serialize(answers[^1].Result, AIJsonUtilities.DefaultOptions).Replace("\\u0022", "\"").Replace("\\\"", "\""));
            if (options?.Tools?.Any(t => t.Name == "Act") != true) yield return Call("open", nameof(ComputerToolHarness), new { });
            else if (next < calls.Length) yield return Call($"act-{next}", "Act", new { request = new { steps = calls[next] } });
            else yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.") { FinishReason = ChatFinishReason.Stop };
        }

        private static ChatResponseUpdate Call(string id, string name, object args) => new()
        {
            Contents = [new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))],
            FinishReason = ChatFinishReason.ToolCalls,
        };

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Key : HPD.Agent.Secrets.ISecretResolver
    {
        public ValueTask<HPD.Agent.Secrets.ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) => new(new HPD.Agent.Secrets.ResolvedSecret { Value = "k", Source = "test" });
    }

    /// <summary>Runs each Act call a second time, whatever became of the first, as something that retries does.</summary>
    private sealed class Again : IAgentMiddleware
    {
        public List<object?> Results { get; } = [];

        /// <summary>The time limit of the first attempt.</summary>
        public CancellationTokenSource First { get; } = new();

        public async Task<object?> WrapFunctionCallAsync(FunctionRequest request, Func<FunctionRequest, Task<object?>> handler, CancellationToken cancellationToken)
        {
            if (request.Function.Name != "Act") return await handler(request);
            try { Results.Add(await handler(request with { CancellationToken = First.Token })); }
            catch (Exception e) { Results.Add(e); }
            Results.Add(await handler(request));
            return Results[^1];
        }
    }

    private sealed class Services(object only) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == only.GetType() ? only : null;
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    private static DesktopConnection Idle(TimeProvider? time = null) => new(_ => throw new NotSupportedException(), time: time);

    private static ElementIdentity Element(string native) => new(new WindowId("w"), native, new Dictionary<string, string>());

    private static Deadline Soon() => Deadline.After(TimeSpan.FromSeconds(5));

    /// <summary>A helper over in-memory pipes whose stdout the test can close, as an exiting process would.</summary>
    private static async Task<(RemoteDesktop Desktop, System.IO.Pipelines.Pipe Out)> ExitableHelperAsync()
    {
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        _ = Task.Run(() => new RemoteDesktopServer(new RemoteTests.FakeA11y(), null, null)
            .RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
        var desktop = await RemoteDesktop.ConnectAsync(toClient.Reader.AsStream(), toServer.Writer.AsStream(), Deadline.After(TimeSpan.FromSeconds(5)));
        return (desktop, toClient);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > until) throw new TimeoutException("the condition did not hold within 5 s");
            await Task.Delay(20);
        }
    }

}
