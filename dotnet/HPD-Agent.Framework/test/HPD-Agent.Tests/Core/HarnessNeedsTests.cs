using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Infrastructure;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

namespace HPD.Agent.Tests.Core;

/// <summary>A harness is also the permission: its agent gets the service it needs, and names one only when there are several.</summary>
public sealed class HarnessNeedsTests
{
    private readonly ConcurrentQueue<string> _counted = [];
    private readonly FakeChatClient _client = new();
    private int _calls;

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

    /// <summary>A tool, the middleware beside it and the policy that is asked before it see the same environment, and its name.</summary>
    [Fact]
    public async Task EveryContext_HasTheRunsEnvironment()
    {
        var agent = new AgentConfig { Name = "looker" }.WithToolHarness<LookingToolHarness>().UseEnvironment(e => e.NoFiles());
        await using var runtime = await BuildAsync(Environment("visits"), agent, builder => builder.AddEnvironment("other", Environment("visits")).WithPermissions().WithMiddleware(new LookingMiddleware()));

        await RunAsync(runtime, tool: "Look");
        await RunAsync(runtime, new() { Name = "other" }, "Look");

        var runs = LookingToolHarness.Seen.ToArray().Chunk(3).ToArray();
        Assert.Equal(2, runs.Length);
        foreach (var run in runs)
        {
            Assert.Equal(["policy", "hook", "tool"], run.Select(static one => one.Who));
            Assert.Single(run.Select(static one => (one.Environment, one.Name, one.Id)).Distinct());
            Assert.NotNull(run[0].Environment);
            Assert.NotNull(run[0].Id);
        }

        Assert.Equal(["default", "other"], runs.Select(static run => run[0].Name));
        Assert.NotEqual(runs[0][0].Id, runs[1][0].Id);
    }

    [Fact]
    public async Task WithoutAnEnvironment_AToolIsToldSo_AndTheOthersSeeNone()
    {
        IAgentEnvironmentAccess? hook = null;
        var agent = new AgentConfig { Name = "looker" }.WithNativeFunction(HPDAIFunctionFactory.Create((_, context, _) =>
        {
            Assert.False(context.TryGetEnvironment(out _));
            Assert.Null(context.EnvironmentName);
            Assert.Null(context.EnvironmentId);
            var missing = Assert.Throws<AgentEnvironmentException>(() => context.Environment);
            _counted.Enqueue(missing.Message);
            return Task.FromResult<object?>("none");
        }, new HPDAIFunctionFactoryOptions { Name = "Look" }));
        await using var runtime = await BuildAsync(null, agent, builder => builder.WithMiddleware(new LookingMiddleware(context =>
        {
            hook = context.Environment;
            _counted.Enqueue($"hook {context.EnvironmentName ?? "none"} {context.EnvironmentId ?? "none"}");
        })));

        await RunAsync(runtime, tool: "Look");

        Assert.Null(hook);
        Assert.Equal("hook none none", _counted.First());
        Assert.StartsWith(EnvironmentErrorCodes.Missing + ": This agent has no environment.", _counted.Last(), StringComparison.Ordinal);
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

    private async Task<AgentRuntime> BuildAsync(LocalEnvironment? environment, AgentConfig agent, Action<AgentRuntimeBuilder>? configure = null)
    {
        agent.Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(_client))
            .WithEventComposition(TestEventApplication.Composition).AddAgent("counter", agent);
        if (environment is not null)
            builder.WithEnvironment(environment);
        configure?.Invoke(builder);
        return await builder.BuildAsync();
    }

    private async Task RunAsync(AgentRuntime runtime, EnvironmentSettings? run = null, string tool = "Count")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _client.EnqueueToolCall(tool, $"call-{Interlocked.Increment(ref _calls)}", []);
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
        (await context.Environment.OpenServiceAsync<HarnessNeedsTests.Counter>(cancellationToken: cancellationToken)).Count();
        return "counted";
    }
}

[UsesEnvironment("counter")]
public sealed class LookingToolHarness
{
    /// <summary>Who looked, and what it saw. One test uses it.</summary>
    internal static ConcurrentQueue<(string Who, IAgentEnvironmentAccess? Environment, string? Name, string? Id)> Seen { get; } = [];

    [AIFunction]
    [RequiresPermission(PermissionAuthority = "test.look", PermissionPolicy = typeof(LookingPolicy))]
    public string Look(FunctionExecutionContext context)
    {
        Seen.Enqueue(("tool", context.Environment, context.EnvironmentName, context.EnvironmentId));
        return "looked";
    }
}

[PermissionPolicyDefinition("test.looking-policy")]
public sealed class LookingPolicy : IPermissionPolicy
{
    public ValueTask<PermissionPolicyResult> EvaluateAsync(PreparedPermissionInput input, PermissionEvaluationContext context, CancellationToken cancellationToken)
    {
        LookingToolHarness.Seen.Enqueue(("policy", context.Environment, context.EnvironmentName, context.EnvironmentId));
        return ValueTask.FromResult(new PermissionPolicyResult { Outcome = new PermissionAllow() });
    }
}

internal sealed class LookingMiddleware(Action<HookContext>? look = null) : IAgentMiddleware
{
    public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
    {
        (look ?? (static context => LookingToolHarness.Seen.Enqueue(("hook", context.Environment, context.EnvironmentName, context.EnvironmentId))))(context);
        return Task.CompletedTask;
    }
}
