using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Tests.Session;

// 038 defect 13: one engine, resolved from runtime services, serves explicit, automatic and subagent compaction.
public sealed class CompactionEngineResolutionTests
{
    [Fact]
    public async Task ExplicitCompaction_UsesTheRegisteredEngine()
    {
        var engine = new CountingEngine();
        await using var agent = await BuildAsync(engine);
        var key = (await agent.CreateSessionAsync()).Key;
        await agent.RunAsync(new UserMessagesInputEvent
        {
            SessionId = key.SessionId, ThreadId = key.ThreadId,
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        }).Completion.WaitAsync(TimeSpan.FromSeconds(20));
        engine.Reset();

        await agent.RunAsync(new CompactThreadInputEvent
        {
            SessionId = key.SessionId, ThreadId = key.ThreadId,
            Request = new ThreadCompactionRequest
            {
                Compaction = new CompactionSpecification
                {
                    Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction()
                }
            }
        }).Completion.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([CompactionOrigin.Explicit], engine.ExecuteOrigins);
    }

    [Fact]
    public async Task AutomaticCompaction_UsesTheRegisteredEngine()
    {
        var engine = new CountingEngine();
        await using var agent = await BuildAsync(engine, automatic: true);
        var key = (await agent.CreateSessionAsync()).Key;

        await agent.RunAsync(new UserMessagesInputEvent
        {
            SessionId = key.SessionId, ThreadId = key.ThreadId,
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        }).Completion.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains(CompactionOrigin.Automatic, engine.ExecuteOrigins);
    }

    [Fact]
    public async Task SubAgentContext_UsesTheRegisteredEngine()
    {
        var engine = new CountingEngine();
        await using var agent = await BuildAsync(engine);
        var key = (await agent.CreateSessionAsync()).Key;
        await agent.RunAsync(new UserMessagesInputEvent
        {
            SessionId = key.SessionId, ThreadId = key.ThreadId,
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        }).Completion.WaitAsync(TimeSpan.FromSeconds(20));
        engine.Reset();

        await (await agent.GetAgentAsync(null)).PrepareSubAgentContextAsync(
            key,
            new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() },
            default);

        Assert.Equal(1, engine.PrepareCalls);
    }

    private static async Task<AgentRuntime> BuildAsync(CountingEngine engine, bool automatic = false)
    {
        var services = new ServiceCollection().AddSingleton<IThreadCompactionEngine>(engine).BuildServiceProvider();
        var client = new FakeChatClient();
        for (var i = 0; i < 4; i++) client.EnqueueTextResponse("ok");
        return await new AgentRuntimeBuilder()
            .WithServiceProvider(services)
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("engine-resolution", new AgentConfig
            {
                Name = "engine-resolution",
                Compaction = new CompactionSettings
                {
                    Automatic = automatic
                        ? new AutomaticCompactionPolicy
                        {
                            Trigger = new TurnCountCompactionTrigger(1),
                            Compaction = new CompactionSpecification
                            {
                                Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction()
                            }
                        }
                        : null
                }
            }.WithChatClient(client))
            .BuildAsync();
    }

    private sealed class CountingEngine : IThreadCompactionEngine
    {
        private readonly ThreadCompactionEngine _inner = new();
        private readonly List<CompactionOrigin> _origins = [];
        public IReadOnlyList<CompactionOrigin> ExecuteOrigins => _origins.ToArray();
        public int PrepareCalls { get; private set; }
        public void Reset() { _origins.Clear(); PrepareCalls = 0; }

        public ValueTask<ThreadCompactionExecutionResult> ExecuteAsync(
            ThreadCompactionContext context, CompactionSpecification specification, string agentName,
            int iteration, CompactionOrigin origin, CompactionContinuation continuation,
            CancellationToken cancellationToken = default)
        {
            _origins.Add(origin);
            return _inner.ExecuteAsync(context, specification, agentName, iteration, origin, continuation, cancellationToken);
        }

        public ValueTask<PreparedThreadCompaction?> PrepareAsync(
            ThreadCompactionContext context, CompactionSpecification specification,
            CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            return _inner.PrepareAsync(context, specification, cancellationToken);
        }

        public ValueTask<ThreadCompactionCommitResult> CommitAsync(
            ThreadCompactionContext context, PreparedThreadCompaction compaction,
            CancellationToken cancellationToken = default) => _inner.CommitAsync(context, compaction, cancellationToken);
    }
}
