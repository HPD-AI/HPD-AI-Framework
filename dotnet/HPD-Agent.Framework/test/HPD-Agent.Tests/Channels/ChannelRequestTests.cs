using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.ClientTools;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Events;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>Requests seen and answered through a channel, and interrupting its turns.</summary>
public sealed class ChannelRequestTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");

    // ── Prompts and answers ──────────────────────────────────────────────────

    [Fact]
    public async Task Permission_PromptsTheToolAndItsChoices_AndTheApproveChoiceAnswersIt()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Erase", "call_1", new Dictionary<string, object?>());
        client.EnqueueTextResponse("done");
        await using var runtime = await BuildWithPermissionsAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "erase it" }));
        var pending = Assert.Single(await PendingAsync(channel, 1));
        var request = Assert.IsType<PermissionRequestEvent>(pending.Snapshot.Request);
        Assert.Equal(request.RequestId, pending.RequestId);
        var prompt = Assert.IsType<ChannelRequestPrompt>(pending.Prompt);

        Assert.Equal("Erase", prompt.Title);
        Assert.True(prompt.Answerable);
        Assert.Empty(prompt.Questions);
        Assert.Equal(request.Choices.Select(static choice => choice.Id), prompt.Choices.Select(static choice => choice.Id));
        Assert.Contains(prompt.Choices, static choice => choice.Kind == ChannelRequestChoiceKind.Deny);
        var approve = prompt.Choices.First(static choice => choice.Kind == ChannelRequestChoiceKind.Approve);

        var result = await channel.RespondAsync(request.RequestId, prompt.CreateChoiceResponse(approve.Id), Ada);

        Assert.Equal(AgentRespondStatus.Accepted, result.Status);
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        Assert.Empty(channel.GetPendingRequests());
        var stored = Assert.Single((await JournalAsync(runtime, (await MainAsync(runtime, channel)))).OfType<PermissionResponseEvent>());
        Assert.Equal(approve.Id, stored.ChoiceId);
        Assert.Equal(Ada.Id, ChannelResponder.Of(stored));
        Assert.Equal(Slack.ToString(), stored.Labels![ChannelLabels.Key]);
        var reread = TestEventApplication.Codec.DeserializeEvent(TestEventApplication.Codec.Serialize(stored));
        Assert.Equal(Ada.Id, ChannelResponder.Of(Assert.IsType<PermissionResponseEvent>(reread)));
    }

    [Fact]
    public void Permission_ChoiceKindsFollowTheDecisionKinds()
    {
        var request = new PermissionRequestEvent(
            "p1", "call-1", "source", "ToolExecution", "Erase", null, null, "It deletes files.", null,
            [
                new PermissionChoice("allow", "Allow", PermissionDecisionKind.Allow),
                new PermissionChoice("deny", "Deny", PermissionDecisionKind.Deny),
                new PermissionChoice("tell", "Tell it what to do", PermissionDecisionKind.Feedback)
            ]);

        var prompt = new CoreRequestPrompter().CreatePrompt(request)!;

        Assert.Equal("Erase", prompt.Title);
        Assert.Equal("It deletes files.", prompt.Text);
        Assert.Equal(
            [ChannelRequestChoiceKind.Approve, ChannelRequestChoiceKind.Deny, ChannelRequestChoiceKind.Other],
            prompt.Choices.Select(static choice => choice.Kind));
        var response = Assert.IsType<PermissionResponseEvent>(prompt.CreateChoiceResponse("deny"));
        Assert.Equal(("p1", "source", "deny"), (response.RequestId, response.SourceName, response.ChoiceId));
        var error = Assert.Throws<ArgumentException>(() => prompt.CreateChoiceResponse("maybe"));
        Assert.Contains("allow, deny, tell", error.Message);
    }

    [Fact]
    public async Task Question_PromptsItsQuestions_AndAnswersOrADismissAnswerIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = (await MainAsync(runtime, channel));
        AgentQuestion[] questions = [new("env", "Which environment?", "Environment", [new("staging", "Staging"), new("prod", "Production")])];

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            main, new UserQuestionRequestEvent("q1", "AskUser", questions));
        var prompt = Assert.Single(await PendingAsync(channel, 1)).Prompt!;

        Assert.Equal("Question for you", prompt.Title);
        Assert.Equal(questions, prompt.Questions);
        Assert.Equal(["discuss", "dismiss"], prompt.Choices.Select(static choice => choice.Id));
        var answer = prompt.CreateAnswersResponse!([new QuestionAnswer("env", ["staging"])], QuestionOutcome.Answered);
        Assert.True((await channel.RespondAsync("q1", answer, Ada)).Accepted);
        var answered = await asked.WaitAsync(Wait);
        Assert.Equal(QuestionOutcome.Answered, answered.Outcome);
        Assert.Equal(["staging"], Assert.Single(answered.Answers).SelectedOptionIds);

        var dismissed = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            main, new UserQuestionRequestEvent("q2", "AskUser", questions));
        var second = Assert.Single(await PendingAsync(channel, 1));
        Assert.Equal("q2", second.RequestId);
        Assert.True((await channel.RespondAsync("q2", second.Prompt!.CreateChoiceResponse("dismiss"), Ada)).Accepted);
        var ended = await dismissed.WaitAsync(Wait);
        Assert.Equal(QuestionOutcome.Dismissed, ended.Outcome);
        Assert.Empty(ended.Answers);
    }

    [Fact]
    public async Task ParentQuestion_IsPromptedAsASubagentsQuestion()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = (await MainAsync(runtime, channel));
        AgentQuestion[] questions = [new("env", "Which environment?")];

        var asked = feature.Context.RequestAsync<ParentQuestionRequestEvent, QuestionResponseEvent>(
            main, new ParentQuestionRequestEvent("pq1", "Parent", main, questions));
        var prompt = Assert.Single(await PendingAsync(channel, 1)).Prompt!;

        Assert.Equal("Question from a subagent", prompt.Title);
        Assert.Equal(questions, prompt.Questions);
        var answer = prompt.CreateAnswersResponse!([new QuestionAnswer("env", [], "staging")], QuestionOutcome.Answered);
        Assert.True((await channel.RespondAsync("pq1", answer, Ada)).Accepted);
        Assert.Equal("staging", Assert.Single((await asked.WaitAsync(Wait)).Answers).CustomText);
    }

    [Fact]
    public async Task ClientTool_CanBeDeclined_AndTheResponderIsStoredWithTheOutcome()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = (await MainAsync(runtime, channel));

        var invoked = feature.Context.RequestAsync<ClientToolInvokeRequestEvent, ClientToolInvokeOutcomeEvent>(
            main, ClientToolRequest("t1", target: null));
        var prompt = Assert.Single(await PendingAsync(channel, 1)).Prompt!;

        Assert.Equal("OpenFile", prompt.Title);
        Assert.Equal("Opens a file in the editor.", prompt.Text);
        Assert.True(prompt.Answerable);
        var decline = Assert.Single(prompt.Choices);
        Assert.Equal(ChannelRequestChoiceKind.Deny, decline.Kind);
        Assert.True((await channel.RespondAsync("t1", prompt.CreateChoiceResponse(decline.Id), Ada)).Accepted);
        Assert.Equal(ClientToolInvokeOutcomeKind.Rejected, (await invoked.WaitAsync(Wait)).Outcome);

        // The outcome names no responder of its own, so the channel's participant is stored with it.
        var stored = Assert.Single((await JournalAsync(runtime, main)).OfType<ClientToolInvokeOutcomeEvent>());
        Assert.Null(stored.ResponderId);
        Assert.Equal(Ada.Id, ChannelResponder.Of(stored));
    }

    [Fact]
    public async Task ClientTool_ForANamedClient_IsShownButNotAnswerable()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = (await MainAsync(runtime, channel));
        using var withdraw = new CancellationTokenSource();

        var invoked = feature.Context.RequestAsync<ClientToolInvokeRequestEvent, ClientToolInvokeOutcomeEvent>(
            main, ClientToolRequest("t1", new ResponderTarget { ResponderId = "browser-a" }), cancellationToken: withdraw.Token);
        var prompt = Assert.Single(await PendingAsync(channel, 1)).Prompt!;

        Assert.False(prompt.Answerable);
        Assert.Empty(prompt.Choices);
        Assert.Throws<ArgumentException>(() => prompt.CreateChoiceResponse("decline"));
        await withdraw.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoked.WaitAsync(Wait));
    }

    [Fact]
    public async Task ResponseThatNamesItsResponder_KeepsIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = (await MainAsync(runtime, channel));

        var invoked = feature.Context.RequestAsync<ClientToolInvokeRequestEvent, ClientToolInvokeOutcomeEvent>(
            main, ClientToolRequest("t1", target: null));
        await PendingAsync(channel, 1);
        var outcome = new ClientToolInvokeOutcomeEvent
        {
            RequestId = "t1",
            Outcome = ClientToolInvokeOutcomeKind.Completed,
            ResponderId = "browser-a"
        };
        Assert.True((await channel.RespondAsync("t1", outcome, Ada)).Accepted);
        await invoked.WaitAsync(Wait);

        var stored = Assert.Single((await JournalAsync(runtime, main)).OfType<ClientToolInvokeOutcomeEvent>());
        Assert.Equal("browser-a", ChannelResponder.Of(stored));
        Assert.Null(stored.Labels);
    }

    [Fact]
    public async Task AddRequestPrompt_FromAFeature_IsAskedBeforeCore()
    {
        var feature = new RequestFeature { Prompter = new CustomQuestionPrompter() };
        await using var runtime = await BuildAsync(new ChannelClient(), feature);

        Assert.Equal("Custom", Prompt(runtime, new UserQuestionRequestEvent("q1", "AskUser", [new("a", "A?")])).Title);
        Assert.Equal("OpenFile", Prompt(runtime, ClientToolRequest("t1", target: null)).Title);
        Assert.Null(runtime.ChannelRegistry.CreatePrompt(new UnknownRequest("u1")));
    }

    [Fact]
    public async Task ARequestOpenedBeforeTheChannel_IsPendingWithItsPrompt_WhoseChoiceAnswersIt()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var thread = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "app")).ThreadId);
        var invoked = feature.Context.RequestAsync<ClientToolInvokeRequestEvent, ClientToolInvokeOutcomeEvent>(
            thread, ClientToolRequest("t1", target: null));
        await WaitUntilAsync(() => runtime.GetPendingRequests(session).Count == 1);

        // The adapter attaches after the request was raised, so no reader saw it as output.
        var channel = await runtime.Channels.AttachAsync(Slack, thread, new ChannelOptions());
        var pending = Assert.Single(channel.GetPendingRequests());

        Assert.Equal("t1", pending.RequestId);
        Assert.IsType<ClientToolInvokeRequestEvent>(pending.Snapshot.Request);
        var prompt = Assert.IsType<ChannelRequestPrompt>(pending.Prompt);
        Assert.Equal("OpenFile", prompt.Title);
        var decline = Assert.Single(prompt.Choices);
        Assert.True((await channel.RespondAsync(pending.RequestId, prompt.CreateChoiceResponse(decline.Id), Ada)).Accepted);
        Assert.Equal(ClientToolInvokeOutcomeKind.Rejected, (await invoked.WaitAsync(Wait)).Outcome);
        Assert.Empty(channel.GetPendingRequests());
    }

    // ── Scope ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AThreadChannel_SeesAndAnswersOnlyItsThreadsRequests()
    {
        var feature = new RequestFeature();
        await using var runtime = await BuildAsync(new ChannelClient(), feature);
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var mine = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "app")).ThreadId);
        var other = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "other")).ThreadId);
        var channel = await runtime.Channels.AttachAsync(Slack, mine, new ChannelOptions());
        using var withdraw = new CancellationTokenSource();

        var asked = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            mine, new UserQuestionRequestEvent("mine", "AskUser", [new("a", "A?")]), cancellationToken: withdraw.Token);
        var elsewhere = feature.Context.RequestAsync<UserQuestionRequestEvent, QuestionResponseEvent>(
            other, new UserQuestionRequestEvent("theirs", "AskUser", [new("a", "A?")]), cancellationToken: withdraw.Token);
        await WaitUntilAsync(() => runtime.GetPendingRequests(session).Count == 2);

        var pending = Assert.Single(channel.GetPendingRequests());
        Assert.Equal("mine", pending.RequestId);
        var dismiss = new QuestionResponseEvent("theirs", "AskUser", QuestionOutcome.Dismissed, []);
        var result = await channel.RespondAsync("theirs", dismiss, Ada);
        Assert.Equal(AgentRespondStatus.NotFound, result.Status);
        Assert.Equal(2, runtime.GetPendingRequests(session).Count);

        await withdraw.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(asked, elsewhere).WaitAsync(Wait));
    }

    [Fact]
    public async Task RespondAsync_RefusesAResponseForAnotherRequest()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await channel.RespondAsync("q1", new QuestionResponseEvent("q2", "AskUser", QuestionOutcome.Dismissed, []), Ada));

        Assert.Contains("'q2', not 'q1'", error.Message);
    }

    // ── Interrupting ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Interrupt_WithoutATarget_CancelsTheRunningTurn_AndARepeatDoesNotCancelALaterOne()
    {
        var client = new ChannelClient { Held = true };
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var first = Assert.IsType<AgentAdmission.Started>(
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "first" }));
        await client.WaitForCallsAsync(1);

        var turn = Assert.Single(channel.Runs); // taken now: the channel forgets a run that ended
        var interrupted = await channel.InterruptAsync("barge-1", reason: "caller spoke");

        Assert.Equal(new AgentInputResult.Control(AgentInputDisposition.Accepted, first.ThreadExecutionId), interrupted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(Wait));

        var second = Assert.IsType<AgentAdmission.Started>(
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "second" }));
        await client.WaitForCallsAsync(2);
        var repeat = await channel.InterruptAsync("barge-1", reason: "caller spoke");

        Assert.Equal(interrupted, repeat);
        var active = await runtime.Executions.GetActiveAsync((await MainAsync(runtime, channel)));
        Assert.True(active.IsActive);
        Assert.Equal(second.ThreadExecutionId, active.ThreadExecutionId);
        client.Release();
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
    }

    [Fact]
    public async Task Interrupt_WithATarget_CancelsThatTurnOnly()
    {
        var client = new ChannelClient { Held = true };
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var started = Assert.IsType<AgentAdmission.Started>(
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "first" }));
        await client.WaitForCallsAsync(1);

        var mismatch = await channel.InterruptAsync("barge-1", "an-earlier-turn");
        Assert.Equal(AgentInputDisposition.ActiveExecutionMismatch, mismatch.Disposition);
        Assert.True((await runtime.Executions.GetActiveAsync((await MainAsync(runtime, channel)))).IsActive);

        var turn = Assert.Single(channel.Runs); // taken now: the channel forgets a run that ended
        var cancelled = await channel.InterruptAsync("barge-2", started.ThreadExecutionId);

        Assert.Equal(new AgentInputResult.Control(AgentInputDisposition.Accepted, started.ThreadExecutionId), cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn.WaitAsync(Wait));
    }

    [Fact]
    public async Task Interrupt_WhenIdle_FindsNoActiveExecution_AndARepeatStaysSo()
    {
        var client = new ChannelClient { Held = true };
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        var idle = await channel.InterruptAsync("barge-1");
        Assert.Equal(new AgentInputResult.Control(AgentInputDisposition.NoActiveExecution, null), idle);

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        await client.WaitForCallsAsync(1);
        Assert.Equal(idle, await channel.InterruptAsync("barge-1"));
        Assert.True((await runtime.Executions.GetActiveAsync((await MainAsync(runtime, channel)))).IsActive);
        client.Release();
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
    }

    // ── Recovery ─────────────────────────────────────────────────────────────

    // Channels report a request a crash left open as RequestClosed(Abandoned): recovery must write the terminal fact.
    [Fact]
    public async Task ARequestLeftOpenByACrash_IsAbandonedWhenTheThreadIsRecovered()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var main = (await runtime.CreateSessionAsync()).Key;
        var session = main.SessionId;
        await runtime.SessionStore.AppendThreadEventsAsync(main,
        [
            new ThreadExecutionStartedEvent("lost-run", "first", DateTimeOffset.UtcNow)
            {
                SessionId = session,
                ThreadId = main.ThreadId
            },
            new UserQuestionRequestEvent("q1", "AskUser", [new("a", "A?")])
            {
                SessionId = session,
                ThreadId = main.ThreadId,
                ThreadExecutionId = "lost-run"
            }
        ]);

        await runtime.Executions.GetStateAsync(main);

        var ended = Assert.Single((await JournalAsync(runtime, main)).OfType<AgentRequestTerminatedEvent>());
        Assert.Equal(("q1", AgentRequestTerminalKind.Abandoned, "lost-run"), (ended.RequestId, ended.TerminalKind, ended.ThreadExecutionId));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static ChannelRequestPrompt Prompt(AgentRuntime runtime, Event request) =>
        runtime.ChannelRegistry.CreatePrompt((IAgentRequestEvent)request)
        ?? throw new InvalidOperationException($"No prompt for {request.GetType().Name}.");

    private static ClientToolInvokeRequestEvent ClientToolRequest(string requestId, ResponderTarget? target) =>
        new(requestId, "OpenFile", "call-1", new Dictionary<string, object?>(), AgentInvocationMode.Synchronous,
            "Opens a file in the editor.")
        {
            Target = target
        };

    private static async Task<IReadOnlyList<ChannelPendingRequest>> PendingAsync(AgentChannel channel, int count)
    {
        await WaitUntilAsync(() => channel.GetPendingRequests().Count >= count);
        return channel.GetPendingRequests();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static async Task<IReadOnlyList<AgentEvent>> JournalAsync(AgentRuntime runtime, ThreadKey thread) =>
        await runtime.SessionStore.CollectThreadEventsAsync(thread) ?? [];

    private static async Task<AgentRuntime> BuildAsync(ChannelClient client, RequestFeature? feature = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", new AgentConfig
            {
                Name = "first",
                Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
            }, isDefault: true);
        if (feature is not null)
            builder.GetOrAddFeature(() => feature);
        return await builder.BuildAsync();
    }

    private static async Task<AgentRuntime> BuildWithPermissionsAsync(FakeChatClient client)
    {
        var config = new AgentConfig { Name = "asker" };
        config.UpdateChatClientConfig(c => c with { Provider = new ProviderReference { Key = "test" } });
        config.UpdateChatClientConfig(c => c with { ModelName = "test-model" });
        config.UpdateChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat") });
        config.Functions.Add(HPDAIFunctionFactory.Create(
            async (_, _, _) => "erased",
            new HPDAIFunctionFactoryOptions
            {
                Name = "Erase",
                Description = "Erases a value",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
            }));
        return await new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(new InMemorySessionStore(TestEventApplication.Codec))
            .WithPermissions()
            .AddAgent("asker", config, isDefault: true)
            .BuildAsync();
    }

    /// <summary>Raises requests the runtime owns, and adds <see cref="Prompter"/> when set.</summary>
    private sealed class RequestFeature : IAgentRuntimeFeature
    {
        public AgentRuntimeFeatureContext Context { get; private set; } = null!;

        public IChannelRequestPrompter? Prompter { get; init; }

        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
        {
            Context = context;
            if (Prompter is not null)
                context.AddRequestPrompt(Prompter);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CustomQuestionPrompter : IChannelRequestPrompter
    {
        public ChannelRequestPrompt? CreatePrompt(IAgentRequestEvent request) => request is UserQuestionRequestEvent
            ? new ChannelRequestPrompt("Custom", null, [], [], Answerable: false)
            {
                CreateChoiceResponse = static _ => throw new NotSupportedException()
            }
            : null;
    }

    private sealed record UnknownRequest(string RequestId) : AgentEvent, IAgentRequestEvent
    {
        public string SourceName => "test";
    }

    /// <summary>Answers "ok"; while <see cref="Held"/>, every call waits for <see cref="Release"/>.</summary>
    private sealed class ChannelClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public bool Held { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult();

        public async Task WaitForCallsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (Calls < count)
                await Task.Delay(10, timeout.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Held)
                await _release.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("channel", null, "test-model") : null;

        public void Dispose() { }
    }
}
