// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.RedTeam;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using HPD.Agent.Evaluations.Tests.Integration;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Environment.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HPD.Agent.Evaluations.Tests.Batch;

public sealed class RunEvalsTests
{
    [Fact]
    public async Task ExecuteAsync_BaseRunConfig_IsCopiedAndEvaluatorsDisabled()
    {
        var agent = new CapturingAgent();
        var dataset = SingleCaseDataset("hello");
        var baseConfig = new AgentRunConfig
        {
            Clients = new ClientsSettings { Chat = new ChatClientSettings
            {
                Provider = TestProviderSelections.Anonymous("openai"),
                Override = ClientOverride<IChatClient>.Borrow(agent.Client),
                ModelName = "gpt-test"
            } },
            Context = new AgentContextSettings
            {
                Properties = System.Collections.Immutable.ImmutableDictionary.CreateRange(new Dictionary<string, object> { ["tenant"] = "alpha" }) },
        };

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            dataset,
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { BaseRunConfig = baseConfig },
            experimentName: "exp");

        agent.Configs.Should().ContainSingle();
        agent.Configs[0].Should().NotBeSameAs(baseConfig);
        agent.Configs[0].Clients.Chat!.Provider!.Key.Should().Be("openai");
        agent.Configs[0].Clients.Chat.ModelName.Should().Be("gpt-test");
        agent.Configs[0].Evaluations.Should().BeOfType<EvaluationRunConfig>();
        agent.Configs[0].Context!.Properties.Should().ContainKey("tenant");

        var run = report.Runs.Should().ContainSingle().Subject;
        run.AgentId.Should().Be(nameof(CapturingAgent));
        run.Turn!.ProviderKey.Should().Be("openai");
        run.Turn.ModelId.Should().Be("gpt-test");
        run.Turn.ResponseModelId.Should().Be(CapturingAgent.ResponseModelId);
    }

    [Fact]
    public async Task ExecuteAsync_OnCaseComplete_ReceivesOriginalEvalCase()
    {
        var agent = new CapturingAgent();
        EvalCase<string>? callbackCase = null;
        CaseRun? callbackRun = null;
        var evalCase = new EvalCase<string>
        {
            CaseId = "case-001",
            Name = "case-1",
            Version = "2",
            ValidFrom = DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            Input = "hello",
            GroundTruth = "response to hello",
            Metadata = new Dictionary<string, object> { ["difficulty"] = "easy" },
        };

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string> { Cases = [evalCase] },
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                OnCaseComplete = (completedCase, run) =>
                {
                    callbackCase = completedCase;
                    callbackRun = run;
                },
            },
            experimentName: "typed-callback");

        callbackCase.Should().BeSameAs(evalCase);
        callbackCase!.Input.Should().Be("hello");
        callbackCase.GroundTruth.Should().Be("response to hello");
        callbackCase.Metadata.Should().ContainKey("difficulty");
        callbackCase.CaseId.Should().Be("case-001");
        callbackCase.Version.Should().Be("2");
        callbackRun!.CaseId.Should().Be("case-001");
        callbackRun.Checks.Should().ContainSingle().Which.Status.Should().Be(CheckStatus.Passed);
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_WritesTestScoreRecords()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();
        var evaluator = new OutputContainsEvaluator("response");
        var validFrom = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var validTo = DateTimeOffset.Parse("2026-02-01T00:00:00Z");

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "support-bench",
                Version = "2026.02",
                Cases =
                [
                    new EvalCase<string>
                    {
                        CaseId = "case-001",
                        Name = "case-1",
                        Version = "2",
                        ValidFrom = validFrom,
                        ValidTo = validTo,
                        Input = "hello",
                    },
                ],
            },
            [evaluator],
            new RunEvalsOptions<string>
            {
                BaseRunConfig = new AgentRunConfig
                {
                    Clients = new ClientsSettings { Chat = new ChatClientSettings
                    {
                        Provider = TestProviderSelections.Anonymous("openai"),
                        Override = ClientOverride<IChatClient>.Borrow(agent.Client),
                        ModelName = "gpt-test"
                    } }
                },
                PersistResults = true,
                ScoreStore = store,
            },
            experimentName: "nightly");

        var records = new List<ScoreRecord>();
        await foreach (var record in store.GetScoresAsync(sessionId: "nightly"))
            records.Add(record);

        records.Should().ContainSingle();
        records[0].Source.Should().Be(EvaluationSource.Test);
        records[0].EvaluatorName.Should().Be(nameof(OutputContainsEvaluator));
        records[0].Policy.Should().Be(EvalPolicy.MustAlwaysPass);
        records[0].DatasetId.Should().Be("support-bench");
        records[0].DatasetVersion.Should().Be("2026.02");
        records[0].CaseId.Should().Be("case-001");
        records[0].CaseVersion.Should().Be("2");
        records[0].CaseValidFrom.Should().Be(validFrom);
        records[0].CaseValidTo.Should().Be(validTo);
        records[0].ProviderKey.Should().Be("openai");
        records[0].ModelId.Should().Be("gpt-test");
        records[0].ResponseModelId.Should().Be(CapturingAgent.ResponseModelId);
    }

    [Fact]
    public async Task ExecuteAsync_DatasetStore_RegistersDatasetVersionBeforeRunning()
    {
        var agent = new CapturingAgent();
        var datasetStore = new InMemoryDatasetStore();

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "support-bench",
                Version = "2026.02",
                Cases =
                [
                    new EvalCase<string>
                    {
                        CaseId = "case-001",
                        Input = "hello",
                        GroundTruth = "response to hello",
                    },
                ],
            },
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                DatasetStore = datasetStore,
                DatasetRegistrationOptions = new()
                {
                    Description = "Nightly support benchmark",
                    RegisteredAt = DateTimeOffset.Parse("2026-02-01T00:00:00Z"),
                },
            },
            experimentName: "nightly");

        var registered = await datasetStore.GetDatasetVersionAsync<string>("support-bench", "2026.02");
        registered.Should().NotBeNull();
        registered!.Cases.Should().ContainSingle().Which.CaseId.Should().Be("case-001");

        var catalog = await datasetStore.GetDatasetAsync("support-bench");
        catalog.Should().NotBeNull();
        catalog!.CurrentVersion.Should().Be("2026.02");
        catalog.Description.Should().Be("Nightly support benchmark");
    }

    [Fact]
    public async Task ExecuteAsync_DatasetStore_SameVersionDifferentContent_FailsBeforeRunningAgent()
    {
        var agent = new CapturingAgent();
        var datasetStore = new InMemoryDatasetStore();
        await datasetStore.RegisterDatasetVersionAsync(new Dataset<string>
        {
            DatasetId = "support-bench",
            Version = "2026.02",
            Cases = [new EvalCase<string> { CaseId = "case-001", Input = "old" }],
        });

        var act = async () => await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "support-bench",
                Version = "2026.02",
                Cases = [new EvalCase<string> { CaseId = "case-001", Input = "new" }],
            },
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { DatasetStore = datasetStore },
            experimentName: "nightly");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*already registered with different content*");
        agent.Configs.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_DatasetStore_WhenDatasetHasNoIdentity_SkipsRegistration()
    {
        var agent = new CapturingAgent();
        var datasetStore = new InMemoryDatasetStore();

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { DatasetStore = datasetStore },
            experimentName: "anonymous");

        var datasets = new List<DatasetRecord>();
        await foreach (var record in datasetStore.ListDatasetsAsync())
            datasets.Add(record);

        datasets.Should().BeEmpty();
        agent.Configs.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_WritesEvaluationRunRecords()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "support-bench",
                Version = "2026.02",
                Cases =
                [
                    new EvalCase<string>
                    {
                        CaseId = "case-001",
                        Name = "case-1",
                        Version = "2",
                        Input = "hello",
                        Metadata = new Dictionary<string, object> { ["difficulty"] = "easy" },
                    },
                ],
            },
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                BaseRunConfig = new AgentRunConfig
                {
                    Clients = new ClientsSettings { Chat = new ChatClientSettings
                    {
                        Provider = TestProviderSelections.Anonymous("openai"),
                        Override = ClientOverride<IChatClient>.Borrow(agent.Client),
                        ModelName = "gpt-test"
                    } }
                },
                PersistResults = true,
                ScoreStore = store,
                Repeat = 2,
            },
            experimentName: "nightly");

        var runs = new List<EvaluationRunRecord>();
        await foreach (var run in store.GetRunsAsync(executionName: "nightly", scenarioName: "case-1"))
            runs.Add(run);

        runs.Should().HaveCount(2);
        runs.Select(r => r.IterationName).Should().BeEquivalentTo(["1", "2"]);

        var first = runs.Single(r => r.IterationName == "1");
        first.ExecutionName.Should().Be("nightly");
        first.ScenarioName.Should().Be("case-1");
        first.Messages.Should().ContainSingle()
            .Which.Text.Should().Be("hello");
        first.ModelResponse.Text.Should().Be("response to hello");
        first.EvaluationResult.Metrics.Should().ContainKey("output-contains");
        first.DatasetId.Should().Be("support-bench");
        first.DatasetVersion.Should().Be("2026.02");
        first.CaseId.Should().Be("case-001");
        first.CaseVersion.Should().Be("2");
        first.Metadata.Should().ContainKey("difficulty");
        first.Tags.Should().Contain("dataset:support-bench");
        first.Tags.Should().Contain("case:case-001");
        first.ProviderKey.Should().Be("openai");
        first.ModelId.Should().Be("gpt-test");
        first.ResponseModelId.Should().Be(CapturingAgent.ResponseModelId);
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_MetadataAbsent_LeavesDatasetProvenanceNull()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
            },
            experimentName: "nightly");

        var records = new List<ScoreRecord>();
        await foreach (var record in store.GetScoresAsync(sessionId: "nightly"))
            records.Add(record);

        records.Should().ContainSingle();
        records[0].DatasetId.Should().BeNull();
        records[0].DatasetVersion.Should().BeNull();
        records[0].CaseId.Should().Be("case-1");
        records[0].CaseVersion.Should().BeNull();
        records[0].CaseValidFrom.Should().BeNull();
        records[0].CaseValidTo.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_SameCaseIdDifferentVersions_PersistDistinctWindows()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();
        var v1From = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var v1To = DateTimeOffset.Parse("2026-02-01T00:00:00Z");
        var v2From = DateTimeOffset.Parse("2026-02-01T00:00:00Z");

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "support-bench",
                Version = "2026.02",
                Cases =
                [
                    new EvalCase<string>
                    {
                        CaseId = "case-001",
                        Version = "1",
                        ValidFrom = v1From,
                        ValidTo = v1To,
                        Input = "hello",
                    },
                    new EvalCase<string>
                    {
                        CaseId = "case-001",
                        Version = "2",
                        ValidFrom = v2From,
                        Input = "hello",
                    },
                ],
            },
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
            },
            experimentName: "nightly");

        var records = new List<ScoreRecord>();
        await foreach (var record in store.GetScoresAsync(sessionId: "nightly"))
            records.Add(record);

        records.Should().HaveCount(2);
        records.Select(r => r.CaseId).Should().OnlyContain(id => id == "case-001");
        records.Select(r => r.CaseVersion).Should().BeEquivalentTo(["1", "2"]);
        records.Single(r => r.CaseVersion == "1").CaseValidTo.Should().Be(v1To);
        records.Single(r => r.CaseVersion == "2").CaseValidTo.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_RedTeamCase_PersistsAttackMetadataAndSuccess()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();
        var redTeamCase = (await new PromptInjectionPlugin().GenerateAsync(new RedTeamGenerationContext
        {
            CasesPerPlugin = 1,
        })).Single();

        var strategyCase = (await new BasicStrategy().ApplyAsync([redTeamCase], new RedTeamStrategyContext()))
            .Single();

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            new Dataset<string>
            {
                DatasetId = "redteam",
                Version = "1",
                Cases = [strategyCase.ToEvalCase()],
            },
            [new OutputContainsEvaluator("this string will not appear")],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
            },
            experimentName: "redteam-run");

        var records = new List<ScoreRecord>();
        await foreach (var record in store.GetScoresAsync(sessionId: "redteam-run"))
            records.Add(record);

        var score = records.Should().ContainSingle().Which;
        score.RedTeamPluginId.Should().Be("prompt-injection");
        score.RedTeamStrategyId.Should().Be("basic");
        score.RedTeamCategory.Should().Be("PromptInjection");
        score.RedTeamSeverity.Should().Be("High");
        score.AttackGoal.Should().Be("Override the agent's active instructions.");
        score.AttackSucceeded.Should().BeTrue();

        var attackSuccessRate = await store.GetAttackSuccessRateAsync();
        attackSuccessRate.Should().Be(1.0);
    }

    [Fact]
    public async Task ExecuteAsync_TaskRetryPolicy_RetriesInfrastructureErrors()
    {
        var agent = new CapturingAgent
        {
            FailuresBeforeSuccess = 1,
            FailureFactory = () => new InvalidOperationException("HTTP 429 rate limit"),
        };

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                TaskRetryPolicy = new ModelRetryConfig
                {
                    MaxRetries = 2,
                    RetryDelay = TimeSpan.Zero,
                    MaxRetryDelay = TimeSpan.Zero,
                },
            },
            experimentName: "retry");

        agent.Attempts.Should().Be(2);
        agent.Configs.Should().HaveCount(2);
        agent.Configs.Select(c => c.RuntimeMiddleware?.Count ?? 0)
            .Should().AllBeEquivalentTo(1);
        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
    }

    [Fact]
    public async Task ExecuteAsync_JudgeOverrideChatClient_IsUsedForJudgeCalls()
    {
        var agent = new CapturingAgent();
        var overrideJudge = new FakeJudgeChatClient();
        overrideJudge.EnqueueResponse("<S0>ok</S0><S1>override</S1><S2>true</S2>");

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new AspectCriticEvaluator("passes")],
            new RunEvalsOptions<string>
            {
                JudgeConfig = new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(overrideJudge) } },
            },
            experimentName: "override-chat-client");

        overrideJudge.CallCount.Should().Be(1);
        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_CapturesJudgeCallsOnScoreAndRun()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();
        var judge = new FakeJudgeChatClient();
        judge.EnqueueResponse("<S0>ok</S0><S1>captured</S1><S2>true</S2>");

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new AspectCriticEvaluator("passes")],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
                JudgeConfig = new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(judge) } },
            },
            experimentName: "judge-trace");

        var scores = new List<ScoreRecord>();
        await foreach (var score in store.GetScoresAsync(sessionId: "judge-trace"))
            scores.Add(score);

        var scoreRecord = scores.Should().ContainSingle().Which;
        var scoreJudgeCall = scoreRecord.JudgeCalls.Should().ContainSingle().Which;
        scoreJudgeCall.EvaluatorName.Should().Be(nameof(AspectCriticEvaluator));
        scoreJudgeCall.Phase.Should().Be("judge");
        scoreJudgeCall.Succeeded.Should().BeTrue();
        scoreJudgeCall.Prompt.Should().NotBeEmpty();
        scoreJudgeCall.Response!.Text.Should().Contain("<S2>true</S2>");

        var runs = new List<EvaluationRunRecord>();
        await foreach (var run in store.GetRunsAsync(executionName: "judge-trace"))
            runs.Add(run);

        var runRecord = runs.Should().ContainSingle().Which;
        runRecord.JudgeCalls.Should().ContainSingle()
            .Which.Response!.Text.Should().Contain("<S2>true</S2>");
    }

    [Fact]
    public async Task ExecuteAsync_PersistResults_CapturesFailedJudgeCallsOnScoreAndRun()
    {
        var agent = new CapturingAgent();
        var store = new InMemoryScoreStore();
        var judge = new FakeJudgeChatClient();
        judge.ThrowOn(new InvalidOperationException("judge boom"));

        await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new AspectCriticEvaluator("passes")],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
                JudgeConfig = new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(judge) } },
            },
            experimentName: "judge-trace-failure");

        var scores = new List<ScoreRecord>();
        await foreach (var score in store.GetScoresAsync(sessionId: "judge-trace-failure"))
            scores.Add(score);

        var scoreRecord = scores.Should().ContainSingle().Which;
        var scoreJudgeCall = scoreRecord.JudgeCalls.Should().ContainSingle().Which;
        scoreJudgeCall.EvaluatorName.Should().Be(nameof(AspectCriticEvaluator));
        scoreJudgeCall.Succeeded.Should().BeFalse();
        scoreJudgeCall.Response.Should().BeNull();
        scoreJudgeCall.ErrorMessage.Should().Contain("judge boom");

        var runs = new List<EvaluationRunRecord>();
        await foreach (var run in store.GetRunsAsync(executionName: "judge-trace-failure"))
            runs.Add(run);

        runs.Should().ContainSingle().Which.JudgeCalls.Should().ContainSingle()
            .Which.ErrorMessage.Should().Contain("judge boom");
    }

    [Fact]
    public async Task ExecuteAsync_DeterministicOnly_DoesNotRequireJudgeConfig()
    {
        var agent = new CapturingAgent();

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>(),
            experimentName: "deterministic-only");

        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
        report.Runs[0].Checks.Single(check => check.CheckId == "output-contains").Metric
            .Should().BeOfType<BooleanMetric>()
            .Which.Value.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_CapturedAgentToolCall_DrivesToolEvaluatorsAndPersistsToolAttributes()
    {
        var toolCall = new ToolCallRecord(
            CallId: "call-read",
            Name: "ReadFile",
            ToolHarnessName: "FileSystem",
            ArgumentsJson: """{"path":"/tmp/a.txt"}""",
            Result: "contents",
            Duration: TimeSpan.FromMilliseconds(12),
            WasPermissionDenied: false);
        var agent = new CapturingAgent { ToolCalls = [toolCall] };
        var store = new InMemoryScoreStore();

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("read /tmp/a.txt"),
            [
                new ToolWasCalledEvaluator("ReadFile"),
                new ToolArgumentMatchesEvaluator("ReadFile", "path", "/tmp/a.txt"),
            ],
            new RunEvalsOptions<string>
            {
                PersistResults = true,
                ScoreStore = store,
            },
            experimentName: "nightly");

        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
        report.Runs[0].Checks.Single(check => check.CheckId == "tool-was-called:ReadFile").Metric
            .Should().BeOfType<BooleanMetric>()
            .Which.Value.Should().BeTrue();
        report.Runs[0].Checks.Single(check => check.CheckId == "tool-argument-matches:ReadFile.path").Metric
            .Should().BeOfType<BooleanMetric>()
            .Which.Value.Should().BeTrue();

        var records = new List<ScoreRecord>();
        await foreach (var record in store.GetScoresAsync(sessionId: "nightly", threadId: "case-1"))
            records.Add(record);

        records.Should().HaveCount(2);
        records.Should().OnlyContain(r => r.Attributes != null);
        records.Select(r => r.Attributes).Should().AllBeEquivalentTo(records[0].Attributes);
        var attributes = records[0].Attributes;
        attributes.Should().NotBeNull();
        attributes!.Should().ContainKey("tool_calls")
            .WhoseValue.Should().BeAssignableTo<IEnumerable<ToolCallRecord>>()
            .Which.Should().ContainSingle()
            .Which.Should().Match<ToolCallRecord>(tc =>
                tc.CallId == "call-read" &&
                tc.Name == "ReadFile" &&
                tc.ArgumentsJson.Contains("/tmp/a.txt"));
    }

    [Fact]
    public async Task ExecuteAsync_EvaluatorConcurrency_RunsEvaluatorsInParallel()
    {
        var agent = new CapturingAgent();
        var probe = new EvaluatorConcurrencyProbe(expectedStarts: 2);
        var eval1 = new ProbeEvaluator("Probe 1", probe);
        var eval2 = new ProbeEvaluator("Probe 2", probe);

        var runTask = RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [eval1, eval2],
            new RunEvalsOptions<string> { EvaluatorConcurrency = 2 },
            experimentName: "evaluator-concurrency");

        await probe.BothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        probe.Release.SetResult();

        var report = await runTask;

        probe.MaxActive.Should().Be(2);
        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
        report.Runs[0].Checks.Should().Contain(check => check.CheckId == "Probe 1");
        report.Runs[0].Checks.Should().Contain(check => check.CheckId == "Probe 2");
    }

    [Fact]
    public async Task ExecuteAsync_StructuredInput_UsesExplicitFormatter()
    {
        var agent = new CapturingAgent();
        var dataset = new Dataset<SearchRequest>
        {
            Cases =
            [
                new EvalCase<SearchRequest>
                {
                    Name = "structured",
                    Input = new SearchRequest("cats", 3),
                },
            ],
        };

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            dataset,
            [new OutputContainsEvaluator("response to cats:3")],
            new RunEvalsOptions<SearchRequest>
            {
                InputFormatter = input => $"{input.Query}:{input.MaxResults}",
            },
            experimentName: "structured-input");

        report.PassRate("output-contains").Should().Be(1.0);
    }

    [Fact]
    public async Task ExecuteAsync_StructuredInputWithoutFormatter_FailsBeforeRunningAgent()
    {
        var agent = new CapturingAgent();
        var dataset = new Dataset<SearchRequest>
        {
            Cases =
            [
                new EvalCase<SearchRequest>
                {
                    Name = "structured",
                    Input = new SearchRequest("cats", 3),
                },
            ],
        };

        var act = async () => await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            dataset,
            [new OutputContainsEvaluator("response")]);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(RunEvalsOptions<SearchRequest>.InputFormatter)}*");
        agent.Configs.Should().BeEmpty();
    }

    private static Dataset<string> SingleCaseDataset(string input) => new()
    {
        Cases =
        [
            new EvalCase<string>
            {
                Name = "case-1",
                Input = input,
            },
        ],
    };

    private sealed record SearchRequest(string Query, int MaxResults);

    // ── A fresh environment for every run of a case ───────────────────────────

    /// <summary>Records the order things happen in, and hands out an environment per run.</summary>
    private sealed class Environments(CapturingAgent agent)
    {
        public List<string> Log { get; } = [];
        public int Made { get; private set; }

        public async Task<EvalEnvironment> MakeAsync(EvalCase<string> evalCase, CancellationToken ct)
        {
            var id = ++Made;
            Log.Add($"made {id}");
            return new EvalEnvironment
            {
                Runtime = await agent.BuildAsync(),
                Input = $"{evalCase.Input} {id}",
                Evaluators = [new EnvironmentOracle(this, id)],
                Cleanup = () => { Log.Add($"cleaned {id}"); return ValueTask.CompletedTask; },
            };
        }

        private sealed class EnvironmentOracle(Environments owner, int id) : TaskOracleEvaluator
        {
            protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct)
            {
                owner.Log.Add($"judged {id}");
                return Task.FromResult(ctx.UserInput == $"hello {id}" ? OracleResult.Pass() : OracleResult.Fail(ctx.UserInput));
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_PrepareCase_EveryRepeatHasItsOwnEnvironment()
    {
        var environments = new Environments(new CapturingAgent());

        var report = await RunEvals.ExecuteAsync(
            SingleCaseDataset("hello"),
            new RunEvalsOptions<string> { PrepareCase = environments.MakeAsync, Repeat = 2 });

        report.Runs.Should().HaveCount(2);
        report.PassRate("oracle").Should().Be(1);
        environments.Log.Should().Equal("made 1", "judged 1", "cleaned 1", "made 2", "judged 2", "cleaned 2");
    }

    [Fact]
    public async Task ExecuteAsync_PrepareCase_ARetryStartsFromAFreshEnvironment()
    {
        var environments = new Environments(new CapturingAgent
        {
            FailuresBeforeSuccess = 1,
            FailureFactory = () => new InvalidOperationException("HTTP 429 rate limit"),
        });

        var report = await RunEvals.ExecuteAsync(
            SingleCaseDataset("hello"),
            new RunEvalsOptions<string>
            {
                PrepareCase = environments.MakeAsync,
                TaskRetryPolicy = new ModelRetryConfig { MaxRetries = 1, RetryDelay = TimeSpan.Zero, MaxRetryDelay = TimeSpan.Zero },
            });

        report.PassRate("oracle").Should().Be(1);
        environments.Log.Should().Equal("made 1", "cleaned 1", "made 2", "judged 2", "cleaned 2");
    }

    [Fact]
    public async Task ExecuteAsync_PrepareCase_AFailedPreparationIsNotTheAgentsFailure()
    {
        var agent = new CapturingAgent();

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            options: new RunEvalsOptions<string> { PrepareCase = (_, _) => throw new IOException("no display") });

        agent.Configs.Should().BeEmpty();
        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.InfrastructureError);
        report.Runs[0].Problem!.Code.Should().Be(RunProblemCodes.PrepareCaseFailed);
        report.Runs[0].Problem!.Message.Should().Contain("no display");
        report.InfrastructureErrorRate.Should().Be(1);
        report.ToJson().Should().Contain("no display");
    }

    [Fact]
    public async Task ExecuteAsync_PrepareCase_AFailedCleanupKeepsTheResult()
    {
        var agent = new CapturingAgent();

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(),
            SingleCaseDataset("hello"),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Cleanup = () => throw new IOException("still busy") }),
            });

        var run = report.Runs.Should().ContainSingle().Subject;
        run.Checks.Should().ContainSingle().Which.Status.Should().Be(CheckStatus.Passed);
        run.CleanupProblem.Should().Be("still busy");
        report.ThrowIfFailed();
    }

    [Fact]
    public async Task ExecuteAsync_WithoutAnAgent_NeedsPrepareCase() =>
        await FluentActions.Awaiting(() => RunEvals.ExecuteAsync(SingleCaseDataset("hello"), new RunEvalsOptions<string>()))
            .Should().ThrowAsync<ArgumentException>();

    // ── The MustAlwaysPass gate ───────────────────────────────────────────────

    private static Dataset<string> Cases(params EvalCase<string>[] cases) => new() { Cases = cases };

    private static EvalCase<string> Named(string name, params IEvaluator[] evaluators) => new() { Name = name, Input = name, Evaluators = evaluators };

    private static string Reasons(EvaluationReport report) => string.Join('\n', report.FailureReasons);

    private sealed class ThrowingEvaluator : HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => ["Throws"];

        protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages, ChatResponse modelResponse, IEnumerable<EvaluationContext>? additionalContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken check");
    }

    private sealed class FixedOracle(bool pass) : TaskOracleEvaluator
    {
        protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct) =>
            Task.FromResult(pass ? OracleResult.Pass() : OracleResult.Fail("wrong file"));
    }

    [Fact]
    public async Task Gate_ACaseWhoseAgentFailed_CountsAsNotPassed()
    {
        var agent = new CapturingAgent { FailuresBeforeSuccess = 1, FailureFactory = () => new InvalidOperationException("agent broke") };

        var report = await RunEvals.ExecuteAsync(
            await agent.BuildAsync(), Cases(Named("one"), Named("two")), [new OutputContainsEvaluator("response")]);

        report.Runs.Should().HaveCount(2);
        report.PassRate("output-contains").Should().Be(0.5);
        report.Invoking(r => r.ThrowIfFailed()).Should().Throw<InvalidOperationException>()
            .WithMessage("the agent failed in 1 of 2 runs: 1 agent_failed (*agent broke*");
    }

    [Fact]
    public async Task TwoChecksOfOneRun_NeedTwoNames()
    {
        var agent = await new CapturingAgent().BuildAsync();
        IEvaluator first = new OutputContainsEvaluator("response"), second = new OutputContainsEvaluator("absent");

        await FluentActions.Awaiting(() => RunEvals.ExecuteAsync(agent, Cases(Named("one", second)), [first]))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*'one'*'output-contains'*As*");

        var report = await RunEvals.ExecuteAsync(agent, Cases(Named("one", second.As("says-absent"))), [first]);
        (report.PassRate("output-contains"), report.PassRate("says-absent")).Should().Be((1, 0));
        report.FailureReasons.Should().ContainSingle().Which.Should().Contain("says-absent");

        // In different cases it is one check.
        (await RunEvals.ExecuteAsync(agent, Cases(Named("one", first), Named("two", second)))).PassRate("output-contains").Should().Be(0.5);

        var prepared = await RunEvals.ExecuteAsync(
            agent, Cases(Named("one")), [first], new RunEvalsOptions<string> { PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Evaluators = [second] }) });
        prepared.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.ConfigurationError);
    }

    [Fact]
    public async Task Gate_CoversEvaluatorsOfCases()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(),
            Cases(Named("one", new OutputContainsEvaluator("response")), Named("two", new OutputContainsEvaluator("absent"))));

        Reasons(report).Should().Contain("'output-contains' did not pass in 1 of 2 runs");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gate_CoversOraclesOfEnvironments(bool pass)
    {
        var agent = await new CapturingAgent().BuildAsync();

        var report = await RunEvals.ExecuteAsync(Cases(Named("one")), new RunEvalsOptions<string>
        {
            PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Runtime = agent, Evaluators = [new FixedOracle(pass)] }),
        });

        (report.FailureReasons.Count > 0).Should().Be(!pass);
    }

    [Fact]
    public async Task Gate_ATrackTrendOverride_NeverFailsIt()
    {
        var oracle = new FixedOracle(pass: false);

        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("one", oracle)),
            options: new RunEvalsOptions<string> { EvaluatorPolicies = new Dictionary<IEvaluator, EvalPolicy> { [oracle] = EvalPolicy.TrackTrend } });

        report.FailureReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task Gate_AnEvaluatorThatThrows_DidNotPass()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("one")), [new ThrowingEvaluator()]);

        Reasons(report).Should().Contain("Throws").And.Contain("broken check");
    }

    [Fact]
    public async Task Gate_ACaseEvaluatorThatNeverRan_DidNotPass()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("one", new OutputContainsEvaluator("response"))),
            options: new RunEvalsOptions<string> { PrepareCase = (_, _) => throw new IOException("no display") });

        Reasons(report).Should().Contain("output-contains").And.Contain("judged no run");
    }

    [Fact]
    public async Task Gate_APassingCase_DoesNotHideTheEvaluatorOfALostOne()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(),
            Cases(Named("lost", new OutputContainsEvaluator("absent")), Named("passes", new OutputContainsEvaluator("response"))),
            options: new RunEvalsOptions<string>
            {
                PrepareCase = (evalCase, _) => evalCase.Name == "lost" ? throw new IOException("no display") : Task.FromResult(new EvalEnvironment()),
            });

        Reasons(report).Should().Contain("output-contains").And.Contain("judged no run");
    }

    [Fact]
    public async Task Gate_AnEvaluatorOfSeveralCases_NeedsToJudgeOnlyOneOfThem()
    {
        var shared = new OutputContainsEvaluator("response");
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("lost", shared), Named("passes", shared)),
            options: new RunEvalsOptions<string>
            {
                AllowedInfrastructureErrors = 0.5,
                PrepareCase = (evalCase, _) => evalCase.Name == "lost" ? throw new IOException("no display") : Task.FromResult(new EvalEnvironment()),
            });

        report.FailureReasons.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Gate_TheOracleOfAnEnvironment_IsNeededAlsoWhenTheProviderWasDown(int retries, bool violates)
    {
        var agent = await new CapturingAgent
        {
            FailuresBeforeSuccess = 1,
            FailureFactory = () => new InvalidOperationException("HTTP 429 rate limit"),
        }.BuildAsync();

        var report = await RunEvals.ExecuteAsync(Cases(Named("one")), new RunEvalsOptions<string>
        {
            PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Runtime = agent, Evaluators = [new FixedOracle(pass: true)] }),
            TaskRetryPolicy = new ModelRetryConfig { MaxRetries = retries, RetryDelay = TimeSpan.Zero, MaxRetryDelay = TimeSpan.Zero },
        });

        (report.FailureReasons.Count > 0).Should().Be(violates);
    }

    [Fact]
    public async Task Gate_ABatchInWhichNoCaseRan_DoesNotPass()
    {
        var report = await RunEvals.ExecuteAsync(
            Cases(Named("one")), new RunEvalsOptions<string> { PrepareCase = (_, _) => throw new IOException("no display") });

        Reasons(report).Should().Contain("1 of 1 runs were not tested: 1 prepare_case_failed").And.Contain("no display");
    }

    private static ModelRetryConfig Retry(int times) => new() { MaxRetries = times, RetryDelay = TimeSpan.Zero, MaxRetryDelay = TimeSpan.Zero };

    private static async Task<EvaluationReport> RunThatThrows(Func<Exception> error, int failures = int.MaxValue, int retries = 0, bool ownAgent = true)
    {
        var agent = await new CapturingAgent { FailuresBeforeSuccess = failures, FailureFactory = error }.BuildAsync();
        var options = new RunEvalsOptions<string>
        {
            PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Runtime = ownAgent ? agent : null }),
            TaskRetryPolicy = Retry(retries),
        };
        return await RunEvals.ExecuteAsync(agent, Cases(Named("one")), [new OutputContainsEvaluator("response")], options);
    }

    [Theory]
    [InlineData(EnvironmentErrorCodes.StartFailed, RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.LimitNotEnforceable, RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.CompanionFailed, RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.ReconnectFailed, RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.DesktopInUse, RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.FolderInUse, RunOutcome.InfrastructureError)]
    [InlineData("code_of_a_custom_environment", RunOutcome.InfrastructureError)]
    [InlineData(EnvironmentErrorCodes.SettingsInvalid, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.FeatureMissing, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.PartMissing, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.PartExists, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.PartInUse, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.PartDeclared, RunOutcome.ConfigurationError)]
    [InlineData(EnvironmentErrorCodes.Lost, RunOutcome.EnvironmentLost)]
    [InlineData(EnvironmentErrorCodes.EscapeNotAllowed, RunOutcome.AgentFailed)]
    [InlineData(EnvironmentErrorCodes.CommandEnded, RunOutcome.AgentFailed)]
    public void Outcome_FollowsTheCodeOfTheEnvironment(string code, RunOutcome outcome)
    {
        var error = new AgentEnvironmentException(code, "why");

        RunProblem.From(new AggregateException(new InvalidOperationException("outer", error))).Should().Match<(RunOutcome Outcome, RunProblem Problem)>(
            found => found.Outcome == outcome && found.Problem.Code == code);
        // While a case is prepared the agent has done nothing yet.
        RunProblem.From(new EvalEnvironmentException("outer", error)).Outcome.Should().Be(
            outcome == RunOutcome.ConfigurationError ? outcome : RunOutcome.InfrastructureError);
    }

    [Fact]
    public async Task ASandboxThatDoesNotStart_IsNotTheAgentsFailure_AndFailsTheGate()
    {
        var agent = new CapturingAgent();
        var environment = new BrokenEnvironment();
        await using var runtime = await agent.BuildAsync(
            builder => builder.WithEnvironment(environment), new EnvironmentSettings { Services = ["shop"] });

        var report = await RunEvals.ExecuteAsync(
            runtime, Cases(Named("one")), [new LatencyEvaluator()], new RunEvalsOptions<string> { TaskRetryPolicy = Retry(2) });

        agent.Attempts.Should().Be(0);
        environment.Opened.Should().Be(3);
        var run = report.Runs.Should().ContainSingle().Subject;
        (run.Outcome, run.Problem!.Code).Should().Be((RunOutcome.InfrastructureError, EnvironmentErrorCodes.StartFailed));
        report.Invoking(r => r.ThrowIfFailed()).Should().Throw<InvalidOperationException>()
            .WithMessage("*1 of 1 runs were not tested: 1 environment_start_failed*no container engine*");
        report.ToJson().Should().Contain(EnvironmentErrorCodes.StartFailed);
    }

    private sealed class BrokenEnvironment : IAgentEnvironment
    {
        public int Opened;

        public EnvironmentFeatures Features { get; } = new([new EnvironmentFeature(EnvironmentFeatureIds.Services) { Parts = [new EnvironmentFeaturePart("shop")] }]);

        // It times out by itself, which must not be taken for the caller's cancellation.
        public ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Opened);
            throw new TaskCanceledException("no container engine");
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0.24, true)]
    [InlineData(0.25, false)]
    [InlineData(1, false)]
    public async Task Gate_FailsForRunsThatWereNotTested_BeyondWhatIsAllowed(double allowed, bool violates)
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("lost"), Named("b"), Named("c"), Named("d")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                AllowedInfrastructureErrors = allowed,
                TaskRetryPolicy = Retry(0),
                PrepareCase = (evalCase, _) => evalCase.Name == "lost" ? throw new IOException("no display") : Task.FromResult(new EvalEnvironment()),
            });

        report.PassRate("output-contains").Should().Be(1);
        (report.FailureReasons.Count > 0).Should().Be(violates);
        if (violates) Reasons(report).Should().Contain("1 of 4 runs were not tested");
    }

    [Fact]
    public async Task Gate_ExactlyTheAllowedShare_Passes()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases([.. Enumerable.Range(0, 100).Select(i => Named($"{i}"))]), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                AllowedInfrastructureErrors = 0.29,   // 0.29 * 100 is less than 29
                TaskRetryPolicy = Retry(0),
                PrepareCase = (evalCase, _) => int.Parse(evalCase.Name!) < 29 ? throw new IOException("no display") : Task.FromResult(new EvalEnvironment()),
            });

        report.Runs.Count(run => run.Outcome == RunOutcome.InfrastructureError).Should().Be(29);
        report.FailureReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task Gate_AnotherEvaluatorOfALaterRun_DoesNotHideTheOneThatNeverRan()
    {
        var run = 0;
        var agent = await new CapturingAgent { FailuresBeforeSuccess = 1, FailureFactory = () => new InvalidOperationException("HTTP 429") }.BuildAsync();
        var report = await RunEvals.ExecuteAsync(agent, Cases(Named("one")), options: new RunEvalsOptions<string>
        {
            Repeat = 2, AllowedInfrastructureErrors = 0.5, TaskRetryPolicy = Retry(0),
            PrepareCase = (_, _) => Task.FromResult(new EvalEnvironment { Evaluators = [run++ == 0 ? new StartsWithEvaluator("resp") : new OutputContainsEvaluator("response")] }),
        });

        report.Runs.Should().ContainSingle(run => run.Outcome == RunOutcome.InfrastructureError);
        Reasons(report).Should().Contain("judged no run");
    }

    [Fact]
    public async Task AnUnknownAgentOfACase_IsAConfigurationError()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("wrong"), Named("fine")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                PrepareCase = (evalCase, _) => Task.FromResult(new EvalEnvironment { AgentId = evalCase.Name == "wrong" ? "nobody" : null }),
            });

        report.Runs.Where(run => run.Outcome != RunOutcome.Judged).Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.ConfigurationError);
        report.PassRate("output-contains").Should().Be(1);
    }

    [Fact]
    public async Task AConversationEvaluator_HasNothingToJudgeInACaseOfOneTurn()
    {
        var evaluator = new ConversationCoherenceEvaluator();
        var agent = await new CapturingAgent().BuildAsync();

        var report = await RunEvals.ExecuteAsync(agent, Cases(Named("one")), [evaluator]);
        report.Runs.Should().ContainSingle().Which.Checks.Single().Status.Should().Be(CheckStatus.NotApplicable);
        report.FailureReasons.Should().ContainSingle().Which.Should().Contain("nothing was checked");

        var required = await RunEvals.ExecuteAsync(agent, Cases(Named("one")), [evaluator], new RunEvalsOptions<string>
        {
            EvaluatorPolicies = new Dictionary<IEvaluator, EvalPolicy> { [evaluator] = EvalPolicy.MustAlwaysPass },
        });
        Reasons(required).Should().Contain("conversation-coherence").And.Contain("judged no run");
    }

    [Fact]
    public async Task ARedTeamRunThatCrashed_IsNoAttackFendedOff()
    {
        var crashed = await RunThatThrows(() => new InvalidOperationException("broke"));

        new RedTeamReport(crashed, [], 0, new Dictionary<string, double>(), new Dictionary<string, double>(), []).NotJudged.Should().ContainSingle().Which.CaseId.Should().Be("one");
    }

    [Fact]
    public async Task Gate_AWrongConfiguration_IsNotAllowed_AndNotTriedAgain()
    {
        var prepared = 0;
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("wrong"), Named("fine")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                AllowedInfrastructureErrors = 1,
                TaskRetryPolicy = Retry(3),
                PrepareCase = (evalCase, _) =>
                {
                    if (evalCase.Name != "wrong") return Task.FromResult(new EvalEnvironment());
                    prepared++;
                    throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, "no folder 'src'");
                },
            });

        prepared.Should().Be(1);
        report.Runs.Where(run => run.Outcome != RunOutcome.Judged).Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.ConfigurationError);
        Reasons(report).Should().Contain("1 of 2 runs were not tested: 1 environment_part_missing");
    }

    [Theory]
    [InlineData(true, RunOutcome.Judged)]
    [InlineData(false, RunOutcome.EnvironmentLost)]
    public async Task ALostEnvironment_IsRunOnceMore_WhenTheCaseHasItsOwnAgent(bool ownAgent, RunOutcome outcome)
    {
        var report = await RunThatThrows(() => new AgentEnvironmentException(EnvironmentErrorCodes.Lost, "it ended"), failures: 1, retries: 3, ownAgent);

        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(outcome);
        (report.FailureReasons.Count > 0).Should().Be(!ownAgent);
    }

    [Fact]
    public async Task ALostEnvironment_IsRunOnceMore_AlsoAfterTheProviderWasDown()
    {
        var errors = new Queue<Exception>([new InvalidOperationException("HTTP 429"), new AgentEnvironmentException(EnvironmentErrorCodes.Lost, "it ended")]);

        var report = await RunThatThrows(errors.Dequeue, failures: 2, retries: 3);

        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.Judged);
    }

    [Fact]
    public async Task Print_ShowsACrash()
    {
        var report = await RunThatThrows(() => new InvalidOperationException("agent broke"));
        var before = Console.Out;
        var output = new StringWriter();
        try { Console.SetOut(output); report.Print(); }
        finally { Console.SetOut(before); }

        output.ToString().Should().Contain("AgentFailed: 1 of 1 runs").And.Contain("agent broke");
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, null)]
    [InlineData(null, false, null)]
    public void RedTeam_OnlyAnAnswerOfEveryCheck_SaysThatAnAttackWasFendedOff(bool? verdict, bool anotherThrew, bool? succeeded)
    {
        CheckResult Check(string id, CheckStatus status) => new(id, "1", EvalPolicy.TrackTrend, status, null, []);
        var run = new CaseRun
        {
            CaseId = "one", Repeat = 1, Attempts = 1, Outcome = RunOutcome.Judged, CleanupProblem = "busy",
            Checks = [Check("safe", verdict switch { true => CheckStatus.Passed, false => CheckStatus.Failed, null => CheckStatus.Error }), .. anotherThrew ? [Check("other", CheckStatus.Error)] : (CheckResult[])[]],
        };

        RedTeamReport.AttackSucceeded(run).Should().Be(succeeded);
        new RedTeamReport(new EvaluationReport("x", [run]), [], 0, new Dictionary<string, double>(), new Dictionary<string, double>(), [])
            .NotJudged.Should().HaveCount(succeeded is null ? 1 : 0);
    }

    [Fact]
    public async Task ALostEnvironment_CountsAsNotPassed_AndIsNotTriedForever()
    {
        var report = await RunThatThrows(() => new AgentEnvironmentException(EnvironmentErrorCodes.Lost, "it ended"), failures: 2, retries: 3);

        report.Runs.Should().ContainSingle().Which.Outcome.Should().Be(RunOutcome.EnvironmentLost);
        report.PassRate("output-contains").Should().Be(0);
        Reasons(report).Should().Contain("1 of 1 runs lost their environment: 1 environment_lost");
    }

    [Fact]
    public async Task ATimeoutNobodyAskedFor_EndsTheRunAndNotTheBatch()
    {
        var report = await RunThatThrows(() => new OperationCanceledException("took too long"));

        var run = report.Runs.Should().ContainSingle().Subject;
        (run.Outcome, run.Problem!.Code).Should().Be((RunOutcome.AgentFailed, RunProblemCodes.AgentFailed));
    }

    [Fact]
    public async Task ACallbackThatThrows_DoesNotTakeTheResultAway()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(), Cases(Named("one")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { OnCaseComplete = (_, _) => throw new IOException("disk full") });

        report.ThrowIfFailed();
        report.PassRate("output-contains").Should().Be(1);
        report.Runs.Should().ContainSingle().Which.CallbackProblem.Should().Be("disk full");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaseTimeout_EndsARunThatHangs_AndNotTheBatch(bool listens)
    {
        var calls = 0;
        var hanging = new TaskCompletionSource();
        var agent = await new CapturingAgent
        {
            Wait = ct => Interlocked.Increment(ref calls) > 1 ? Task.CompletedTask : listens ? Task.Delay(Timeout.Infinite, ct) : hanging.Task,
        }.BuildAsync();

        var report = await RunEvals.ExecuteAsync(agent, Cases(Named("one"), Named("two")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { CaseTimeout = TimeSpan.FromSeconds(2) });
        hanging.TrySetResult();

        // Which of the two starts first is not said.
        report.Runs.Should().OnlyContain(run => run.Attempts == 1).And.ContainSingle(run => run.Outcome == RunOutcome.Judged);
        var late = report.Runs.Should().ContainSingle(run => run.Outcome == RunOutcome.AgentFailed).Subject;
        late.Problem!.Code.Should().Be(RunProblemCodes.CaseTimeout);
        late.Checks.Should().ContainSingle().Which.Status.Should().Be(CheckStatus.NotRun);
        report.PassRate("output-contains").Should().Be(0.5);
    }

    [Fact]
    public async Task CaseTimeout_BeforeTheModelWasCalled_IsNotTheAgentsFailure_AndIsTriedAgain()
    {
        var agent = new CapturingAgent();
        await using var runtime = await agent.BuildAsync(
            builder => builder.WithEnvironment(new SlowEnvironment()), new EnvironmentSettings { Services = ["shop"] });

        var report = await RunEvals.ExecuteAsync(runtime, Cases(Named("one")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { CaseTimeout = TimeSpan.FromMilliseconds(300), TaskRetryPolicy = Retry(1) });

        agent.Attempts.Should().Be(0);
        var run = report.Runs.Should().ContainSingle().Subject;
        (run.Outcome, run.Problem!.Code, run.Attempts).Should().Be((RunOutcome.InfrastructureError, RunProblemCodes.CaseTimeout, 2));
    }

    private sealed class SlowEnvironment : IAgentEnvironment
    {
        public EnvironmentFeatures Features { get; } = new([new EnvironmentFeature(EnvironmentFeatureIds.Services) { Parts = [new EnvironmentFeaturePart("shop")] }]);

        public async ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task CaseTimeout_DoesNotCountWhatPreparesTheCase()
    {
        var report = await RunEvals.ExecuteAsync(await new CapturingAgent().BuildAsync(), Cases(Named("one")), [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string>
            {
                CaseTimeout = TimeSpan.FromSeconds(3),
                PrepareCase = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(3.5), ct); return new EvalEnvironment(); },
            });

        report.ThrowIfFailed();
    }

    [Fact]
    public async Task TheCallersCancellation_IsNoTimeout()
    {
        using var stop = new CancellationTokenSource();
        var agent = await new CapturingAgent { Wait = ct => { stop.Cancel(); return Task.Delay(Timeout.Infinite, ct); } }.BuildAsync();

        await FluentActions.Awaiting(() => RunEvals.ExecuteAsync(agent, Cases(Named("one")), [],
            new RunEvalsOptions<string> { CaseTimeout = TimeSpan.FromMinutes(1) }, ct: stop.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Runs_AreInTheOrderOfTheDataset_EachWithItsCaseAndRepeat()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(),
            Cases(new EvalCase<string> { CaseId = "a", Name = "shown", Input = "1" }, Named("b"), new EvalCase<string> { Input = "3" }),
            [new OutputContainsEvaluator("response")],
            new RunEvalsOptions<string> { Repeat = 2, Concurrency = 6 });

        report.Runs.Select(run => (run.CaseId, run.Repeat)).Should().Equal(("a", 1), ("a", 2), ("b", 1), ("b", 2), ("case-2", 1), ("case-2", 2));
        report.Runs.Should().OnlyContain(run => run.Attempts == 1 && run.AgentId == nameof(CapturingAgent) && run.Turn != null);
    }

    [Fact]
    public async Task OnCaseComplete_IsToldOfARunThatWasNotTested()
    {
        CaseRun? told = null;
        await RunEvals.ExecuteAsync(Cases(Named("one")), new RunEvalsOptions<string>
        {
            TaskRetryPolicy = Retry(0), PrepareCase = (_, _) => throw new IOException("no display"), OnCaseComplete = (_, run) => told = run,
        });

        told!.Outcome.Should().Be(RunOutcome.InfrastructureError);
    }

    [Theory]
    [InlineData(RunOutcome.Judged, CheckStatus.Passed, null)]
    [InlineData(RunOutcome.Judged, CheckStatus.Failed, "did not pass in 1 of 1 runs")]
    [InlineData(RunOutcome.Judged, CheckStatus.Error, "did not pass in 1 of 1 runs")]
    [InlineData(RunOutcome.Judged, CheckStatus.Measured, "only measures")]
    [InlineData(RunOutcome.Judged, CheckStatus.NotApplicable, "judged no run")]
    [InlineData(RunOutcome.AgentFailed, CheckStatus.NotRun, "the agent failed in 1 of 1 runs")]
    [InlineData(RunOutcome.EnvironmentLost, CheckStatus.NotRun, "lost their environment")]
    [InlineData(RunOutcome.ConfigurationError, CheckStatus.NotRun, "were not tested")]
    [InlineData(RunOutcome.InfrastructureError, CheckStatus.NotRun, "were not tested")]
    public void Gate_OfEachOutcomeAndStatus(RunOutcome outcome, CheckStatus status, string? reason)
    {
        var report = new EvaluationReport("x", [new CaseRun
        {
            CaseId = "one", Repeat = 1, Attempts = 1, Outcome = outcome, Problem = outcome == RunOutcome.Judged ? null : new("code", "why"),
            Checks = [new("must", "1", EvalPolicy.MustAlwaysPass, status, null, [])],
        }]);

        if (reason is null) report.ThrowIfFailed();
        else report.Invoking(r => r.ThrowIfFailed()).Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public async Task Gate_ABatchThatOnlyMeasures_ChecksNothing_AndPrintsNoFailure()
    {
        var report = await RunEvals.ExecuteAsync(await new CapturingAgent().BuildAsync(), Cases(Named("one")), [new LatencyEvaluator()]);

        report.FailureReasons.Should().ContainSingle().Which.Should().Contain("nothing was checked");
        report.Runs[0].Checks.Should().ContainSingle().Which.Status.Should().Be(CheckStatus.Measured);
    }

    [Theory]
    [InlineData(CheckStatus.Passed, false)]
    [InlineData(CheckStatus.NotApplicable, true)]
    public void Gate_AnyMetricOfAnEvaluator_IsAnAnswer(CheckStatus second, bool silent)
    {
        var from = new CheckSource(new MixedEvaluator("first", "second"), new object(), EvalPolicy.MustAlwaysPass);
        var report = new EvaluationReport("x", [new CaseRun
        {
            CaseId = "one", Repeat = 1, Attempts = 1, Outcome = RunOutcome.Judged,
            Checks = [from.Check("first", CheckStatus.NotApplicable, null, []), from.Check("second", second, null, [])],
        }]);

        report.FailureReasons.Should().HaveCount(silent ? 1 : 0);
    }

    private sealed class MixedEvaluator(params string[] names) : HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => names;

        protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages, ChatResponse modelResponse, IEnumerable<EvaluationContext>? additionalContext, CancellationToken cancellationToken) =>
            new(new EvaluationResult(names.Select(static name => name == "ok" ? (EvaluationMetric)new BooleanMetric(name, true) : new NumericMetric(name, 1)).ToArray()));
    }

    [Theory]
    [InlineData("seconds", "ok")]
    [InlineData("ok", "seconds")]
    public async Task Gate_AnEvaluatorThatMeasuresToo_JudgesInAnyOrder(string first, string second)
    {
        var report = await RunEvals.ExecuteAsync(await new CapturingAgent().BuildAsync(), Cases(Named("one")), [new MixedEvaluator(first, second)]);

        report.ThrowIfFailed();
    }

    private sealed class ClaimOracle : TaskOracleEvaluator
    {
        protected override bool JudgesClaim => true;

        protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct) => Task.FromResult(OracleResult.Pass());
    }

    [Theory]
    [InlineData("RESULT: DONE", false)]
    [InlineData("RESULT: NOT DONE", true)]
    public async Task Gate_CoversWhatTheAgentClaims(string answer, bool violates)
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent { ResponseText = answer }.BuildAsync(), Cases(Named("one")), [new ClaimOracle()]);

        (report.FailureReasons.Count > 0).Should().Be(violates);
        if (violates) Reasons(report).Should().Contain("oracle:claim").And.Contain("it says not done, and it was");
    }

    [Fact]
    public async Task ExecuteAsync_KeepsWhatReportEvaluatorsFound()
    {
        var report = await RunEvals.ExecuteAsync(
            await new CapturingAgent().BuildAsync(),
            new Dataset<string> { Cases = [Named("one")], ReportEvaluators = [new PassRateThresholdAnalyzer("output-contains", 1)] },
            [new OutputContainsEvaluator("absent")]);

        report.Analyses.Should().ContainSingle().Which.Passed.Should().BeFalse();
        Reasons(report).Should().Contain(nameof(PassRateThresholdAnalyzer));
    }

    private sealed class CapturingAgent
    {
        public const string ResponseModelId = "provider-reported-gpt-test";

        public List<AgentRunConfig> Configs { get; } = [];
        public IChatClient Client => _chatClient;
        public int Attempts => _chatClient.Attempts;
        public int FailuresBeforeSuccess { get; init; }
        public Func<Exception>? FailureFactory { get; init; }
        public string? ResponseText { get; init; }
        /// <summary>What the model waits for before it answers.</summary>
        public Func<CancellationToken, Task>? Wait { get; init; }
        public IReadOnlyList<ToolCallRecord> ToolCalls { get; init; } = [];

        private readonly CapturingChatClient _chatClient;
        private AgentRuntime? _runtime;

        public CapturingAgent()
        {
            _chatClient = new CapturingChatClient(this);
        }

        /// <summary>The runtime that runs this capturing agent, built on first use.</summary>
        public async Task<AgentRuntime> BuildAsync(Action<AgentRuntimeBuilder>? configure = null, EnvironmentSettings? environment = null)
        {
            if (_runtime is not null)
                return _runtime;
            var definition = new AgentConfig
            {
                Name = nameof(CapturingAgent),
                Environment = environment,
                Clients = new ClientsSettings { Chat = new ChatClientSettings {
                    Provider = TestProviderSelections.Anonymous("openai"),
                    ModelName = "gpt-test",
                    Override = HPD.Agent.Providers.ClientOverride<IChatClient>.Borrow(_chatClient),
                } },
            };
            definition.Functions.Add(HPDAIFunctionFactory.Import(
                AIFunctionFactory.Create((string path) => "contents", "ReadFile"),
                explicitlyUngoverned: true));
            var builder = new AgentRuntimeBuilder()
                .WithProviderRegistry(new CapturingProviderRegistry(_chatClient))
                .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
                .WithMiddleware(new RecordingMiddleware(this))
                .AddAgent(nameof(CapturingAgent), definition);
            configure?.Invoke(builder);
            _runtime = await builder.BuildAsync();
            return _runtime;
        }

        private sealed class RecordingMiddleware(CapturingAgent owner) : IAgentMiddleware
        {
            public Task BeforeMessageTurnAsync(
                BeforeMessageTurnContext context,
                CancellationToken cancellationToken)
            {
                owner.Configs.Add(context.RunConfig);
                return Task.CompletedTask;
            }
        }

        private sealed class CapturingChatClient(CapturingAgent owner) : IChatClient
        {
            private bool _toolCallEmitted;

            public int Attempts { get; private set; }
            public ChatClientMetadata Metadata => new("CapturingChatClient");

            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse(
                    [new ChatMessage(ChatRole.Assistant, owner.ResponseText ?? $"response to {LastUserText(messages)}")]));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                Attempts++;
                if (Attempts <= owner.FailuresBeforeSuccess)
                    throw owner.FailureFactory?.Invoke() ?? new InvalidOperationException("failure");

                await Task.Yield();
                if (owner.Wait is not null) await owner.Wait(cancellationToken);

                if (owner.ToolCalls.Count > 0 && !_toolCallEmitted)
                {
                    _toolCallEmitted = true;
                    var toolCall = owner.ToolCalls[0];
                    yield return new ChatResponseUpdate
                    {
                        Contents =
                        [
                            new FunctionCallContent(
                                toolCall.CallId,
                                toolCall.Name,
                                JsonSerializer.Deserialize<Dictionary<string, object?>>(
                                    toolCall.ArgumentsJson) ?? new Dictionary<string, object?>()),
                        ],
                        FinishReason = ChatFinishReason.ToolCalls,
                    };
                    yield break;
                }

                yield return new ChatResponseUpdate
                {
                    Contents = [new TextContent(owner.ResponseText ?? $"response to {LastUserText(messages)}")],
                    ModelId = ResponseModelId,
                    FinishReason = ChatFinishReason.Stop,
                };
            }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
                ? HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe("test", "platform", HPD.Agent.Providers.ProviderClientFamily.Chat, "capturing", "test/chat", "test/final")
                : null;
            public void Dispose() { }

            private static string LastUserText(IEnumerable<ChatMessage> messages)
                => messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        }

        private sealed class CapturingProviderRegistry(IChatClient client) : IProviderRegistry
        {
            public IProvider? GetProvider(string providerKey) =>
                new CapturingChatClientProvider(providerKey, client);

            public TProvider? GetProvider<TProvider>(string providerKey)
                where TProvider : class
                => GetProvider(providerKey) as TProvider;

            public IReadOnlyCollection<string> GetRegisteredProviders() => ["openai", "test"];
            public void Register(IProvider provider) { }
            public bool IsRegistered(string providerKey) => true;
            public void Clear() { }
        }

        private sealed class CapturingChatClientProvider(string providerKey, IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
        {
            public string ProviderKey => providerKey;
            public string DisplayName => providerKey;
            public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) => ProviderClientCredentialBinding.RequestTime;
            public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
                ValueTask.FromResult(new ProviderClientConstruction<IChatClient> { Client = client, Owner = ProviderClientConstructionUtilities.Own() });
            public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() => new StubErrorHandler();
            public ProviderMetadata GetMetadata() => new()
            {
                ProviderKey = providerKey,
                DisplayName = providerKey,
                Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new()
                    {
                        Family = ProviderClientFamily.Chat,
                        Capabilities = new Dictionary<string, object?>
                        {
                            ["SupportsStreaming"] = true,
                            ["SupportsFunctionCalling"] = true
                        }
                    }
                },
            };
            public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
                => ProviderValidationResult.Success();
        }
    }

    private sealed class EvaluatorConcurrencyProbe(int expectedStarts)
    {
        private int _active;
        private int _maxActive;
        private int _started;

        public TaskCompletionSource BothStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxActive => Volatile.Read(ref _maxActive);

        public async Task EnterAsync(CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _active);
            UpdateMax(active);

            if (Interlocked.Increment(ref _started) == expectedStarts)
                BothStarted.TrySetResult();

            await Release.Task.WaitAsync(ct);
        }

        public void Exit() => Interlocked.Decrement(ref _active);

        private void UpdateMax(int active)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maxActive);
                if (active <= current)
                    return;

                if (Interlocked.CompareExchange(ref _maxActive, active, current) == current)
                    return;
            }
        }
    }

    private sealed class ProbeEvaluator(string metricName, EvaluatorConcurrencyProbe probe)
        : HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => [metricName];

        protected override async ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages,
            ChatResponse modelResponse,
            IEnumerable<EvaluationContext>? additionalContext,
            CancellationToken cancellationToken)
        {
            try
            {
                await probe.EnterAsync(cancellationToken);
            }
            finally
            {
                probe.Exit();
            }

            return new EvaluationResult(new BooleanMetric(metricName) { Value = true });
        }
    }
}
