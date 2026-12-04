using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HPD.Agent.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;

namespace HPD.Agent.Workflows.AspNetCore.Tests;

public sealed class WorkflowApiTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private sealed class Echo : IChatClient
    {
        public void Dispose() { }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("echo", null, "model") : null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "wrote it")
                { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }
    }

    private static async Task<(WebApplication App, HttpClient Client)> Start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHPDAgentRuntime(runtime => runtime
            .WithEventApplicationIdentity(typeof(WorkflowApiTests).Assembly.GetName().Name!)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(new Echo()), isDefault: true)
            .AddWorkflow("code", AgentWorkflow.Create("code").AddAgent("write", "writer").Start("write")));
        var app = builder.Build();
        app.MapHPDAgent();
        app.MapHPDWorkflowApi();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static object Post(bool approval = false) => new
    {
        graphId = "post",
        name = "post",
        start = new[] { "write" },
        nodes = new
        {
            write = approval
                ? (object)new { agentId = "writer", approval = new { message = "Publish?" } }
                : new { agentId = "writer" }
        }
    };

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> Until(HttpClient client, string url, string state)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (true)
        {
            var status = await Json(await client.GetAsync(url, deadline.Token), HttpStatusCode.OK);
            if (status.GetProperty("state").GetString() == state)
                return status;
            await Task.Delay(30, deadline.Token);
        }
    }

    private static string Status(JsonElement run) =>
        $"/sessions/{run.GetProperty("sessionId").GetString()}/workflow-runs/{run.GetProperty("runId").GetString()}";

    [Fact]
    public async Task DefinitionsAreCreatedReadChangedAndDeleted()
    {
        var (app, client) = await Start();
        await using var _ = app;

        var created = await Json(
            await client.PostAsJsonAsync("/workflows", new { id = "post", config = Post() }), HttpStatusCode.Created);
        Assert.Equal("Stored", created.GetProperty("source").GetString());
        Assert.Equal("writer", created.GetProperty("config").GetProperty("nodes").GetProperty("write")
            .GetProperty("agentId").GetString());
        var listed = await Json(await client.GetAsync("/workflows"), HttpStatusCode.OK);
        Assert.Equal(["code", "post"], listed.EnumerateArray().Select(item => item.GetProperty("id").GetString()));

        await Json(await client.PostAsJsonAsync("/workflows", new { id = "post", config = Post() }), HttpStatusCode.Conflict);
        await Json(await client.PostAsJsonAsync("/workflows", new { id = "code", config = Post() }), HttpStatusCode.Conflict);
        var invalid = await Json(
            await client.PostAsJsonAsync("/workflows", new
            {
                id = "bad",
                config = new { graphId = "bad", name = "bad", start = new[] { "a" }, nodes = new { a = new { agentId = "ghost" } } }
            }),
            HttpStatusCode.BadRequest);
        Assert.Contains("ghost", invalid.GetProperty("errors").GetProperty("config")[0].GetString());
        await Json(
            await client.PatchAsJsonAsync("/workflows/post", new { config = Post(true), expectedRevision = "stale" }),
            HttpStatusCode.Conflict);
        var updated = await Json(
            await client.PatchAsJsonAsync("/workflows/post", new
            {
                config = Post(true), expectedRevision = created.GetProperty("revision").GetString()
            }),
            HttpStatusCode.OK);
        Assert.NotEqual(created.GetProperty("revision").GetString(), updated.GetProperty("revision").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/workflows/post")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/workflows/post")).StatusCode);
    }

    [Fact]
    public async Task ARunIsStartedAndItsResultRead()
    {
        var (app, client) = await Start();
        await using var _ = app;

        var run = await Json(
            await client.PostAsJsonAsync("/workflows/code/runs", new { input = "Write." }), HttpStatusCode.Accepted);
        var status = await Until(client, Status(run), "Succeeded");
        var all = await Json(
            await client.GetAsync($"/sessions/{run.GetProperty("sessionId").GetString()}/workflow-runs"), HttpStatusCode.OK);

        Assert.Equal("wrote it", status.GetProperty("output").GetString());
        Assert.Single(all.EnumerateArray());
        await Json(await client.PostAsJsonAsync("/workflows/nothing/runs", new { input = "x" }), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnApprovalIsAnsweredThroughTheThreadInputRoute()
    {
        var (app, client) = await Start();
        await using var _ = app;
        await Json(
            await client.PostAsJsonAsync("/workflows", new { id = "post", config = Post(true) }), HttpStatusCode.Created);
        var host = (HPD.Agent.Hosting.Lifecycle.HPDAgentHost)app.Services.GetService(
            typeof(HPD.Agent.Hosting.Lifecycle.HPDAgentHost))!;
        var asked = new TaskCompletionSource<WorkflowApprovalRequestedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = host.Runtime.Subscribe<WorkflowApprovalRequestedEvent>(evt => asked.TrySetResult(evt));

        var run = await Json(
            await client.PostAsJsonAsync("/workflows/post/runs", new { input = "Write." }), HttpStatusCode.Accepted);
        var request = await asked.Task.WaitAsync(Wait);
        await Until(client, Status(run), "Running");
        // The same envelope a client reads the request in, posted to the response route of the run's root thread.
        var answered = await client.PostAsync(
            $"/sessions/{run.GetProperty("sessionId").GetString()}/threads/{run.GetProperty("rootThreadId").GetString()}/responses",
            new StringContent(
                JsonSerializer.Serialize(new
                {
                    version = "1.0",
                    type = "WORKFLOW_APPROVAL_RESPONSE",
                    requestId = request.RequestId,
                    sourceName = request.SourceName,
                    approved = true
                }),
                System.Text.Encoding.UTF8,
                "application/json"));
        var body = await answered.Content.ReadAsStringAsync();

        Assert.True(answered.IsSuccessStatusCode, $"{(int)answered.StatusCode}: {body}");
        await Until(client, Status(run), "Succeeded");
    }

    [Fact]
    public async Task TheDotNetClientCallsTheSameRoutes()
    {
        var (app, http) = await Start();
        await using var _ = app;
        using var client = new HPD.Agent.Client.HpdWorkflowClient(
            new HPD.Agent.Client.HpdAgentClientOptions(http.BaseAddress!) { HttpClient = http });
        var config = JsonSerializer.SerializeToElement(Post());

        var created = await client.CreateAsync("post", config, "Posts.");
        var updated = await client.UpdateAsync("post", config, created.Revision, "Writes posts.");
        Assert.Equal("Writes posts.", (await client.GetAsync("post"))!.Description);
        Assert.Equal(["code", "post"], (await client.ListAsync()).Select(workflow => workflow.Id));
        var options = new HPD.Agent.Client.HpdWorkflowRunOptions
        {
            IdempotencyKey = "k",
            RunConfigs = JsonSerializer.SerializeToElement(
                new[] { new { node = "write", run = new { clients = new { chat = new { temperature = 0.2 } } } } })
        };
        var run = await client.StartAsync("post", "Write.", options);
        Assert.Equal(run.RunId, (await client.StartAsync("post", "Write.", options)).RunId);
        using var deadline = new CancellationTokenSource(Wait);
        while ((await client.GetRunAsync(run.SessionId, run.RunId, deadline.Token))!.State != "Succeeded")
            await Task.Delay(30, deadline.Token);

        Assert.Equal("wrote it", Assert.Single(await client.ListRunsAsync(run.SessionId)).Output);
        Assert.Null(await client.GetRunAsync(run.SessionId, "nothing"));
        await client.DeleteAsync("post");
        Assert.Null(await client.GetAsync("post"));
        Assert.NotNull(updated);
    }

    [Fact]
    public async Task AScheduledRunIsQueuedOnce_AndCancelled()
    {
        var (app, client) = await Start();
        await using var _ = app;
        async Task<JsonElement> Queue()
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/workflows/code/runs")
            {
                Content = JsonContent.Create(new { input = "later", dueAt = "2999-01-01T00:00:00Z" })
            };
            message.Headers.Add("Idempotency-Key", "once");
            return await Json(await client.SendAsync(message), HttpStatusCode.Accepted);
        }

        var first = await Queue();
        var again = await Queue();
        await Until(client, Status(first), "Unfinished");
        var cancel = $"/workflow-runs/{first.GetProperty("runId").GetString()}/cancel";

        Assert.Equal(first.GetProperty("runId").GetString(), again.GetProperty("runId").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(cancel, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(cancel, null)).StatusCode);
        await Until(client, Status(first), "Cancelled");
        await Json(
            await client.PostAsync($"/workflow-runs/{first.GetProperty("runId").GetString()}/resume", null),
            HttpStatusCode.NotFound);
    }
}
