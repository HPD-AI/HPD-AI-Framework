using HPD.Agent.Tests.Infrastructure;
using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.Core;

[UsesEnvironment(EnvironmentFeatureIds.Files)]
public sealed class WorksInEnvironmentHarness(Action during)
{
    [AIFunction]
    public string Work() { during(); return "worked"; }
}

/// <summary>A run that ends because of its environment says so with a code: whether it never started, ended, or does not answer.</summary>
public sealed class RuntimeEnvironmentFailureTests
{
    private sealed class Environment : IAgentEnvironment, IEnvironmentSession
    {
        public Func<Exception>? OnOpen { get; set; }
        public Func<Exception>? OnAccess { get; set; }
        public EnvironmentFeatures Features { get; } = new([new EnvironmentFeature(EnvironmentFeatureIds.Files)]);
        public string Id => "one";
        public EnvironmentHealth Health { get; set; } = EnvironmentHealth.Ready;

        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default) =>
            OnOpen is { } fails ? throw fails() : new(this);

        public ValueTask<IAgentEnvironmentAccess> ForAgentAsync(AgentEnvironmentSettings settings, CancellationToken cancellationToken = default) =>
            OnAccess is { } fails ? throw fails() : new(new Access());

        public ValueTask DisposeAsync() => default;

        private sealed class Access : IAgentEnvironmentAccess
        {
            public string Sandbox => "default";
            // Nothing here reads a file.
            public EnvironmentFileAccess? Files { get; } = new()
            {
                Store = null!, Paths = null!, WorkingDirectory = default, Folders = [], Content = new("content"),
            };
            public EnvironmentCommandAccess? Commands => null;
            public IAgentDesktop? Desktop => null;
            public IReadOnlyList<IAgentService> Services => [];
        }
    }

    private static async Task<AgentEnvironmentException> FailureOf(Environment environment, Action? during = null)
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Work", "call", []);
        client.EnqueueTextResponse("done");
        var agent = new AgentConfig { Name = "agent", Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() } };
        agent.WithToolHarness<WorksInEnvironmentHarness>(o => o.UseDependency<Action>(() => during?.Invoke()));
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithEnvironment(environment)
            .AddAgent("agent", agent)
            .BuildAsync();
        return await Assert.ThrowsAsync<AgentEnvironmentException>(() => runtime.RunAsync("Go.").WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatItThrowsWhileItStarts_HasACode(bool opening)
    {
        // It gave up by itself; nobody cancelled the run.
        var thrown = new TaskCanceledException("no container engine");
        var error = await FailureOf(new() { OnOpen = opening ? () => thrown : null, OnAccess = opening ? null : () => thrown });

        Assert.Equal(EnvironmentErrorCodes.StartFailed, error.Code);
        Assert.Same(thrown, error.InnerException);
        Assert.Contains("no container engine", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACodeItHas_Stays()
    {
        var error = await FailureOf(new() { OnAccess = () => new AgentEnvironmentException("out_of_licences", "All are in use.") });

        Assert.Equal("out_of_licences", error.Code);
    }

    [Fact]
    public async Task ARunThatOnlyStarts_HasLostNothing()
    {
        var error = await FailureOf(new() { OnAccess = () => new AgentEnvironmentException(EnvironmentErrorCodes.Lost, "The last one ended, and no other starts.") });

        Assert.Equal(EnvironmentErrorCodes.StartFailed, error.Code);
    }

    [Theory]
    [InlineData("ended", EnvironmentErrorCodes.Lost)]
    [InlineData("deleted", EnvironmentErrorCodes.Lost)]
    [InlineData("silent", EnvironmentErrorCodes.StartFailed)]
    public async Task ASandboxIsLostOnlyWhenItIsKnownToBeGone(string state, string code)
    {
        var environment = new Environment();
        var error = await FailureOf(environment, during: () =>
        {
            environment.OnAccess = () => state == "deleted"
                ? new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, "There is no such sandbox.") : new IOException("no answer");
            if (state == "ended")
                environment.Health = new(EnvironmentHealthState.Degraded) { Failed = [new(new(EnvironmentPartKinds.Sandbox, "default"), "out of memory")] };
        });

        Assert.Equal(code, error.Code);
    }
}
