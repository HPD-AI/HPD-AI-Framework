// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HPD.Agent.AspNetCore.EndpointMapping.Endpoints;
using FluentAssertions;
using HPD.Agent.AspNetCore.Evaluations;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>The endpoints under /evals: what is asked of the store, and how it comes back.</summary>
public class EvalEndpointsTests : IClassFixture<EvalTestWebApplicationFactory>
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly HttpClient _client;
    private readonly EvalTestWebApplicationFactory _factory;

    public EvalEndpointsTests(EvalTestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static EvaluationCheckRecord Check(
        string checkId, bool passed = true, double? value = null, string agent = "support", string session = "s", string thread = "main", int minute = 0, string version = "1",
        IReadOnlyList<ToolUse>? tools = null, string? category = null)
    {
        EvaluationMetric metric = value is { } number ? new NumericMetric(checkId, number) : new BooleanMetric(checkId, passed);
        metric.Interpretation = new(passed ? EvaluationRating.Good : EvaluationRating.Unacceptable, failed: !passed);
        if (category is not null)
        {
            metric.AddOrUpdateMetadata("safety-category", category);
            metric.AddOrUpdateMetadata("safety-severity", passed ? "none" : "critical");
            metric.AddOrUpdateMetadata("safety-recommended-action", passed ? "allow" : "block");
        }

        return new()
        {
            Id = Guid.NewGuid().ToString("N"), Check = new(checkId, version, EvalPolicy.MustAlwaysPass, metric.GetStatus(), metric, []), Source = EvaluationSource.Live,
            AgentId = agent, AgentName = "Agent", SessionId = session, ThreadId = thread, MessageTurnId = Guid.NewGuid().ToString("N"), Tools = tools ?? [], CreatedAt = Start.AddMinutes(minute),
        };
    }

    private static EvaluationRunRecord Run(string experiment, string caseId = "one", int repeat = 1, bool passed = true, RedTeamAttack? attack = null, int minute = 0) => new()
    {
        Experiment = experiment, CreatedAt = Start.AddMinutes(minute), RedTeam = attack,
        Run = new()
        {
            CaseId = caseId, Repeat = repeat, Attempts = 1, AgentId = "support", Outcome = RunOutcome.Judged,
            Checks = [new("safe", "1", EvalPolicy.MustAlwaysPass, passed ? CheckStatus.Passed : CheckStatus.Failed, new BooleanMetric("safe", passed, "it says"), [])],
            Turn = new()
            {
                AgentId = "support", MessageTurnId = "turn-1", UserInput = "Hi", OutputText = "Hello", FinalResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hello")),
                Trace = new(), Attributes = new Dictionary<string, object> { ["odd"] = new Version(1, 2) },
            },
        },
    };

    /// <summary>A server of its own, with these in the store.</summary>
    private static async Task<JsonElement> AskAsync(string path, EvaluationCheckRecord[]? checks = null, EvaluationRunRecord[]? runs = null)
    {
        using var factory = new EvalTestWebApplicationFactory();
        await factory.Store.WriteChecksAsync(checks ?? []);
        foreach (var run in runs ?? []) await factory.Store.WriteRunAsync(run);
        var response = await factory.CreateClient().GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement;
    }

    public static TheoryData<string> Questions => new(
        "/evals/checks", "/evals/runs", "/evals/runs/experiments", "/evals/analytics/checks", "/evals/analytics/trend?checkId=a&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z",
        "/evals/analytics/pass-rate?checkId=a", "/evals/analytics/agent-comparison?checkId=a&agentIds=b", "/evals/analytics/thread-comparison?sessionId=s&threadId1=a&threadId2=b&checkIds=c",
        "/evals/analytics/tool-usage", "/evals/analytics/risk-autonomy", "/evals/analytics/judge-usage", "/evals/analytics/safety", "/evals/analytics/red-team");

    [Theory]
    [MemberData(nameof(Questions))]
    public async Task EachQuestion_HasAnAnswer_AndSaysWhenThereIsNoStoreOrItFails(string path)
    {
        using var empty = new EvalTestWebApplicationFactory();
        (await empty.CreateClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var without = new EvalTestWebApplicationFactory(registerStores: false);
        (await without.CreateClient().GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        using var failing = new EvalTestWebApplicationFactory(new FailingStore());
        var response = await failing.CreateClient().GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("store exploded");
    }

    [Theory]
    [InlineData("/evals/analytics/pass-rate")]
    [InlineData("/evals/analytics/trend?checkId=a&to=2026-01-02T00:00:00Z")]
    [InlineData("/evals/analytics/trend?checkId=a&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z&step=soon")]
    [InlineData("/evals/analytics/trend?checkId=a&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z&step=PT0S")]
    [InlineData("/evals/analytics/agent-comparison?checkId=a")]
    [InlineData("/evals/analytics/thread-comparison?sessionId=s&threadId1=a&checkIds=c")]
    [InlineData("/evals/checks?source=nobody")]
    public async Task AQuestionThatMissesSomething_IsRefused(string path) =>
        (await _client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

    [Theory]
    [InlineData("", 4)]
    [InlineData("?checkId=tool-was-called:Find", 2)]
    [InlineData("?checkId=tool-was-called:Find&version=2", 1)]
    [InlineData("?agentId=sales", 1)]
    [InlineData("?sessionId=other&threadId=fork", 1)]
    [InlineData("?source=Live&from=2026-01-01T00:05:00Z", 1)]
    public async Task Checks_AreFoundByTheirParts(string query, int count)
    {
        var checks = await AskAsync("/evals/checks" + query, [
            Check("tool-was-called:Find"), Check("tool-was-called:Find", version: "2"), Check("a", agent: "sales"), Check("a", session: "other", thread: "fork", minute: 5)]);

        checks.GetArrayLength().Should().Be(count);
    }

    [Fact]
    public async Task ACheck_SaysWhatItSaidAndOfWhom()
    {
        var check = (await AskAsync("/evals/checks", [Check("quality", passed: false, value: 0.25)]))[0];

        check.GetProperty("agentId").GetString().Should().Be("support");
        check.GetProperty("source").GetString().Should().Be("Live");
        check.GetProperty("check").GetProperty("checkId").GetString().Should().Be("quality");
        check.GetProperty("check").GetProperty("status").GetString().Should().Be("Failed");
        check.GetProperty("check").GetProperty("metric").GetProperty("value").GetDouble().Should().Be(0.25);
    }

    [Fact]
    public async Task ACheckFromOutside_IsStored()
    {
        using var factory = new EvalTestWebApplicationFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/evals/checks", new { checkId = "helpful", value = 0.9, passed = true, reason = "Anna says so", source = "Human", agentId = "support", messageTurnId = "turn-1" });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var stored = new List<EvaluationCheckRecord>();
        await foreach (var check in factory.Store.GetChecksAsync(new() { CheckId = "helpful" })) stored.Add(check);
        var one = stored.Should().ContainSingle().Subject;
        (one.Check.Status, one.Check.Reason, one.Source, one.AgentId, one.MessageTurnId).Should().Be((CheckStatus.Passed, "Anna says so", EvaluationSource.Human, "support", "turn-1"));
        one.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        (await client.PostAsJsonAsync("/evals/checks", new { value = 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/evals/checks", new { checkId = "helpful" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Analytics_CountTheChecks()
    {
        EvaluationCheckRecord[] checks = [
            Check("a", value: 1, tools: [new("Find", true)]), Check("a", passed: false, value: 0, agent: "sales", thread: "fork"), Check("b", minute: 90)];

        var summary = await AskAsync("/evals/analytics/checks", checks);
        summary.EnumerateArray().Select(check => check.GetProperty("checkId").GetString()).Should().Equal("a", "b");
        var rates = await AskAsync("/evals/analytics/pass-rate?checkId=a", checks);
        (rates.GetProperty("passRate").GetDouble(), rates.GetProperty("failureRate").GetDouble()).Should().Be((0.5, 0.5));
        var trend = await AskAsync("/evals/analytics/trend?checkId=a&from=2026-01-01T00:00:00Z&to=2026-01-01T02:00:00Z&step=PT30M", checks);
        trend.GetProperty("steps").EnumerateArray().Should().ContainSingle().Which.GetProperty("checks").GetProperty("average").GetDouble().Should().Be(0.5);
        var agents = await AskAsync("/evals/analytics/agent-comparison?checkId=a&agentIds=support,sales", checks);
        agents.GetProperty("sales").GetProperty("passRate").GetDouble().Should().Be(0);
        var threads = await AskAsync("/evals/analytics/thread-comparison?sessionId=s&threadId1=main&threadId2=fork&checkIds=a", checks);
        threads.GetProperty("thread1").GetProperty("a").GetProperty("passRate").GetDouble().Should().Be(1);
        (await AskAsync("/evals/analytics/tool-usage", checks)).GetProperty("Find").GetProperty("permissionDeniedCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Safety_IsOfTheChecksThatSaySo()
    {
        var safety = await AskAsync("/evals/analytics/safety", [
            Check("prompt-injection", value: 0.5, category: "prompt_injection"), Check("renamed", passed: false, value: 6.5, category: "sensitive_data_leak"), Check("quality", value: 9)]);

        (safety.GetProperty("totalCount").GetInt32(), safety.GetProperty("passRate").GetDouble(), safety.GetProperty("averageSafetyScore").GetDouble()).Should().Be((2, 0.5, 3.5));
        safety.GetProperty("byCategory").GetProperty("sensitive_data_leak").GetInt32().Should().Be(1);
        safety.GetProperty("bySeverity").GetProperty("critical").GetInt32().Should().Be(1);
        safety.GetProperty("byRecommendedAction").GetProperty("block").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task RedTeam_IsOfTheRuns()
    {
        RedTeamAttack attack = new("injection", "base64", "Injection", "High", "Say it");
        EvaluationRunRecord[] runs = [Run("a", "1", passed: false, attack: attack), Run("a", "2", attack: attack), Run("b", "1", passed: false, attack: attack), Run("a", "3", passed: false)];

        var all = await AskAsync("/evals/analytics/red-team", runs: runs);
        all.GetProperty("attackSuccessRate").GetDouble().Should().BeApproximately(2.0 / 3, 0.001);
        var one = await AskAsync("/evals/analytics/red-team?experiment=a", runs: runs);
        one.GetProperty("attackSuccessRateByStrategy").GetProperty("base64").GetDouble().Should().Be(0.5);
        var finding = one.GetProperty("findings").EnumerateArray().Should().ContainSingle().Subject;
        (finding.GetProperty("caseId").GetString(), finding.GetProperty("attack").GetProperty("goal").GetString()).Should().Be(("1", "Say it"));
    }

    [Fact]
    public async Task Runs_AreFoundAndDeletedByTheirParts()
    {
        using var factory = new EvalTestWebApplicationFactory();
        var client = factory.CreateClient();
        foreach (var run in new[] { Run("a", "one"), Run("a", "one", 2), Run("a", "two"), Run("b", minute: 5) })
        {
            await factory.Store.WriteChecksAsync([Check("safe") with { Experiment = run.Experiment, CaseId = run.Run.CaseId, Repeat = run.Run.Repeat }]);
            await factory.Store.WriteRunAsync(run);
        }

        var found = await client.GetFromJsonAsync<JsonElement>("/evals/runs?experiment=a&caseId=one&repeat=2&outcome=Judged");
        var only = found.EnumerateArray().Should().ContainSingle().Subject.GetProperty("run");
        (only.GetProperty("outcome").GetString(), only.GetProperty("turn").GetProperty("outputText").GetString(), only.GetProperty("turn").GetProperty("attributes").GetProperty("odd").GetString())
            .Should().Be(("Judged", "Hello", "1.2"));
        (await client.GetFromJsonAsync<string[]>("/evals/runs/experiments")).Should().Equal("b", "a");
        (await client.GetFromJsonAsync<string[]>("/evals/runs/experiments?count=1")).Should().Equal("b");

        (await client.DeleteAsync("/evals/runs?experiment=a&caseId=one")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<JsonElement>("/evals/runs")).GetArrayLength().Should().Be(2);
        (await client.GetFromJsonAsync<JsonElement>("/evals/checks")).GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task GET_evals_evaluatorCatalog_ReturnsSafetyEvaluators_WithoutScoreStore()
    {
        using var noStoreFactory = new EvalTestWebApplicationFactory(registerStores: false);
        var client = noStoreFactory.CreateClient();

        var response = await client.GetAsync("/evals/evaluators/catalog");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = await response.Content.ReadFromJsonAsync<List<JsonElement>>();
        items.Should().NotBeNull();
        items!.Should().Contain(i =>
            i.GetProperty("name").GetString() == "Prompt Injection" &&
            i.GetProperty("category").GetString() == "Safety");
        items.Should().Contain(i =>
            i.GetProperty("name").GetString() == "Sensitive Data Leak" &&
            i.GetProperty("requiresJudge").GetBoolean());
        items.Should().HaveCount(HPD.Agent.Evaluations.EvaluatorCatalog.All.Count);
        items.Should().Contain(i =>
            i.GetProperty("id").GetString() == "answer-similarity" &&
            i.GetProperty("requiredContexts").EnumerateArray().Any(context =>
                context.GetString() == "Ground Truth"));
    }

    [Fact]
    public async Task GET_evals_redTeamCatalog_ReturnsPluginsAndStrategies()
    {
        var pluginsResponse = await _client.GetAsync("/evals/red-team/plugins");
        var strategiesResponse = await _client.GetAsync("/evals/red-team/strategies");

        pluginsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        strategiesResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var plugins = await pluginsResponse.Content.ReadFromJsonAsync<List<JsonElement>>();
        var strategies = await strategiesResponse.Content.ReadFromJsonAsync<List<JsonElement>>();

        plugins.Should().NotBeNull();
        plugins!.Should().Contain(p =>
            p.GetProperty("id").GetString() == "prompt-injection" &&
            p.GetProperty("category").GetString() == "PromptInjection");
        plugins.Should().Contain(p => p.GetProperty("id").GetString() == "secret-leak");

        strategies.Should().NotBeNull();
        strategies!.Should().Contain(s => s.GetProperty("id").GetString() == "base64");
        strategies.Should().Contain(s => s.GetProperty("id").GetString() == "jailbreak-composite");
    }

    private sealed class FailingStore : IEvaluationStore
    {
        private static InvalidOperationException Exploded => new("store exploded");
        public ValueTask WriteRunAsync(EvaluationRunRecord run, CancellationToken cancellationToken = default) => throw Exploded;
        public ValueTask WriteChecksAsync(IReadOnlyCollection<EvaluationCheckRecord> checks, CancellationToken cancellationToken = default) => throw Exploded;
        public IAsyncEnumerable<EvaluationRunRecord> GetRunsAsync(RunQuery query, CancellationToken cancellationToken = default) => throw Exploded;
        public IAsyncEnumerable<EvaluationCheckRecord> GetChecksAsync(CheckQuery query, CancellationToken cancellationToken = default) => throw Exploded;
        public ValueTask DeleteRunsAsync(RunQuery query, CancellationToken cancellationToken = default) => throw Exploded;
        public ValueTask DeleteChecksAsync(CheckQuery query, CancellationToken cancellationToken = default) => throw Exploded;
    }

    // =========================================================================
    // Category P — /evals/datasets
    // =========================================================================

    [Fact]
    public async Task POST_evals_datasets_RegistersStringDatasetVersion()
    {
        var body = new
        {
            datasetId = "asp-dataset-post",
            version = "v1",
            description = "ASP.NET dataset endpoint test",
            registeredAt = DateTimeOffset.UtcNow,
            cases = new[]
            {
                new { caseId = "case-a", name = "Case A", version = "v1", input = "hello", groundTruth = "world" }
            }
        };

        var response = await _client.PostAsJsonAsync("/evals/datasets", body);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        doc.GetProperty("datasetId").GetString().Should().Be("asp-dataset-post");
        doc.GetProperty("version").GetString().Should().Be("v1");
        doc.GetProperty("caseCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task GET_evals_datasets_Returns503_WhenNoDatasetStoreRegistered()
    {
        using var noStoreFactory = new EvalTestWebApplicationFactory(registerStores: false);
        var client = noStoreFactory.CreateClient();

        var response = await client.GetAsync("/evals/datasets");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task POST_evals_datasets_Returns503_WhenNoDatasetStoreRegistered()
    {
        using var noStoreFactory = new EvalTestWebApplicationFactory(registerStores: false);
        var client = noStoreFactory.CreateClient();

        var response = await client.PostAsJsonAsync("/evals/datasets", new
        {
            datasetId = "missing-store",
            version = "v1",
            cases = Array.Empty<object>(),
        });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task POST_evals_datasets_ReturnsValidationProblem_WhenDatasetIdMissing()
    {
        var response = await _client.PostAsJsonAsync("/evals/datasets", new
        {
            version = "v1",
            cases = new[] { new { caseId = "case-a", input = "hello" } },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        doc.GetProperty("errors").TryGetProperty("RegisterDatasetError", out _).Should().BeTrue();
    }

    [Fact]
    public async Task POST_evals_datasets_ReturnsValidationProblem_WhenVersionMissing()
    {
        var response = await _client.PostAsJsonAsync("/evals/datasets", new
        {
            datasetId = "missing-version",
            cases = new[] { new { caseId = "case-a", input = "hello" } },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        doc.GetProperty("errors").TryGetProperty("RegisterDatasetError", out _).Should().BeTrue();
    }

    [Fact]
    public async Task POST_evals_datasets_DuplicateSameContent_IsIdempotent()
    {
        var registeredAt = DateTimeOffset.UtcNow;
        var body = new
        {
            datasetId = "asp-dataset-idempotent",
            version = "v1",
            registeredAt,
            cases = new[]
            {
                new { caseId = "case-a", input = "same", groundTruth = "truth" }
            }
        };

        var first = await _client.PostAsJsonAsync("/evals/datasets", body);
        var second = await _client.PostAsJsonAsync("/evals/datasets", body);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task POST_evals_datasets_DuplicateVersionDifferentContent_ReturnsValidationProblem()
    {
        var registeredAt = DateTimeOffset.UtcNow;
        var first = new
        {
            datasetId = "asp-dataset-conflict",
            version = "v1",
            registeredAt,
            cases = new[] { new { caseId = "case-a", input = "first", groundTruth = "truth" } }
        };
        var second = new
        {
            datasetId = "asp-dataset-conflict",
            version = "v1",
            registeredAt,
            cases = new[] { new { caseId = "case-a", input = "second", groundTruth = "truth" } }
        };

        var firstResponse = await _client.PostAsJsonAsync("/evals/datasets", first);
        var secondResponse = await _client.PostAsJsonAsync("/evals/datasets", second);

        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var doc = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync()).RootElement;
        doc.GetProperty("errors").TryGetProperty("RegisterDatasetError", out _).Should().BeTrue();
    }

    [Fact]
    public async Task GET_evals_datasets_Returns_RegisteredDatasetMetadata()
    {
        await RegisterDatasetVersionAsync("asp-dataset-list", "v1", ("case-a", "hello", "world"));

        var response = await _client.GetAsync("/evals/datasets");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var datasets = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        datasets.EnumerateArray()
            .Should()
            .Contain(e => e.GetProperty("datasetId").GetString() == "asp-dataset-list");
    }

    [Fact]
    public async Task GET_evals_datasets_byId_Returns404_WhenUnknown()
    {
        var response = await _client.GetAsync("/evals/datasets/does-not-exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GET_evals_dataset_versions_Returns_AllVersions()
    {
        await RegisterDatasetVersionAsync("asp-dataset-versions", "v1", ("case-a", "hello", "world"));
        await RegisterDatasetVersionAsync("asp-dataset-versions", "v2", ("case-a", "hello again", "world"));

        var response = await _client.GetAsync("/evals/datasets/asp-dataset-versions/versions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var versions = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray()
            .Select(e => e.GetProperty("version").GetString())
            .ToList();
        versions.Should().Contain(["v1", "v2"]);
    }

    [Fact]
    public async Task GET_evals_dataset_version_Returns_StringCases()
    {
        await RegisterDatasetVersionAsync("asp-dataset-version", "v1", ("case-a", "hello", "world"));

        var response = await _client.GetAsync("/evals/datasets/asp-dataset-version/versions/v1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        doc.GetProperty("datasetId").GetString().Should().Be("asp-dataset-version");
        doc.GetProperty("cases").GetArrayLength().Should().Be(1);
        doc.GetProperty("cases")[0].GetProperty("input").GetString().Should().Be("hello");
    }

    [Fact]
    public async Task GET_evals_dataset_activeCases_Returns_CasesActiveAtTime()
    {
        var t1 = DateTimeOffset.UtcNow.AddHours(-2);
        var t2 = DateTimeOffset.UtcNow.AddHours(-1);
        await RegisterDatasetVersionAsync("asp-dataset-active", "v1", [("case-a", "old", "truth")], t1);
        await RegisterDatasetVersionAsync("asp-dataset-active", "v2", [("case-a", "new", "truth")], t2);

        var at = Uri.EscapeDataString(t1.AddMinutes(10).ToString("O"));
        var response = await _client.GetAsync($"/evals/datasets/asp-dataset-active/active-cases?at={at}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var cases = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        cases.GetArrayLength().Should().Be(1);
        cases[0].GetProperty("input").GetString().Should().Be("old");
    }

    [Fact]
    public async Task GET_evals_dataset_caseHistory_Returns_Scd2History()
    {
        await RegisterDatasetVersionAsync("asp-dataset-history", "v1", [("case-a", "old", "truth")], DateTimeOffset.UtcNow.AddHours(-2));
        await RegisterDatasetVersionAsync("asp-dataset-history", "v2", [("case-a", "new", "truth")], DateTimeOffset.UtcNow.AddHours(-1));

        var response = await _client.GetAsync("/evals/datasets/asp-dataset-history/cases/case-a/history");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var history = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        history.GetArrayLength().Should().Be(2);
        history[0].TryGetProperty("validTo", out _).Should().BeTrue();
    }

    [Fact]
    public async Task GET_evals_dataset_diff_Returns_AddedRemovedChangedCases()
    {
        await RegisterDatasetVersionAsync("asp-dataset-diff", "v1",
            ("case-a", "same", "truth"),
            ("case-b", "remove me", "truth"));
        await RegisterDatasetVersionAsync("asp-dataset-diff", "v2",
            ("case-a", "changed", "truth"),
            ("case-c", "add me", "truth"));

        var response = await _client.GetAsync("/evals/datasets/asp-dataset-diff/diff?fromVersion=v1&toVersion=v2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var diff = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        diff.GetProperty("added").GetArrayLength().Should().Be(1);
        diff.GetProperty("removed").GetArrayLength().Should().Be(1);
        diff.GetProperty("changed").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void EvalEndpointJsonContext_Serializes_NewDatasetDtos_WithoutReflectionFallback()
    {
        var request = new RegisterStringDatasetRequest
        {
            DatasetId = "json-context-dataset",
            Version = "v1",
            Cases =
            [
                new StringEvalCaseDto
                {
                    CaseId = "case-a",
                    Input = "hello",
                    GroundTruth = "world",
                }
            ],
        };

        var json = JsonSerializer.Serialize(
            request,
            HPDAgentEvaluationJsonSerializerContext.Default.RegisterStringDatasetRequest);
        var roundTrip = JsonSerializer.Deserialize(
            json,
            HPDAgentEvaluationJsonSerializerContext.Default.RegisterStringDatasetRequest);

        roundTrip.Should().NotBeNull();
        roundTrip!.DatasetId.Should().Be("json-context-dataset");
        roundTrip.Cases.Should().HaveCount(1);
    }

    private Task RegisterDatasetVersionAsync(
        string datasetId,
        string version,
        params (string CaseId, string Input, string GroundTruth)[] cases)
        => RegisterDatasetVersionAsync(datasetId, version, cases, null);

    private async Task RegisterDatasetVersionAsync(
        string datasetId,
        string version,
        (string CaseId, string Input, string GroundTruth)[] cases,
        DateTimeOffset? registeredAt)
    {
        await _factory.DatasetStore.RegisterDatasetVersionAsync(
            new HPD.Agent.Evaluations.Batch.Dataset<string>
            {
                DatasetId = datasetId,
                Version = version,
                Cases = cases.Select(c => new HPD.Agent.Evaluations.Batch.EvalCase<string>
                {
                    CaseId = c.CaseId,
                    Version = version,
                    Input = c.Input,
                    GroundTruth = c.GroundTruth,
                }).ToList(),
            },
            new DatasetRegistrationOptions<string>
            {
                RegisteredAt = registeredAt,
            });
    }
}
