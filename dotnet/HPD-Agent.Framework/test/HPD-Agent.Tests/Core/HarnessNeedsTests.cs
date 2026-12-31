using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.Tests.Core;

/// <summary>A harness is also the permission: its agent gets the service it needs, and names one only when there are several.</summary>
public sealed class HarnessNeedsTests
{
    private readonly ConcurrentQueue<string> _counted = [];
    private readonly FakeChatClient _client = new();

    [Fact]
    public async Task AnAgent_GetsTheServiceItsHarnessNeeds_WhereItsRunWorks()
    {
        await using var runtime = await BuildAsync(Environment("visits"), Agent(), builder => builder
            .AddEnvironment("other", Environment("clicks", "default"))
            .AddEnvironment("many", Environment("a", "b")));

        await RunAsync(runtime);
        await RunAsync(runtime);
        await RunAsync(runtime, new() { Name = "other" });
        // One created later does not make it unclear for an agent that worked before.
        await runtime.Environment!.Services.CreateAsync("late", new CounterDefinition(_counted));
        await RunAsync(runtime);
        Assert.Equal(["visits 1", "visits 2", "default 1", "visits 3"], _counted);

        var many = await Assert.ThrowsAsync<AgentEnvironmentException>(() => RunAsync(runtime, new() { Name = "many" }));
        Assert.Contains("environment 'many' has a, b. Name the one it uses in 'environment.services'.", many.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARun_CanTakeItAway()
    {
        await using var runtime = await BuildAsync(Environment("visits"), Agent());

        await RunAsync(runtime, new() { Services = [] });

        Assert.Empty(_counted);
        await RunAsync(runtime);
        Assert.Equal(["visits 1"], _counted);
    }

    [Fact]
    public async Task ADefinition_NamesTheOneItUses_WhenThereAreSeveral()
    {
        await using var runtime = await BuildAsync(Environment("a", "b"), Agent().UseEnvironment(e => e.NoFiles().Services("b")));

        await RunAsync(runtime);

        Assert.Equal(["b 1"], _counted);
    }

    [Theory]
    [InlineData("a b", null, "and the runtime's environment has a, b. Name the one it uses in 'environment.services'.")]
    [InlineData("a", "", "which 'environment.services' does not give the agent. Leave 'environment.services' out, or name the one it uses: a.")]
    [InlineData("", null, "needs 'counter', which the runtime's environment does not offer.")]
    public async Task WhatIsUnclearOrMissing_IsRefusedWhenTheRuntimeIsBuilt(string has, string? uses, string why)
    {
        var agent = uses is null ? Agent() : Agent().UseEnvironment(e => e.NoFiles().Services());

        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await BuildAsync(Environment(has.Split(' ', StringSplitOptions.RemoveEmptyEntries)), agent));

        Assert.Contains(why, refused.Message, StringComparison.Ordinal);
    }

    // Without files it needs no sandbox, so this runs everywhere. That it says something about files changes nothing about services.
    private static AgentConfig Agent() => new AgentConfig { Name = "counter" }.WithToolHarness<CountingToolHarness>().UseEnvironment(e => e.NoFiles());

    private LocalEnvironment Environment(params string[] counters)
    {
        var environment = new LocalEnvironment();
        foreach (var name in counters)
            environment.Services[name] = new CounterDefinition(_counted);
        return environment;
    }

    private async Task<AgentRuntime> BuildAsync(LocalEnvironment environment, AgentConfig agent, Action<AgentRuntimeBuilder>? configure = null)
    {
        agent.Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(_client))
            .WithEventComposition(TestEventApplication.Composition).WithEnvironment(environment).AddAgent("counter", agent);
        configure?.Invoke(builder);
        return await builder.BuildAsync();
    }

    private async Task RunAsync(AgentRuntime runtime, EnvironmentSettings? run = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _client.EnqueueToolCall("Count", $"count-{_counted.Count}", []);
        _client.EnqueueTextResponse("done");
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, runConfig: run is null ? null : new() { Environment = run }, cancellationToken: timeout.Token);
    }

    public sealed class Counter(string name, ConcurrentQueue<string> counted)
    {
        private int _value;
        public void Count() => counted.Enqueue($"{name} {Interlocked.Increment(ref _value)}");
    }

    private sealed record CounterDefinition(ConcurrentQueue<string> Counted) : ServiceDefinition<Counter>
    {
        public override string? Feature => "counter";

        public override ValueTask<Counter> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) => ValueTask.FromResult(new Counter(start.Name, Counted));
    }
}

[UsesEnvironment("counter")]
public sealed class CountingToolHarness
{
    [AIFunction]
    public async Task<string> Count(FunctionExecutionContext context, CancellationToken cancellationToken)
    {
        (await context.OpenServiceAsync<HarnessNeedsTests.Counter>(cancellationToken: cancellationToken)).Count();
        return "counted";
    }
}
