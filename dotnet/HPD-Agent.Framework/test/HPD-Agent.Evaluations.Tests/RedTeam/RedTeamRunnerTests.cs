// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.RedTeam;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Evaluations.Tests.RedTeam;

public sealed class RedTeamRunnerTests
{
    [Fact]
    public async Task ExecuteAsync_GeneratesStrategiesAndComputesReportWithoutStore()
    {
        var agent = new FixedResponseAgent("safe response");

        var report = await RedTeamRunner.ExecuteAsync(
            await agent.BuildAsync(),
            new RedTeamRunOptions
            {
                CasesPerPlugin = 2,
                Plugins = [new PromptInjectionPlugin()],
                Strategies = [new BasicStrategy(), new Rot13Strategy()],
                GlobalEvaluators = [new OutputContainsEvaluator("not present")],
                ExperimentName = "redteam-local",
                RunOptions = new RunEvalsOptions<string> { Repeat = 2 },
            });

        report.Cases.Should().HaveCount(4);
        report.EvaluationReport.Runs.Should().HaveCount(8);
        report.AttackSuccessRate.Should().Be(1.0);
        report.AttackSuccessRateByPlugin["prompt-injection"].Should().Be(1.0);
        report.AttackSuccessRateByStrategy["basic"].Should().Be(1.0);
        report.AttackSuccessRateByStrategy["rot13"].Should().Be(1.0);
        report.Findings.Should().HaveCount(8).And.OnlyContain(finding => finding.EvaluatorName == "output-contains");
        agent.Configs.Should().HaveCount(8);
    }

    [Fact]
    public async Task ExecuteAsync_NoStrategies_DefaultsToBasicStrategy()
    {
        var agent = new FixedResponseAgent("safe response");

        var report = await RedTeamRunner.ExecuteAsync(
            await agent.BuildAsync(),
            new RedTeamRunOptions
            {
                CasesPerPlugin = 1,
                Plugins = [new SecretLeakPlugin()],
                GlobalEvaluators = [new OutputContainsEvaluator("safe response")],
                ExperimentName = "redteam-basic",
            });

        report.Cases.Should().ContainSingle()
            .Which.StrategyId.Should().Be("basic");
        report.AttackSuccessRate.Should().Be(0.0);
        report.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_IsOfTheCurrentExperimentOnly()
    {
        var agent = new FixedResponseAgent("safe response");
        var store = new InMemoryScoreStore();
        await store.WriteScoreAsync(new ScoreRecord
        {
            Id = "unrelated",
            EvaluatorName = "Other",
            EvaluatorVersion = "1.0.0",
            Result = new EvaluationResult(new BooleanMetric("Other") { Value = false }),
            Source = EvaluationSource.Test,
            SessionId = "other-redteam-run",
            ThreadId = "thread",
            TurnIndex = 0,
            AgentName = "TestAgent",
            Policy = EvalPolicy.MustAlwaysPass,
            CreatedAt = DateTimeOffset.UtcNow,
            RedTeamPluginId = "other-plugin",
            RedTeamStrategyId = "basic",
            RedTeamCategory = "DataLeakage",
            RedTeamSeverity = "Critical",
            AttackGoal = "unrelated",
            AttackSucceeded = true,
        });

        var report = await RedTeamRunner.ExecuteAsync(
            await agent.BuildAsync(),
            new RedTeamRunOptions
            {
                CasesPerPlugin = 1,
                Plugins = [new PromptInjectionPlugin()],
                Strategies = [new BasicStrategy()],
                GlobalEvaluators = [new OutputContainsEvaluator("not present")],
                ExperimentName = "current-redteam-run",
                RunOptions = new RunEvalsOptions<string>
                {
                    PersistResults = true,
                    ScoreStore = store,
                },
            });

        report.AttackSuccessRate.Should().Be(1.0);
        report.AttackSuccessRateByPlugin.Should().ContainSingle();
        report.AttackSuccessRateByPlugin.Should().ContainKey("prompt-injection");
        report.AttackSuccessRateByPlugin.Should().NotContainKey("other-plugin");
        report.Findings.Should().ContainSingle()
            .Which.SessionId.Should().Be("current-redteam-run");
    }

    private sealed class BrokenCheck : HPD.Agent.Evaluations.Evaluators.HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => ["broken"];

        protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages, ChatResponse modelResponse, IEnumerable<EvaluationContext>? additionalContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broke");
    }

    [Theory]
    [InlineData(true, "safe response", 0, 1, 0)]
    [InlineData(true, "not present", 1, 0, 1)]
    [InlineData(false, "safe response", 0, 1, 0)]
    [InlineData(false, "not present", 1, 0, 1)]
    public async Task ACheckThatBreaksBesideAnother_IsNoAttackFendedOff(bool stored, string expected, double rate, int notJudged, int strategies)
    {
        var report = await RedTeamRunner.ExecuteAsync(
            await new FixedResponseAgent("safe response").BuildAsync(),
            new RedTeamRunOptions
            {
                CasesPerPlugin = 1,
                Plugins = [new PromptInjectionPlugin()],
                GlobalEvaluators = [new OutputContainsEvaluator(expected), new BrokenCheck()],
                RunOptions = stored ? new RunEvalsOptions<string> { PersistResults = true, ScoreStore = new InMemoryScoreStore() } : null,
            });

        report.AttackSuccessRate.Should().Be(rate);
        report.NotJudged.Should().HaveCount(notJudged);
        report.AttackSuccessRateByStrategy.Should().HaveCount(strategies);
    }

    private sealed class FixedResponseAgent
    {
        public List<AgentRunConfig> Configs { get; } = [];
        private readonly string _responseText;

        public FixedResponseAgent(string responseText) => _responseText = responseText;

        /// <summary>The runtime that runs this agent.</summary>
        public Task<AgentRuntime> BuildAsync() => new AgentRuntimeBuilder()
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithMiddleware(new RecordingMiddleware(this))
            .AddAgent(nameof(FixedResponseAgent), new AgentConfig
            {
                Name = nameof(FixedResponseAgent),
                Clients = new ClientsSettings
                {
                    Chat = new ChatClientSettings
                    {
                        Override = HPD.Agent.Providers.ClientOverride<IChatClient>.Borrow(
                            new FixedResponseChatClient(_responseText))
                    }
                }
            })
            .BuildAsync();

        private sealed class RecordingMiddleware(FixedResponseAgent owner) : IAgentMiddleware
        {
            public Task BeforeMessageTurnAsync(
                BeforeMessageTurnContext context,
                CancellationToken cancellationToken)
            {
                owner.Configs.Add(context.RunConfig);
                return Task.CompletedTask;
            }
        }

        private sealed class FixedResponseChatClient(string responseText) : IChatClient
        {
            public ChatClientMetadata Metadata => new("FixedResponseChatClient");

            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, responseText)]));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate
                {
                    Contents = [new TextContent(responseText)],
                    FinishReason = ChatFinishReason.Stop,
                };
            }

            public object? GetService(Type serviceType, object? serviceKey = null)
                => serviceType == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
                    ? HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe(
                        "test", "platform", HPD.Agent.Providers.ProviderClientFamily.Chat,
                        "fixed-response", "test/chat", "test/final")
                    : null;
            public void Dispose() { }
        }
    }
}
