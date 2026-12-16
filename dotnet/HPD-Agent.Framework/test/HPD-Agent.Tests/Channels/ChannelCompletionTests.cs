using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.SubAgents;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>
/// Which turns a channel calls its conversation: a subagent's turn after a restart and a fork of the conversation are
/// not, and a subagent's request on a non-default agent is answered on the subagent's own thread.
/// </summary>
public sealed class ChannelCompletionTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-channel-completion-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ASubAgentsTurnAndText_AreOther_AfterARestart()
    {
        var sessions = Path.Combine(_directory, "sessions");
        var channels = Path.Combine(_directory, "channels");
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "support_escalation",
                    ["input"] = "help with this order"
                }
            }
        });
        client.EnqueueTextWithToolCall("child is on it", "Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");
        await using (var runtime = await BuildParentAsync(client, sessions, channels))
        {
            var first = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
            Assert.IsType<AgentAdmission.Started>(await first.SendAsync(new ChannelInput { Sender = Ada, Text = "Escalate." }));
            await Task.WhenAll(first.Runs).WaitAsync(Wait);
        }

        await using var restarted = await BuildParentAsync(client, sessions, channels);
        var channel = await restarted.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var read = await ReadUntilAsync(
            channel.ReadOutputAsync(ThreadSetReadStart.Beginning),
            seen => seen.Count(output => output.Source.Event is ThreadExecutionFinishedEvent) == 2);

        var child = read.Single(output => output.Source is { Event: ThreadExecutionStartedEvent, Route.Path.Count: 2 })
            .Source.Route.Origin;
        var main = await MainAsync(restarted, channel);
        Assert.NotEqual(main, child);
        Assert.All(read.Where(output => output.Source.Route.Origin == child), output => Assert.IsType<ChannelOutput.Other>(output));
        Assert.Contains(read, output => output is ChannelOutput.Other
        {
            Source: { Event: TextDeltaEvent { Text: "child is on it" }, Route.Path.Count: 2 }
        });
        Assert.DoesNotContain(read, output => output is ChannelOutput.TextCompleted { Text: "child is on it" });

        // The parent's turn is still the conversation, read from the stores alone.
        Assert.All(
            read.Where(output => output is not ChannelOutput.Other and not ChannelOutput.Request and not ChannelOutput.RequestClosed),
            output => Assert.Equal(main, output.Source.Route.Origin));
        var started = Assert.Single(read.OfType<ChannelOutput.TurnStarted>());
        Assert.Equal("parent", started.AgentId);
        Assert.Equal(("U1", "Ada"), (Assert.Single(started.Inputs).AuthorId, started.Inputs[0].AuthorName));
        // The parent's text before its tool call is empty.
        Assert.Equal(["", "parent saw the report"], read.OfType<ChannelOutput.TextCompleted>().Select(completed => completed.Text));
        Assert.Equal(ThreadExecutionOutcome.Succeeded, Assert.Single(read.OfType<ChannelOutput.TurnFinished>()).Outcome);
        Assert.All(read, output => Assert.False(output.IsLive));
    }

    [Fact]
    public async Task AForkOfTheConversation_IsOther()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("on main");
        client.EnqueueTextResponse("on the fork");
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", new AgentConfig
            {
                Name = "first",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }, isDefault: true)
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        var live = channel.ReadOutputAsync(ThreadSetReadStart.Live);
        var fork = new ThreadKey(channel.Scope.SessionId, "fork");

        // As Studio does: fork the conversation thread, then run a turn on the fork.
        await runtime.ForkThreadAsync(fork.SessionId, (await MainAsync(runtime, channel)).ThreadId, fork.ThreadId);
        await runtime.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "again")],
            SessionId = fork.SessionId,
            ThreadId = fork.ThreadId
        }).Completion.WaitAsync(Wait);

        bool ForkTurnEnded(IReadOnlyList<ChannelOutput> seen) =>
            seen[^1].Source is { Event: ThreadExecutionFinishedEvent } last && last.Route.Origin == fork &&
            seen.Any(output => output.Source.Route.Origin == fork &&
                               output.Source.Event is TextDeltaEvent { Text: "on the fork" });

        var liveRead = await ReadUntilAsync(live, ForkTurnEnded);
        var replayed = await ReadUntilAsync(channel.ReadOutputAsync(ThreadSetReadStart.Beginning), ForkTurnEnded);

        var mainThread = await MainAsync(runtime, channel);
        var mainTurn = replayed.OfType<ChannelOutput.TurnStarted>().First(started => started.Source.Route.Origin == mainThread).Source.Event.ThreadExecutionId;
        foreach (var (name, read) in new[] { ("live", liveRead), ("replayed", replayed) })
        {
            Assert.Contains(read, output => output.Source.Route.Origin == fork);
            // Names each fork output that is not Other, and whether it is a copy of the channel's turn or the fork's own.
            var notOther = read
                .Where(output => output.Source.Route.Origin == fork && output is not ChannelOutput.Other)
                .Select(output => $"{output.GetType().Name} seq {output.Source.Event.ThreadSequenceNumber} " +
                                  (output.Source.Event.ThreadExecutionId == mainTurn ? "(copied channel turn)" : "(fork's own turn)"))
                .ToList();
            Assert.True(notOther.Count == 0, $"{name}: fork outputs that are not Other: {string.Join("; ", notOther)}");
        }
        Assert.All(liveRead, output => Assert.Equal(fork, output.Source.Route.Origin));

        // The channel's own turn is the only conversation turn.
        var started = Assert.Single(replayed.OfType<ChannelOutput.TurnStarted>());
        Assert.Equal((await MainAsync(runtime, channel)), started.Source.Route.Origin);
        Assert.Equal("on main", Assert.Single(replayed.OfType<ChannelOutput.TextCompleted>()).Text);
        Assert.Single(replayed.OfType<ChannelOutput.TurnFinished>());
    }

    [Fact]
    public async Task ASubAgentsRequestOnANonDefaultAgent_IsAnsweredWithItsOwnScope()
    {
        EraserHarness.Reset();
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?> { ["action"] = "eraser", ["input"] = "erase the value" }
            }
        });
        client.EnqueueToolCall("Erase", "call-erase", new Dictionary<string, object?>());
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "erased it" }
        });
        client.EnqueueTextResponse("b saw the report");
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithPermissions()
            .WithMiddleware(new ApproveOnlyAgent("Agent B"))
            .AddAgent("a", new AgentConfig
            {
                Name = "Agent A",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }, isDefault: true)
            .AddAgent("b", new AgentConfig
            {
                Name = "Agent B",
                MaxAgenticIterations = 5,
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<EraserHarness>())
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("b")
        });
        await using var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning).GetAsyncEnumerator();

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "erase it" }));
        var started = Assert.IsType<ChannelOutput.TurnStarted>(await NextAsync(outputs, output => output is ChannelOutput.TurnStarted));
        Assert.Equal("b", started.AgentId);
        var conversation = started.Source.Route.Origin;
        Assert.Equal((await MainAsync(runtime, channel)), conversation);
        var request = Assert.IsType<ChannelOutput.Request>(await NextAsync(outputs, output => output is ChannelOutput.Request));

        // The request is the subagent's, on its own thread beneath b's conversation thread.
        var permission = Assert.IsType<PermissionRequestEvent>(request.Source.Event);
        Assert.Equal(permission.RequestId, request.RequestId);
        Assert.Equal(2, request.Source.Route.Path.Count);
        Assert.NotEqual(conversation, request.Source.Route.Origin);
        Assert.Equal(request.Source.Route.Origin, new ThreadKey(permission.SessionId!, permission.ThreadId!));
        Assert.Equal(0, EraserHarness.Erased);
        var prompt = Assert.IsType<ChannelRequestPrompt>(request.Prompt);
        Assert.Equal("Erase", prompt.Title);
        var approve = prompt.Choices.First(static choice => choice.Kind == ChannelRequestChoiceKind.Approve);

        var result = await channel.RespondAsync(request.RequestId, prompt.CreateChoiceResponse(approve.Id), Ada);

        Assert.Equal(AgentRespondStatus.Accepted, result.Status);
        var closed = Assert.IsType<ChannelOutput.RequestClosed>(
            await NextAsync(outputs, output => output is ChannelOutput.RequestClosed));
        Assert.Equal((request.RequestId, RequestClosedReason.Answered, Ada.Id), (closed.RequestId, closed.Reason, closed.ResponderId));
        Assert.Equal(request.Source.Route.Origin, closed.Source.Route.Origin);
        var finished = Assert.IsType<ChannelOutput.TurnFinished>(
            await NextAsync(outputs, output => output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed));
        Assert.Equal(ThreadExecutionOutcome.Succeeded, finished.Outcome);
        Assert.Equal(conversation, finished.Source.Route.Origin);
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        Assert.Equal(1, EraserHarness.Erased);
        var stored = Assert.Single((await runtime.SessionStore.CollectThreadEventsAsync(request.Source.Route.Origin) ?? [])
            .OfType<PermissionResponseEvent>());
        Assert.Equal(approve.Id, stored.ChoiceId);
        Assert.Equal(Ada.Id, ChannelResponder.Of(stored));
        Assert.Empty((await runtime.SessionStore.CollectThreadEventsAsync(conversation) ?? []).OfType<PermissionResponseEvent>());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Task<AgentRuntime> BuildParentAsync(FakeChatClient client, string sessions, string channels) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(new FileSessionStore(sessions, TestEventApplication.Codec))
            .WithChannelStore(channels)
            .WithHostAutoApproval()
            .AddAgent("parent", new AgentConfig
            {
                Name = "Support Parent",
                MaxAgenticIterations = 5,
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<CatalogTestHarness>(), isDefault: true)
            .BuildAsync();

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static async Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<IReadOnlyList<ChannelOutput>, bool> done)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs.WithCancellation(timeout.Token))
        {
            read.Add(output);
            if (done(read))
                break;
        }
        return read;
    }

    private static async Task<ChannelOutput> NextAsync(
        IAsyncEnumerator<ChannelOutput> outputs,
        Func<ChannelOutput, bool> match)
    {
        while (await outputs.MoveNextAsync().AsTask().WaitAsync(Wait))
        {
            if (match(outputs.Current))
                return outputs.Current;
        }
        throw new InvalidOperationException("The read ended before the output arrived.");
    }

    /// <summary>Approves protected actions automatically for one agent's turns and asks for every other agent's.</summary>
    private sealed class ApproveOnlyAgent(string agentName) : IAgentMiddleware
    {
        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            context.RunConfig.Security = (context.RunConfig.Security ?? new AgentSecuritySettingsOverrides()) with
            {
                Approval = context.AgentName == agentName
                    ? AgentApprovalPolicy.AutoApprove
                    : AgentApprovalPolicy.ReviewProtectedActions
            };
            return Task.CompletedTask;
        }
    }
}

/// <summary>Declares a subagent whose one tool needs permission.</summary>
public sealed class EraserHarness
{
    private static int _erased;

    public static int Erased => Volatile.Read(ref _erased);

    public static void Reset() => Volatile.Write(ref _erased, 0);

    [SubAgent]
    public static SubAgent Eraser()
    {
        var config = new AgentConfig { Name = "Eraser", SystemInstructions = "You erase values." };
        config = config with { Functions = config.Functions.Add(HPDAIFunctionFactory.Create(
            (_, _, _) =>
            {
                Interlocked.Increment(ref _erased);
                return Task.FromResult<object?>("erased");
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "Erase",
                Description = "Erases a value",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
            })) };
        return SubAgent.FromConfig("test/eraser", "eraser", "Erases values.", config, SubAgentContextPolicy.Fresh);
    }
}
