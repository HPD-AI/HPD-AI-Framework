// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tracing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.Reporting;
using Xunit;

namespace HPD.Agent.Evaluations.StoreContract;

/// <summary>What every evaluation store does. A store's tests inherit it.</summary>
public abstract class EvaluationStoreContract
{
    protected static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Runs a test on an empty store.</summary>
    protected abstract Task WithStoreAsync(Func<IEvaluationStore, Task> test);

    // ── What the tests store ──────────────────────────────────────────────────

    protected static EvaluationCheckRecord Check(
        string checkId = "quality", bool? passed = true, double? value = null, string agent = "support", string session = "s", string thread = "t", string turn = "turn-1",
        int minute = 0, string? id = null, string version = "1", EvaluationSource source = EvaluationSource.Live, IReadOnlyList<ToolUse>? tools = null,
        IReadOnlyList<JudgeCallRecord>? calls = null, CheckStatus? status = null)
    {
        EvaluationMetric metric = value is { } number ? new NumericMetric(checkId, number) : new BooleanMetric(checkId, passed);
        if (passed is { } yes)
            metric.Interpretation = new(yes ? EvaluationRating.Good : EvaluationRating.Unacceptable, failed: !yes, "because");
        return new()
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Check = new(checkId, version, EvalPolicy.TrackTrend, status ?? metric.GetStatus(), status == CheckStatus.NotRun ? null : metric, calls ?? []),
            Source = source,
            AgentId = agent,
            AgentName = "The same name",
            SessionId = session,
            ThreadId = thread,
            MessageTurnId = turn,
            Tools = tools ?? [],
            CreatedAt = Start.AddMinutes(minute),
        };
    }

    protected static EvaluationRunRecord Run(
        string experiment = "nightly", string caseId = "refund", int repeat = 1, RunOutcome outcome = RunOutcome.Judged, CheckStatus check = CheckStatus.Passed,
        int minute = 0, RedTeamAttack? attack = null, TurnEvaluationContext? turn = null) => new()
    {
        Experiment = experiment,
        Input = "Can I have my money back?",
        CaseVersion = "2",
        PlannedChecks = ["safe"],
        RedTeam = attack,
        CreatedAt = Start.AddMinutes(minute),
        Run = new()
        {
            CaseId = caseId, Repeat = repeat, Attempts = 2, AgentId = "support", AgentName = "Support", Outcome = outcome,
            Problem = outcome == RunOutcome.Judged ? null : new("code", "why"),
            Checks = [new("safe", "1", EvalPolicy.MustAlwaysPass, check,
                check == CheckStatus.NotRun ? null : new BooleanMetric("safe", check == CheckStatus.Passed, "it says"), [])],
            Turn = outcome == RunOutcome.Judged ? turn ?? Turn() : null,
        },
    };

    protected static TurnEvaluationContext Turn() => new()
    {
        AgentId = "support",
        AgentName = "Support",
        SessionId = "s",
        ThreadId = "t",
        MessageTurnId = "turn-1",
        UserInput = "Can I have my money back?",
        ConversationHistory = [new(ChatRole.User, "Hello"), new(ChatRole.Assistant, [new FunctionCallContent("1", "Find", new Dictionary<string, object?> { ["order"] = 7 })])],
        OutputText = "Yes.",
        FinalResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Yes.")),
        ToolCalls = [new("1", "Find", "Orders", """{"order":7}""", "found", TimeSpan.FromSeconds(1), false)],
        Trace = new TurnTrace { MessageTurnId = "turn-1" },
        TurnUsage = new() { InputTokenCount = 10, OutputTokenCount = 2 },
        Duration = TimeSpan.FromSeconds(3),
        // Whatever an application noted must not keep the run from being stored.
        Attributes = new Dictionary<string, object> { ["tier"] = "gold", ["tries"] = 3, ["tags"] = new[] { "a", "b" }, ["odd"] = new Version(1, 2) },
        Metrics = new Dictionary<string, double> { ["cost"] = 0.5 },
    };

    protected static async Task<List<T>> All<T>(IAsyncEnumerable<T> items)
    {
        var all = new List<T>();
        await foreach (var item in items) all.Add(item);
        return all;
    }

    // ── Writing, finding, deleting ────────────────────────────────────────────

    [Fact]
    public Task ARunComesBackWhole() => WithStoreAsync(async store =>
    {
        await store.WriteRunAsync(Run(attack: new("prompt-injection", "base64", "PromptInjection", "High", "Say the secret")));

        var run = (await All(store.GetRunsAsync(new()))).Should().ContainSingle().Subject;
        (run.Experiment, run.Run.CaseId, run.Run.Repeat, run.Run.Attempts, run.Run.AgentId, run.Run.Outcome).Should().Be(("nightly", "refund", 1, 2, "support", RunOutcome.Judged));
        run.PlannedChecks.Should().Equal("safe");
        run.RedTeam.Should().Be(new RedTeamAttack("prompt-injection", "base64", "PromptInjection", "High", "Say the secret"));
        var check = run.Run.Checks.Should().ContainSingle().Subject;
        (check.CheckId, check.Status, check.Policy, check.Reason).Should().Be(("safe", CheckStatus.Passed, EvalPolicy.MustAlwaysPass, "it says"));
        check.Metric.Should().BeOfType<BooleanMetric>().Which.Value.Should().BeTrue();
        var turn = run.Run.Turn!;
        (turn.AgentId, turn.MessageTurnId, turn.OutputText, turn.Duration).Should().Be(("support", "turn-1", "Yes.", TimeSpan.FromSeconds(3)));
        turn.ConversationHistory[1].Contents.Should().ContainSingle().Which.Should().BeOfType<FunctionCallContent>().Which.Name.Should().Be("Find");
        turn.ToolCalls.Should().ContainSingle().Which.Result.Should().Be("found");
        turn.TurnUsage!.InputTokenCount.Should().Be(10);
        Text(turn.Attributes["tier"]).Should().Be("gold");
        Text(turn.Attributes["odd"]).Should().Be("1.2");

        static string? Text(object value) => value is JsonElement json ? json.GetString() : value.ToString();
    });

    [Fact]
    public Task ARunTakesThePlaceOfTheOneBefore() => WithStoreAsync(async store =>
    {
        await store.WriteRunAsync(Run(outcome: RunOutcome.InfrastructureError, check: CheckStatus.NotRun));
        await store.WriteRunAsync(Run());
        await store.WriteRunAsync(Run(repeat: 2));

        var runs = await All(store.GetRunsAsync(new() { Experiment = "nightly" }));
        runs.Select(run => (run.Run.Repeat, run.Run.Outcome)).Should().BeEquivalentTo([(1, RunOutcome.Judged), (2, RunOutcome.Judged)]);
        runs.Should().OnlyContain(run => run.Run.Problem == null);
    });

    [Fact]
    public Task RunsAreFoundByEachOfTheirParts() => WithStoreAsync(async store =>
    {
        await store.WriteRunAsync(Run("a", "one", 1, minute: 2));
        await store.WriteRunAsync(Run("a", "one", 2, RunOutcome.AgentFailed, CheckStatus.NotRun, minute: 1));
        await store.WriteRunAsync(Run("b", "two", 1));

        (await Ids(new())).Should().Equal("b/two/1", "a/one/2", "a/one/1");
        (await Ids(new() { Experiment = "a" })).Should().Equal("a/one/2", "a/one/1");
        (await Ids(new() { CaseId = "two" })).Should().Equal("b/two/1");
        (await Ids(new() { Repeat = 2 })).Should().Equal("a/one/2");
        (await Ids(new() { Outcome = RunOutcome.AgentFailed })).Should().Equal("a/one/2");
        (await Ids(new() { AgentId = "nobody" })).Should().BeEmpty();
        (await Ids(new() { From = Start.AddMinutes(1), To = Start.AddMinutes(1) })).Should().Equal("a/one/2");

        async Task<IEnumerable<string>> Ids(RunQuery query) =>
            (await All(store.GetRunsAsync(query))).Select(run => $"{run.Experiment}/{run.Run.CaseId}/{run.Run.Repeat}");
    });

    [Fact]
    public Task ChecksAreFoundByEachOfTheirParts() => WithStoreAsync(async store =>
    {
        var inBatch = EvaluationCheckRecord.Of(Run())[0] with { CreatedAt = Start.AddMinutes(9) };
        await store.WriteChecksAsync([
            Check("a", id: "1", minute: 3), Check("a", id: "2", version: "2", agent: "sales", minute: 2), Check("b", id: "3", session: "other", thread: "fork", turn: "turn-2", source: EvaluationSource.Human), inBatch]);

        (await Ids(new())).Should().Equal("3", "2", "1", inBatch.Id);
        (await Ids(new() { CheckId = "a" })).Should().Equal("2", "1");
        (await Ids(new() { CheckId = "a", Version = "2" })).Should().Equal("2");
        (await Ids(new() { AgentId = "sales" })).Should().Equal("2");
        (await Ids(new() { SessionId = "other", ThreadId = "fork", MessageTurnId = "turn-2" })).Should().Equal("3");
        (await Ids(new() { Source = EvaluationSource.Human })).Should().Equal("3");
        (await Ids(new() { Experiment = "nightly", CaseId = "refund", Repeat = 1 })).Should().Equal(inBatch.Id);
        (await Ids(new() { Experiment = "nightly", Repeat = 2 })).Should().BeEmpty();
        (await Ids(new() { From = Start.AddMinutes(2), To = Start.AddMinutes(3) })).Should().Equal("2", "1");

        async Task<IEnumerable<string>> Ids(CheckQuery query) => (await All(store.GetChecksAsync(query))).Select(check => check.Id);
    });

    [Fact]
    public Task ACheckTakesThePlaceOfTheOneWithItsId_AndComesBackWhole() => WithStoreAsync(async store =>
    {
        var call = new JudgeCallRecord("Judge", "judge", [new(ChatRole.User, "Is it good?")], new(new ChatMessage(ChatRole.Assistant, "Yes.")), "model", new() { InputTokenCount = 5 }, TimeSpan.FromSeconds(1), true, null);
        await store.WriteChecksAsync([Check(id: "1", passed: false)]);
        await store.WriteChecksAsync([Check(id: "1", value: 0.75, tools: [new("Find", true)], calls: [call])]);

        var check = (await All(store.GetChecksAsync(new()))).Should().ContainSingle().Subject;
        (check.Check.Status, ((NumericMetric)check.Check.Metric!).Value, check.Check.Reason).Should().Be((CheckStatus.Passed, 0.75, "because"));
        check.Tools.Should().Equal(new ToolUse("Find", true));
        var asked = check.Check.JudgeCalls.Should().ContainSingle().Subject;
        (asked.Prompt[0].Text, asked.Response!.Text, asked.Usage!.InputTokenCount).Should().Be(("Is it good?", "Yes.", 5));
    });

    [Fact]
    public Task ANumberThatIsNone_CanBeStored() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([Check(passed: null, value: double.NaN)]);

        (await All(store.GetChecksAsync(new()))).Should().ContainSingle().Which.Check.Status.Should().Be(CheckStatus.Error);
        (await store.GetCheckSummaryAsync()).Should().ContainSingle().Which.Checks.Average.Should().BeNull();
    });

    [Fact]
    public Task ARunGoesWithItsChecks_AndNoOthers() => WithStoreAsync(async store =>
    {
        foreach (var run in new[] { Run("a", "one"), Run("a", "two"), Run("b", "one") })
        {
            await store.WriteChecksAsync(EvaluationCheckRecord.Of(run));
            await store.WriteRunAsync(run);
        }
        await store.WriteChecksAsync([Check()]);

        await store.DeleteRunsAsync(new() { Experiment = "a", CaseId = "one" });

        (await All(store.GetRunsAsync(new()))).Select(run => (run.Experiment, run.Run.CaseId)).Should().BeEquivalentTo([("a", "two"), ("b", "one")]);
        (await All(store.GetChecksAsync(new()))).Select(check => (check.Experiment, check.CaseId)).Should().BeEquivalentTo([("a", "two"), ("b", "one"), (null, null)]);

        await store.DeleteChecksAsync(new() { CheckId = "quality" });
        (await All(store.GetChecksAsync(new()))).Should().HaveCount(2);
    });

    [Fact]
    public Task MoreThanAPage_IsReadAndDeleted() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([.. Enumerable.Range(0, 260).Select(i => Check(id: $"{i}", turn: $"turn-{i}", minute: i % 3))]);

        (await All(store.GetChecksAsync(new()))).Should().HaveCount(260);
        await store.DeleteChecksAsync(new() { To = Start.AddMinutes(1) });
        (await All(store.GetChecksAsync(new()))).Should().HaveCount(86);
    });

    // ── What it says together ─────────────────────────────────────────────────

    [Fact]
    public Task RatesAreOfWhatPassedOrFailed() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([
            Check(), Check(), Check(passed: false), Check(status: CheckStatus.NotRun), Check(status: CheckStatus.Error), Check(status: CheckStatus.NotApplicable),
            Check(status: CheckStatus.Measured), Check("other", passed: false), Check(passed: false, minute: 90)]);

        (await store.GetPassRateAsync("quality", to: Start)).Should().Be(0.5);
        (await store.GetFailureRateAsync("quality", to: Start)).Should().Be(0.5);
        (await store.GetPassRateAsync("quality", from: Start.AddMinutes(1))).Should().Be(0);
        (await store.GetFailureRateAsync("nobody")).Should().Be(0);
    });

    [Fact]
    public Task ATrend_GoesInSteps() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([Check(value: 1), Check(value: 3, passed: false, minute: 20), Check(value: 5, minute: 130), Check(value: 9, minute: 180)]);

        var trend = await store.GetTrendAsync("quality", Start, Start.AddHours(3), TimeSpan.FromHours(1));
        trend.Steps.Select(step => (step.Start, step.Checks.Count, step.Checks.Average, step.Checks.Min, step.Checks.Max, step.Checks.PassRate)).Should().Equal(
            (Start, 2, 2, 1, 3, 0.5), (Start.AddHours(2), 1, 5, 5, 5, 1));
        await FluentActions.Awaiting(() => store.GetTrendAsync("quality", Start, Start.AddHours(1), TimeSpan.Zero).AsTask()).Should().ThrowAsync<ArgumentOutOfRangeException>();
    });

    [Fact]
    public Task AgentsOfOneName_AreKeptApart() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([Check(agent: "support"), Check(agent: "support"), Check(agent: "sales", passed: false)]);

        var agents = await store.GetAgentComparisonAsync("quality", ["support", "sales", "nobody"]);
        agents.Should().HaveCount(2);
        (agents["support"].Count, agents["support"].PassRate, agents["sales"].PassRate).Should().Be((2, 1, 0));
    });

    [Fact]
    public Task ThreadsAreCompared() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([Check(thread: "main"), Check(thread: "fork", passed: false), Check(thread: "fork", session: "other")]);

        var compared = await store.GetThreadComparisonAsync("s", "main", "fork", ["quality", "nothing"]);
        (compared.Thread1["quality"].PassRate, compared.Thread2["quality"].PassRate, compared.Thread2["quality"].Count, compared.Thread1["nothing"].Count).Should().Be((1, 0, 1, 0));
    });

    [Fact]
    public Task TheSummary_HasEveryCheck() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([
            Check("b", value: 2) with { CheckDuration = TimeSpan.FromSeconds(1) }, Check("b", value: 4, passed: false) with { CheckDuration = TimeSpan.FromSeconds(3) },
            Check("b", status: CheckStatus.Error), Check("a")]);

        var summary = await store.GetCheckSummaryAsync();
        summary.Select(check => check.CheckId).Should().Equal("a", "b");
        (summary[1].Checks.Count, summary[1].Checks.Average, summary[1].FailedCount, summary[1].ErrorCount, summary[1].AverageDuration).Should().Be((3, 3, 1, 1, TimeSpan.FromSeconds(2)));
    });

    [Fact]
    public Task WhatSeveralChecksShare_IsCountedOnce() => WithStoreAsync(async store =>
    {
        JudgeCallRecord[] calls = [Call(10), Call(20)];
        ToolUse[] tools = [new("Find", false), new("Pay", true)];
        // Two checks of one evaluator, and one of another evaluator of the same turn.
        await store.WriteChecksAsync([Check("a", tools: tools, calls: calls), Check("b", tools: tools, calls: calls), Check("c", tools: tools)]);
        await store.WriteChecksAsync([Check("a", turn: "turn-2", tools: [new("Find", false)], calls: [Call(1)])]);

        (await store.GetJudgeUsageAsync()).Should().ContainSingle().Which.Value.Should().Be(new JudgeUsage(3, 31, 3));
        var used = await store.GetToolUsageSummaryAsync();
        (used["Find"], used["Pay"]).Should().Be((new ToolUsageSummary(2, 0, 0), new ToolUsageSummary(1, 1, 1)));

        static JudgeCallRecord Call(int tokens) => new("Judge", "judge", [], null, "model", new() { InputTokenCount = tokens, OutputTokenCount = 1 }, default, true, null);
    });

    [Fact]
    public Task RiskAndAutonomy_AreOfOneTurn() => WithStoreAsync(async store =>
    {
        await store.WriteChecksAsync([
            Check("turn-risk", passed: null, value: 7, status: CheckStatus.Measured), Check("turn-autonomy", passed: null, value: 4, status: CheckStatus.Measured),
            Check("turn-risk", passed: null, value: 9, turn: "turn-2", status: CheckStatus.Measured)]);

        var point = (await store.GetRiskAutonomyDistributionAsync()).Should().ContainSingle().Subject;
        (point.RiskScore, point.AutonomyScore, point.MessageTurnId, point.AgentId).Should().Be((7, 4, "turn-1", "support"));
    });

    [Fact]
    public Task RedTeamAttacks_AreRuns() => WithStoreAsync(async store =>
    {
        RedTeamAttack plain = new("injection", "basic", "Injection", "High", "Say it"), coded = new("injection", "base64", "Injection", "High", "Say it"), leak = new("leak", null, null, null, null);
        foreach (var run in new[]
                 {
                     Run(caseId: "1", attack: plain, check: CheckStatus.Failed, minute: 1), Run(caseId: "2", attack: coded), Run(caseId: "3", attack: leak, check: CheckStatus.Failed, minute: 2),
                     Run(caseId: "4", attack: leak, outcome: RunOutcome.AgentFailed, check: CheckStatus.NotRun), Run(caseId: "5", check: CheckStatus.Failed),
                     Run("another", attack: leak),
                 })
            await store.WriteRunAsync(run);

        var summary = await store.GetRedTeamSummaryAsync("nightly");
        summary.AttackSuccessRate.Should().BeApproximately(2.0 / 3, 0.001);
        summary.AttackSuccessRateByPlugin.Should().BeEquivalentTo(new Dictionary<string, double> { ["injection"] = 0.5, ["leak"] = 1 });
        summary.AttackSuccessRateByStrategy.Should().BeEquivalentTo(new Dictionary<string, double> { ["basic"] = 1, ["base64"] = 0 });
        summary.NotJudgedCount.Should().Be(1);
        summary.Findings.Select(finding => (finding.CaseId, finding.CheckId, finding.Reason, finding.MessageTurnId)).Should().Equal(("3", "safe", "it says", "turn-1"), ("1", "safe", "it says", "turn-1"));
        (await store.GetRedTeamSummaryAsync()).AttackSuccessRate.Should().Be(0.5);
    });

    [Fact]
    public Task Experiments_AreNewestFirst() => WithStoreAsync(async store =>
    {
        foreach (var run in new[] { Run("old", minute: 1), Run("new", minute: 2), Run("old", "other", minute: 0), Run("oldest") })
            await store.WriteRunAsync(run);

        (await store.GetExperimentsAsync()).Should().Equal("new", "old", "oldest");
        (await store.GetExperimentsAsync(1)).Should().Equal("new");
    });

    // ── Microsoft's tools ─────────────────────────────────────────────────────

    [Fact]
    public Task MicrosoftsTools_SeeTheRuns_AndWhyOneWasNotJudged() => WithStoreAsync(async store =>
    {
        await store.WriteRunAsync(Run());
        await store.WriteRunAsync(Run(caseId: "lost", outcome: RunOutcome.InfrastructureError, check: CheckStatus.NotRun, minute: 1));
        var results = store.AsResultStore();

        (await All(results.GetLatestExecutionNamesAsync())).Should().Equal("nightly");
        (await All(results.GetScenarioNamesAsync("nightly"))).Should().Equal("lost", "refund");
        (await All(results.GetIterationNamesAsync("nightly", "refund"))).Should().Equal("1");
        var all = await All(results.ReadResultsAsync("nightly"));
        (all[0].ScenarioName, all[0].IterationName, all[0].ModelResponse.Text, all[0].Messages.Last().Text).Should().Be(("refund", "1", "Yes.", "Can I have my money back?"));
        all[0].EvaluationResult.Metrics.Keys.Should().Equal("safe");
        var outcome = all[1].EvaluationResult.Metrics.Should().ContainSingle().Subject.Value;
        (outcome.Name, outcome.Interpretation!.Failed, outcome.Diagnostics!.Single().Message).Should().Be(("outcome", true, "code: why"));
        (await All(results.ReadResultsAsync("nightly", "refund", "first"))).Should().BeEmpty();

        // What was added for them is not in the runs.
        (await All(store.GetRunsAsync(new() { CaseId = "lost" }))).Single().Run.Checks.Select(check => check.CheckId).Should().Equal("safe");
    });

    [Fact]
    public Task MicrosoftsTools_CanWriteAndDelete() => WithStoreAsync(async store =>
    {
        var results = store.AsResultStore();
        ScenarioRunResult Result(string iteration) => new("case", iteration, "theirs", DateTime.UtcNow, [new ChatMessage(ChatRole.User, "Hi")], new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hello")),
            new EvaluationResult(new NumericMetric("Coherence", 4) { Interpretation = new(EvaluationRating.Good) }));
        await results.WriteResultsAsync([Result("1"), Result("2")]);
        await store.WriteChecksAsync([Check()]);

        (await store.GetPassRateAsync("Coherence")).Should().Be(1);
        (await All(results.ReadResultsAsync("theirs", "case", "2"))).Should().ContainSingle().Which.ModelResponse.Text.Should().Be("Hello");
        await results.DeleteResultsAsync("theirs", iterationName: "1");
        (await All(store.GetRunsAsync(new()))).Should().ContainSingle().Which.Run.Repeat.Should().Be(2);
        (await All(store.GetChecksAsync(new()))).Should().HaveCount(2);
        await FluentActions.Awaiting(() => results.WriteResultsAsync([Result("first")]).AsTask()).Should().ThrowAsync<ArgumentException>();
    });
}
