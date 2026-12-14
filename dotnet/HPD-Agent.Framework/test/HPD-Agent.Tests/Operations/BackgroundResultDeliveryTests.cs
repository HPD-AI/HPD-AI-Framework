using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Operations;

/// <summary>
/// A background operation's result reaches the model in full, as a foreground call of the same tool would give it: through a
/// real agent with a scripted model, a tool the model runs in the background and the operation notification that follows.
/// </summary>
public sealed class BackgroundResultDeliveryTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(5_000)]
    [InlineData(70_000)]
    public async Task ABackgroundJsonResultArrivesIntact_AndEqualsWhatAForegroundCallGives(int length)
    {
        var payload = JsonSerializer.Serialize(new { rows = new string('r', length), n = 3 });
        var client = new FakeChatClient();
        // Foreground call, then a background call of the same tool.
        client.EnqueueToolCall("Report", "fg", Envelope(null));
        client.EnqueueTextResponse("foreground done");
        client.EnqueueToolCall("Report", "bg", Envelope("background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, ReportTool(() => JsonDocument.Parse(payload).RootElement.Clone()));

        await world.RunAsync("foreground");
        await world.RunAsync("background");
        await world.WaitForNotificationAsync(client);

        var foreground = ForegroundResult(client, "fg");
        var notification = Assert.Single(NotificationMessages(client));
        var background = ResultOf(notification);

        Assert.Equal(payload, background);
        Assert.Equal(foreground, background);
        using var parsed = JsonDocument.Parse(background);
        Assert.Equal(length, parsed.RootElement.GetProperty("rows").GetString()!.Length);
        Assert.Equal(3, parsed.RootElement.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task ABackgroundTextResultOver64KiBArrivesWhole_AndTheNotificationIsNotSuppressed()
    {
        var text = string.Concat(Enumerable.Range(0, 30_000).Select(i => $"line {i}\n"));
        Assert.True(text.Length > 64 * 1024);
        var client = new FakeChatClient();
        client.EnqueueToolCall("Report", "bg", Envelope("background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        var suppressed = new List<string>();
        await using var world = await World.BuildAsync(client, ReportTool(() => text));
        using var subscription = world.Runtime.EventCoordinator.Subscribe<AgentOperationNotificationSuppressedEvent>(
            evt => { lock (suppressed) suppressed.Add(evt.Reason); return ValueTask.CompletedTask; });

        await world.RunAsync("go");
        await world.WaitForNotificationAsync(client);

        Assert.Equal(text, ResultOf(Assert.Single(NotificationMessages(client))));
        // Progress is not delivered by default; nothing is dropped for being invalid or too large.
        Assert.DoesNotContain("invalid-notification-payload", suppressed);
    }

    [Fact]
    public async Task AFailedBackgroundToolDeliversItsWholeMessage()
    {
        var message = "boom: " + string.Concat(Enumerable.Repeat("reason ", 2_000));
        var client = new FakeChatClient();
        client.EnqueueToolCall("Report", "bg", Envelope("background"));
        client.EnqueueTextResponse("started");
        client.EnqueueTextResponse("noted");
        await using var world = await World.BuildAsync(client, ReportTool(() => throw new InvalidOperationException(message)));

        await world.RunAsync("go");
        await world.WaitForNotificationAsync(client);

        var notification = Assert.Single(NotificationMessages(client));
        Assert.Contains("status=\"failed\"", notification);
        Assert.Equal(message, ResultOf(notification));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Envelope(string? mode)
    {
        var json = mode is null
            ? """{"arguments":{}}"""
            : $$$"""{"arguments":{},"invocation":{"mode":"{{{mode}}}"}}""";
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
    }

    private static AIFunction ReportTool(Func<object> produce) => HPDAIFunctionFactory.Create(
        (_, _, _) => Task.FromResult<object?>(produce()),
        new HPDAIFunctionFactoryOptions
        {
            Name = "Report",
            Description = "Returns a report.",
            InvocationModePolicy = AgentInvocationModePolicy.ModelChoice,
            FunctionPermission = new AIFunctionPermissionDeclaration
            {
                RequiresPermission = false, Authority = "function/Report", Source = PermissionDeclarationSource.FrameworkDefault
            },
            SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
        });

    private static string ForegroundResult(FakeChatClient client, string callId)
    {
        var result = client.CapturedRequests
            .SelectMany(request => request)
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
            .First(content => content.CallId == callId).Result;
        return result switch { JsonElement element => element.GetRawText(), string text => text, _ => result?.ToString() ?? "" };
    }

    private static List<string> NotificationMessages(FakeChatClient client) => client.CapturedRequests
        .SelectMany(request => request)
        .Where(message => message.Role == ChatRole.System && message.Text.Contains("<agent-operation-notifications>", StringComparison.Ordinal))
        .Select(message => message.Text)
        .Distinct()
        .ToList();

    private static string ResultOf(string message)
    {
        const string open = "<result>\n";
        const string close = "\n</result>";
        var start = message.IndexOf(open, StringComparison.Ordinal) + open.Length;
        return message[start..message.LastIndexOf(close, StringComparison.Ordinal)];
    }

    private sealed class World : IAsyncDisposable
    {
        private string _sessionId = "";
        public AgentRuntime Runtime { get; private init; } = null!;

        public static async Task<World> BuildAsync(FakeChatClient client, AIFunction tool)
        {
            var config = new AgentConfig { Name = "bg-result" };
            config.Clients.Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
                ModelName = "test-model",
                Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat")
            };
            config.MaxAgenticIterations = 10;
            // A foreground call's result is held to the model-facing inline limit (64 KiB by default); raised so the two modes compare.
            config.ToolOutputs = new ToolOutputConfig { MaxInlineResultBytes = 1 << 20 };
            config.Functions.Add(tool);
            var runtime = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(client))
                .WithEventComposition(TestEventApplication.Composition)
                .AddAgent(config.Name, config).BuildAsync(CancellationToken.None);
            return new World { Runtime = runtime, _sessionId = (await runtime.CreateSessionAsync()).SessionId };
        }

        public Task<AgentTurnResult> RunAsync(string text) =>
            Runtime.RunAsync(text, _sessionId, cancellationToken: new CancellationTokenSource(Limit).Token);

        /// <summary>Waits until the model was given the operation's notification (in the turn that ran, or the one it started).</summary>
        public async Task WaitForNotificationAsync(FakeChatClient client)
        {
            var deadline = DateTimeOffset.UtcNow + Limit;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (NotificationMessages(client).Count > 0) return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"The model was asked {client.CapturedRequests.Count} times and never given the notification.");
        }

        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
}
