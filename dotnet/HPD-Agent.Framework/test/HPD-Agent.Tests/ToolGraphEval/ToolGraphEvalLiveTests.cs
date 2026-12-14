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
            Assert.Equal(tasks.Count * 2, results.Count);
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
            var replayed = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, ReplayModel.Create(turns));
            Assert.True(replayed.Passed, $"{task.Id}: {replayed.Failure}");
        }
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

        var reported = await ToolGraphEvalRunner.RunTaskAsync(task, EvalConfig.DiagramAndMinimalSchema, new UsageClient(ReplayModel.Create(task.Script)));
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
        new(Delay: (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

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

        private IChatClient Route(IEnumerable<ChatMessage> messages)
        {
            if (_failures.TryDequeue(out var failure))
                throw failure;
            var list = messages.ToList();
            var starting = list.All(static message => message.Role != ChatRole.Assistant && message.Role != ChatRole.Tool);
            if (!starting && _current is not null)
                return _current;
            var prompt = list.Last(static message => message.Role == ChatRole.User).Text;
            return _current = ReplayModel.Create(tasks.Single(t => t.Prompt == prompt).Script);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Route(messages).GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Route(messages).GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
