using HPD.Agent.Providers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// The live-run machinery tested with fake clients only: the settings read from the environment, the provider-error retry and its
/// provider-failure outcome, the report, the files, the tokens, and that no secret reaches an output. Nothing here calls a provider.
/// </summary>
public sealed class ToolGraphEvalLiveTests : IDisposable
{
    private const string FakeKey = "AIzaSyFAKE-KEY-0123456789abcdefghijk";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-eval-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    // ── Settings: the live test skips, and reads its key and model from the environment ──

    [Fact]
    public void WithoutTheEnvironment_TheLiveTestIsSkipped_NamingWhatIsMissing()
    {
        Assert.Null(LiveEvalSettings.TryRead(_ => null, out var reason));
        Assert.Contains("HPD_TOOLGRAPH_EVAL_LIVE=1", reason);
        Assert.Contains("HPD_TOOLGRAPH_EVAL_MODEL", reason);
        Assert.Contains("GOOGLE_API_KEY", reason);

        var onlyLive = new Dictionary<string, string> { ["HPD_TOOLGRAPH_EVAL_LIVE"] = "1", ["GOOGLE_API_KEY"] = FakeKey };
        Assert.Null(LiveEvalSettings.TryRead(onlyLive.GetValueOrDefault, out reason));
        Assert.Contains("HPD_TOOLGRAPH_EVAL_MODEL", reason);
        Assert.DoesNotContain(FakeKey, reason);

        var noKey = new Dictionary<string, string> { ["HPD_TOOLGRAPH_EVAL_LIVE"] = "1", ["HPD_TOOLGRAPH_EVAL_MODEL"] = "m" };
        Assert.Null(LiveEvalSettings.TryRead(noKey.GetValueOrDefault, out reason));
        Assert.Contains("GOOGLE_API_KEY", reason);

        var notOne = new Dictionary<string, string> { ["HPD_TOOLGRAPH_EVAL_LIVE"] = "true", ["HPD_TOOLGRAPH_EVAL_MODEL"] = "m", ["GOOGLE_API_KEY"] = FakeKey };
        Assert.Null(LiveEvalSettings.TryRead(notOne.GetValueOrDefault, out _));
    }

    [Fact]
    public void TheKeyAndTheModel_AreReadFromTheEnvironmentWhenTheRunStarts()
    {
        var environment = new Dictionary<string, string>
        {
            ["HPD_TOOLGRAPH_EVAL_LIVE"] = "1", ["HPD_TOOLGRAPH_EVAL_MODEL"] = " gemini-x ", ["GOOGLE_API_KEY"] = FakeKey, ["HPD_TOOLGRAPH_EVAL_OUT"] = _directory
        };

        var settings = LiveEvalSettings.TryRead(environment.GetValueOrDefault, out var reason);

        Assert.Null(reason);
        Assert.Equal("gemini-x", settings!.Model);
        Assert.Equal(FakeKey, settings.ApiKey);
        Assert.Equal(_directory, settings.OutputDirectory);
        environment.Remove("HPD_TOOLGRAPH_EVAL_OUT");
        Assert.Equal(Directory.GetCurrentDirectory(), LiveEvalSettings.TryRead(environment.GetValueOrDefault, out _)!.OutputDirectory);
    }

    [Fact]
    public async Task TheRealProviderPath_BuildsAClientFromAFakeKey_WithoutTheNetwork()
    {
        await using var client = (IAsyncDisposable)await GoogleAiClient.CreateAsync("gemini-test-model", FakeKey);

        Assert.NotNull(client);
    }

    [Fact]
    public void TheFileNamesCarryTheModel_SoTwoModelsDoNotOverwriteEachOther()
    {
        Assert.Equal("toolgraph-eval-gemini-2.5-pro.md", EvalFiles.Report("gemini-2.5-pro"));
        Assert.Equal("toolgraph-eval-recorded-gemini-2.5-pro.json", EvalFiles.Recording("gemini-2.5-pro"));
        Assert.Equal("toolgraph-eval-models-x-y.md", EvalFiles.Report("models/x y"));
        Assert.NotEqual(EvalFiles.Report("a"), EvalFiles.Report("b"));
    }

    // ── Retry policy ──

    [Fact(Timeout = 120_000)]
    public async Task A429ThenSuccess_IsRetriedOnce_WithTheBackoffRequested()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var guard = Guard(new Flaky(ReplayModel.Create(task.Script), Http(429)), delays);

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, guard);

        Assert.True(result.Passed, result.Failure);
        Assert.Null(result.ProviderFailure);
        Assert.Equal(EvalStatus.Passed, result.Status);
        Assert.Equal(1, result.ProviderRetries);
        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
    }

    [Fact(Timeout = 120_000)]
    public async Task Three429s_AreAProviderFailure_AfterTwoRetries_NotAPlanFailure()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script), Http(429), Http(429), Http(429), Http(429));
        var guard = Guard(flaky, delays);

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, guard);

        Assert.False(result.Passed);
        Assert.Equal(EvalStatus.ProviderFailure, result.Status);
        Assert.Equal("transient", result.ProviderFailure!.Kind);
        Assert.Equal(3, result.ProviderFailure.Attempts);
        Assert.Equal(3, flaky.Calls); // no endless retry
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
        Assert.Contains("provider failure", result.Failure);
    }

    [Fact(Timeout = 120_000)]
    public async Task ASafetyBlock_IsNotRetried_AndRecordedWithItsReason()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script), new InvalidOperationException("The prompt was blocked: SAFETY (HARM_CATEGORY_DANGEROUS_CONTENT)."));
        var guard = Guard(flaky, delays);

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, guard);

        Assert.Equal(EvalStatus.ProviderFailure, result.Status);
        Assert.Equal("safety", result.ProviderFailure!.Kind);
        Assert.Equal(1, result.ProviderFailure.Attempts);
        Assert.Equal(1, flaky.Calls);
        Assert.Empty(delays);
        Assert.Contains("SAFETY", result.ProviderFailure.Message);
    }

    [Fact(Timeout = 120_000)]
    public async Task AContentFilterFinishReason_IsASafetyBlock_NotRetried()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var guard = Guard(new FinishReasonClient(ChatFinishReason.ContentFilter), delays);

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, guard);

        Assert.Equal("safety", result.ProviderFailure!.Kind);
        Assert.Empty(delays);
    }

    // ── Only 408, 429 and 5xx are retried; pacing; Retry-After ──

    [Theory(Timeout = 120_000)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task AnotherFourHundred_IsOneAttempt_AndAProviderFailureAtOnce(int status)
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script), Http(status), Http(status), Http(status));

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, Guard(flaky, delays));

        Assert.Equal(EvalStatus.ProviderFailure, result.Status);
        Assert.Equal("error", result.ProviderFailure!.Kind);
        Assert.Equal(1, result.ProviderFailure.Attempts);
        Assert.Equal(1, flaky.Calls);
        Assert.Empty(delays);
    }

    [Fact(Timeout = 120_000)]
    public async Task AProviderErrorThatOnlyCarriesItsStatusInItsText_IsReadByThatStatus()
    {
        // The live Gemini 400: a text with a status name and the word "temporar" or "network" must not make it a transient error.
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script),
            new InvalidOperationException("{\"error\":{\"code\":400,\"message\":\"ref loops are only supported if they include optional or nullable property values (network, temporary)\",\"status\":\"INVALID_ARGUMENT\"}}"));

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, Guard(flaky, delays));

        Assert.Equal(1, flaky.Calls);
        Assert.Equal("error", result.ProviderFailure!.Kind);
        Assert.Empty(delays);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task TheStatusesThatAreRetried_GoToTheMaximum(int status)
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script), Http(status), Http(status), Http(status), Http(status));

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, Guard(flaky, delays));

        Assert.Equal("transient", result.ProviderFailure!.Kind);
        Assert.Equal(3, flaky.Calls);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
    }

    [Fact]
    public async Task ThirtyRequestsAtTwentyFivePerMinute_NeverPutMoreThanTwentyFiveInAnySixtySeconds()
    {
        var clock = new FakeClock();
        var pacer = new EvalRequestPacer(25, clock.Now, clock.DelayAsync);
        var sent = new List<DateTimeOffset>();

        for (var i = 0; i < 30; i++)
        {
            await pacer.WaitAsync(CancellationToken.None);
            sent.Add(clock.Now());
        }

        Assert.Equal(30, sent.Count);
        foreach (var start in sent)
            Assert.True(sent.Count(time => time >= start && time < start + TimeSpan.FromSeconds(60)) <= 25, $"window at {start:O}");
        Assert.True(sent[^1] - sent[0] >= TimeSpan.FromSeconds(60), "the last five waited for the window");
        Assert.True(clock.Waited <= TimeSpan.FromSeconds(60), "and no longer than the window");
    }

    [Fact(Timeout = 120_000)]
    public async Task ThePacerIsSharedByEveryGuardOfARun()
    {
        var clock = new FakeClock();
        var delays = new List<TimeSpan>();
        var options = new EvalGuardOptions(
            Delay: (delay, token) => { delays.Add(delay); return clock.DelayAsync(delay, token); }, Clock: clock.Now,
            Pacer: new EvalRequestPacer(2, clock.Now, clock.DelayAsync));
        var times = new List<DateTimeOffset>();

        // Two guards, three requests, a pace of two a minute: the third request waits for the first to leave the window.
        var first = new ProviderGuardChatClient(new Stamping(times, clock), options);
        var second = new ProviderGuardChatClient(new Stamping(times, clock), options);
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "a")]);
        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "b")]);
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "c")]);

        Assert.Equal(3, times.Count);
        Assert.True(times[2] - times[0] >= TimeSpan.FromSeconds(60));
        Assert.Empty(delays); // no retry happened: only the pacer waited
    }

    [Theory(Timeout = 120_000)]
    [InlineData("seconds")]
    [InlineData("date")]
    [InlineData("text")]
    [InlineData("google")]
    public async Task ARetryAfterOn429_IsWaitedAtLeast_AndCountsAsARetry(string form)
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var clock = new FakeClock();
        var delays = new List<TimeSpan>();
        var exception = form switch
        {
            "seconds" => Http429WithData("45"),
            "date" => Http429WithData(clock.Now().AddSeconds(50).ToString("R", System.Globalization.CultureInfo.InvariantCulture)),
            "text" => new HttpRequestException("Too Many Requests. Retry-After: 40", null, HttpStatusCode.TooManyRequests),
            _ => new HttpRequestException("{\"error\":{\"code\":429,\"details\":[{\"retryDelay\":\"35s\"}]}}", null, HttpStatusCode.TooManyRequests)
        };
        var flaky = new Flaky(ReplayModel.Create(task.Script), exception);
        var options = new EvalGuardOptions(Delay: (delay, _) => { delays.Add(delay); return Task.CompletedTask; }, Clock: clock.Now, Pacer: EvalRequestPacer.None);

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, new ProviderGuardChatClient(flaky, options));

        Assert.True(result.Passed, result.Failure);
        Assert.Equal(1, result.ProviderRetries);
        var wait = Assert.Single(delays);
        Assert.True(wait >= TimeSpan.FromSeconds(form switch { "seconds" => 45, "date" => 49, "text" => 40, _ => 35 }), wait.ToString());
        Assert.True(wait < TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ASmallRetryAfter_DoesNotShortenTheBackoff()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var delays = new List<TimeSpan>();
        var flaky = new Flaky(ReplayModel.Create(task.Script), Http429WithData("1"));

        await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, Guard(flaky, delays));

        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public void TheRateComesFromTheEnvironment_DefaultTwentyFive()
    {
        Assert.Equal(25, EvalRequestPacer.ReadMaxPerMinute(static _ => null));
        Assert.Equal(25, EvalRequestPacer.ReadMaxPerMinute(static _ => "abc"));
        Assert.Equal(25, EvalRequestPacer.ReadMaxPerMinute(static _ => "0"));
        Assert.Equal(10, EvalRequestPacer.ReadMaxPerMinute(static name => name == "HPD_TOOLGRAPH_EVAL_MAX_RPM" ? "10" : null));
        var settings = LiveEvalSettings.TryRead(static name => name switch
        {
            "HPD_TOOLGRAPH_EVAL_LIVE" => "1", "HPD_TOOLGRAPH_EVAL_MODEL" => "m", "GOOGLE_API_KEY" => FakeKey, "HPD_TOOLGRAPH_EVAL_MAX_RPM" => "12", _ => null
        }, out _);
        Assert.Equal(12, settings!.MaxRequestsPerMinute);
    }

    private static HttpRequestException Http429WithData(string retryAfter)
    {
        var exception = new HttpRequestException("Too Many Requests", null, HttpStatusCode.TooManyRequests);
        exception.Data["Retry-After"] = retryAfter;
        return exception;
    }

    /// <summary>A clock a wait moves forward, so pacing and waits cost no real time.</summary>
    private sealed class FakeClock
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Waited { get; private set; }

        public DateTimeOffset Now() => _now;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            _now += delay;
            Waited += delay;
            return Task.CompletedTask;
        }
    }

    /// <summary>Answers every request with a short text and notes when it was sent.</summary>
    private sealed class Stamping(List<DateTimeOffset> times, FakeClock clock) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            times.Add(clock.Now());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            times.Add(clock.Now());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(429, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    public void TheErrorsThatAreRetried(int status, bool transient) =>
        Assert.Equal(transient ? EvalProviderErrors.Kind.Transient : EvalProviderErrors.Kind.Other, EvalProviderErrors.Classify(Http(status)));

    [Theory]
    [InlineData("Resource has been exhausted (e.g. check quota).", true)]
    [InlineData("Rate limit reached for requests", true)]
    [InlineData("The service is currently unavailable (503)", true)]
    [InlineData("Invalid argument: unknown field", false)]
    public void TheTextOfAnErrorTellsTransientFromOther(string message, bool transient) =>
        Assert.Equal(transient ? EvalProviderErrors.Kind.Transient : EvalProviderErrors.Kind.Other, EvalProviderErrors.Classify(new InvalidOperationException(message)));

    [Fact(Timeout = 180_000)]
    public async Task AProviderFailureEndsOnlyThatTask_TheRunContinuesAndReportsThemApart()
    {
        var tasks = EvalTasks.All.Take(3).ToList();
        var delays = new List<TimeSpan>();
        // The first request of the run fails four times (three attempts and one more for the next task's first attempt would fail
        // too if it were not for the queue): the first task is a provider failure, the others run.
        var results = await ToolGraphEvalRunner.RunAsync(tasks, [EvalConfig.DiagramAndMinimalSchema],
            (task, _) => Guard(task == tasks[0]
                ? new Flaky(ReplayModel.Create(task.Script), Http(503), Http(503), Http(503))
                : ReplayModel.Create(task.Script), delays),
            options: new EvalRunOptions("fake-model"));

        Assert.Equal([EvalStatus.ProviderFailure, EvalStatus.Passed, EvalStatus.Passed], results.Select(static r => r.Status));
        var markdown = EvalReport.ToMarkdown(results);
        Assert.Contains("| fake-model | diagram + minimal schema | 3 | 2 | 0 | 1 |", markdown);
        Assert.Contains("PROVIDER FAILURE", markdown);
        Assert.Contains("## Provider failures", markdown);
        Assert.Contains($"- {tasks[0].Id} (fake-model, diagram + minimal schema): transient after 3 attempt(s)", markdown);
    }

    // ── The whole live path with a fake client: files, model names, secrets, replay ──

    [Fact(Timeout = 240_000)]
    public async Task TheLivePath_WithAFakeClient_WritesPerModelFiles_AndNoSecretReachesAnOutput()
    {
        var tasks = EvalTasks.All.Take(2).ToList();
        var delays = new List<TimeSpan>();
        // The model echoes the key in a provider error (as some SDKs do in a request URL): it must not reach any file.
        var failing = true;
        EvalLive.CreateClient create = (model, key, _) =>
        {
            Assert.Equal(FakeKey, key);
            IChatClient client = new RoutingModel(tasks, failing
                ? [new HttpRequestException($"Server error at https://example.test/v1/models/{model}:generateContent?key={FakeKey}", null, HttpStatusCode.InternalServerError),
                   new HttpRequestException($"again key={FakeKey}", null, HttpStatusCode.InternalServerError),
                   new HttpRequestException($"again {FakeKey}", null, HttpStatusCode.InternalServerError)]
                : []);
            failing = false;
            return ValueTask.FromResult(client);
        };
        foreach (var model in new[] { "model-a", "model-b" })
        {
            var settings = new LiveEvalSettings(model, FakeKey, _directory);
            var results = await EvalLive.RunAsync(settings, create, Options(delays), tasks);
            Assert.Equal(tasks.Count * EvalConfig.All.Count, results.Count);
            Assert.All(results, result => Assert.Equal(model, result.Model));
            failing = true;
        }

        var files = Directory.GetFiles(_directory).Select(file => Path.GetFileName(file)!).Order().ToArray();
        Assert.Equal(["toolgraph-eval-model-a.md", "toolgraph-eval-model-b.md", "toolgraph-eval-recorded-model-a.json", "toolgraph-eval-recorded-model-b.json"], files);
        foreach (var file in Directory.GetFiles(_directory))
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(FakeKey, text);
            Assert.DoesNotContain("AIza", text);
            Assert.DoesNotContain("key=", text);
            Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
        }
        var report = await File.ReadAllTextAsync(Path.Combine(_directory, "toolgraph-eval-model-a.md"));
        Assert.Contains("| model-a | diagram + minimal schema |", report);
        Assert.True(report.Contains("[redacted]", StringComparison.Ordinal), report);
    }

    [Fact(Timeout = 240_000)]
    public async Task ARecordedLivePath_ReplaysOffline()
    {
        var tasks = EvalTasks.All.Where(static t => t.Id is "each-over-list" or "read-then-write").ToList();
        var settings = new LiveEvalSettings("replay-model", FakeKey, _directory);
        EvalLive.CreateClient create = (_, _, _) => ValueTask.FromResult<IChatClient>(new RoutingModel(tasks, []));
        var live = await EvalLive.RunAsync(settings, create, Options([]), tasks);
        Assert.All(live, static r => Assert.True(r.Passed, r.Failure));

        using var recording = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, EvalFiles.Recording("replay-model"))));
        foreach (var entry in recording.RootElement.EnumerateArray())
        {
            var task = tasks.Single(t => t.Id == entry.GetProperty("TaskId").GetString());
            var turns = entry.GetProperty("Turns").Deserialize<List<ScriptTurn>>()!;
            var config = EvalConfig.All.Single(c => c.Name == entry.GetProperty("Config").GetString());
            var replayed = await ToolGraphEvalRunner.RunTaskAsync(task, config, ReplayModel.Create(turns));
            Assert.True(replayed.Passed, $"{task.Id} [{config.Name}]: {replayed.Failure}");
        }
        // Every task was recorded under all three configurations, the baseline's under its own name.
        Assert.Equal(tasks.Count * EvalConfig.All.Count, recording.RootElement.GetArrayLength());
        Assert.Equal(tasks.Count, recording.RootElement.EnumerateArray().Count(static e => e.GetProperty("Config").GetString() == EvalConfig.Baseline.Name));
    }

    [Fact(Timeout = 240_000)]
    public async Task TheLivePath_RunsTheBaselineAlongsideBothGraphConfigurations_AndReportsItsProviderFailuresApart()
    {
        var tasks = EvalTasks.All.Where(static t => t.Id is "read-then-write" or "each-over-hits" or "large-result-feeds-step").ToList();
        var settings = new LiveEvalSettings("model-x", FakeKey, _directory);
        // The first three requests (the first task under the first configuration) fail with a transient error: three attempts.
        EvalLive.CreateClient create = (_, _, _) => ValueTask.FromResult<IChatClient>(new RoutingModel(tasks, [Http(503), Http(503), Http(503)]));
        var results = await EvalLive.RunAsync(settings, create, Options([]), tasks);

        Assert.Equal(tasks.Count * 3, results.Count);
        Assert.Equal(EvalStatus.ProviderFailure, results[0].Status);
        var baseline = results.Where(static r => r.Config == EvalConfig.Baseline.Name).ToList();
        Assert.Equal(tasks.Count, baseline.Count);
        Assert.All(baseline, static r => { Assert.True(r.Passed, r.Failure); Assert.False(r.UsedGraph); Assert.Equal(0, r.GraphToolTokens); });
        var report = await File.ReadAllTextAsync(Path.Combine(_directory, EvalFiles.Report("model-x")));
        Assert.Contains("| model-x | baseline (no graph) | 3 | 3 | 0 | 0 |", report);
        Assert.Contains("| model-x | diagram + minimal schema | 3 | 2 | 0 | 1 |", report);
        Assert.Contains("- read-then-write (model-x, diagram + minimal schema): transient after 3 attempt(s)", report);
        // The task the provider could not answer is left out of the comparison, not counted against either side.
        Assert.Contains("## Graph vs baseline: model-x", report);
        Assert.Contains("2 task(s) the provider answered in both", report);
        Assert.DoesNotContain("| read-then-write | pass | pass |", report);
    }

    // ── Report: mistakes, tokens ──

    [Fact]
    public void ThePlanMistakes_AreGroupedByCode_WithAtMostThreeExamples()
    {
        var rejections = Enumerable.Range(1, 5).Select(i => new PlanRejection("unknown_tool", $"steps[{i}].call", $"No tool 'X{i}'.", $"{{\"steps\":[{{\"call\":\"X{i}\"}}]}}")).ToList();
        rejections.Add(new PlanRejection("type_mismatch", "steps[0].args.id", "5 is integer, but string is expected here.", "{\"steps\":[]}"));
        var results = new[] { Result("t1", "m", "c") with { Rejections = rejections, RejectionCodes = [.. rejections.Select(static r => r.Code)] } };

        var markdown = EvalReport.ToMarkdown(results);

        Assert.Contains("### `unknown_tool` (5)", markdown);
        Assert.Contains("### `type_mismatch` (1)", markdown);
        Assert.Equal(3, markdown.Split('\n').Count(static line => line.StartsWith("- t1 (m, c) at `steps[", StringComparison.Ordinal) && line.Contains("No tool", StringComparison.Ordinal)));
        Assert.Contains("`{\"steps\":[{\"call\":\"X1\"}]}`", markdown);
        Assert.True(markdown.IndexOf("`unknown_tool`", StringComparison.Ordinal) < markdown.IndexOf("`type_mismatch`", StringComparison.Ordinal), "the most common code is first");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARejectedPlan_IsCollectedWithItsCodeAndThePlanText()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");
        var script = new[] { ScriptTurn.Plan("""{"steps":[{"call":"NoSuchTool","args":{}}]}"""), ScriptTurn.Say("I could not do it.") };

        var result = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(script));

        Assert.NotEmpty(result.Rejections);
        var rejection = result.Rejections[0];
        Assert.Equal(result.RejectionCodes[0], rejection.Code);
        Assert.Contains("NoSuchTool", rejection.Plan);
        Assert.Contains("NoSuchTool", EvalReport.ToMarkdown([result]));
    }

    [Fact(Timeout = 120_000)]
    public async Task TokensComeFromProviderUsageWhenPresent_AndAreEstimatedAndMarkedWhenNot()
    {
        var task = EvalTasks.All.Single(static t => t.Id == "read-then-write");

        var reported = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, new UsageClient(ReplayModel.Create(task.Script))
            .WithStreamingUsageSemantics(new ProviderStreamingUsageSemanticsDeclaration(ProviderClientFamily.Chat, UsageUpdateSemantics.FinalOnly, "eval/usage-client", "eval-final-usage")));
        var estimated = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(task.Script));

        Assert.False(reported.TokensEstimated);
        Assert.Equal(100L * reported.ModelRequests, reported.InputTokens);
        Assert.Equal(10L * reported.ModelRequests, reported.OutputTokens);
        Assert.True(estimated.TokensEstimated);
        Assert.True(estimated.InputTokens > estimated.OutputTokens && estimated.OutputTokens > 0);
        Assert.Contains($"| {100L * reported.ModelRequests} | {10L * reported.ModelRequests} |", EvalReport.ToMarkdown([reported]));
        Assert.Contains($"~{estimated.InputTokens}", EvalReport.ToMarkdown([estimated]));
    }

    // ── Helpers ──

    private static EvalGuardOptions Options(List<TimeSpan> delays) =>
        new(Delay: (delay, _) => { delays.Add(delay); return Task.CompletedTask; }, Pacer: EvalRequestPacer.None);

    private static ProviderGuardChatClient Guard(IChatClient inner, List<TimeSpan> delays) => new(inner, Options(delays));

    private static HttpRequestException Http(int status) => new($"Response status code does not indicate success: {status}.", null, (HttpStatusCode)status);

    private static EvalTaskResult Result(string task, string model, string config) =>
        new(task, config, false, "x", true, 1, 0, 1, false, false, [], 1, 0, 0, 0, 0, [], []) { Model = model };

    /// <summary>Throws the given exceptions on its first calls, then answers like the model it wraps.</summary>
    private sealed class Flaky(IChatClient? inner, params Exception[] failures) : IChatClient
    {
        private readonly Queue<Exception> _failures = new(failures);
        private int _calls;

        public int Calls => _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (_failures.TryDequeue(out var failure)) throw failure;
            return inner!.GetResponseAsync(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            if (_failures.TryDequeue(out var failure)) throw failure;
            await foreach (var update in inner!.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => inner?.GetService(serviceType, serviceKey);

        public void Dispose() => inner?.Dispose();
    }

    /// <summary>Answers with a finish reason and nothing else.</summary>
    private sealed class FinishReasonClient(ChatFinishReason reason) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")) { FinishReason = reason });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "") { FinishReason = reason };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>Adds provider usage (100 in, 10 out) to every answer of the client it wraps.</summary>
    private sealed class UsageClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 };
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
                yield return update;
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 })] };
        }
    }

    /// <summary>
    /// One client for every run, like a live client: a run (a request with only the system and user messages) starts the scripted
    /// model of the task whose prompt it is. Its first requests fail with <paramref name="firstRequestFailures"/>.
    /// </summary>
    private sealed class RoutingModel(IReadOnlyList<EvalTask> tasks, Exception[] firstRequestFailures) : IChatClient
    {
        private readonly Queue<Exception> _failures = new(firstRequestFailures);
        private IChatClient? _current;

        private IChatClient Route(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            if (_failures.TryDequeue(out var failure))
                throw failure;
            var list = messages.ToList();
            var starting = list.All(static message => message.Role != ChatRole.Assistant && message.Role != ChatRole.Tool);
            if (!starting && _current is not null)
                return _current;
            var prompt = list.Last(static message => message.Role == ChatRole.User).Text;
            var task = tasks.Single(t => t.Prompt == prompt);
            // A request that offers the graph tool is a graph run; without it (the baseline) the model calls the tools itself.
            var graph = options?.Tools?.Any(static tool => tool.Name == HPD.Agent.ToolGraph.ToolGraphTool.Name) == true;
            return _current = ReplayModel.Create(graph ? task.Script : task.DirectScript);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Route(messages, options).GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Route(messages, options).GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
