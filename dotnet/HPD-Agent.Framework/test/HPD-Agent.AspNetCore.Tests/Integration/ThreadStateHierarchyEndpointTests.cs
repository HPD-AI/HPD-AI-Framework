using System.Net;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary><c>/state?hierarchy=</c> returns the requests pending on every thread the same event stream observes.</summary>
public sealed class ThreadStateHierarchyEndpointTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly HPDAgentHost _host;

    public ThreadStateHierarchyEndpointTests(TestWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
        _host = factory.Server.Services.GetRequiredService<HPDAgentHost>();
    }

    [Fact]
    public async Task GetState_WithHierarchy_ReturnsASubagentsPendingRequestWithItsThread()
    {
        var runtime = _host.Runtime;
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);
        var agent = await runtime.GetAgentAsync(null);
        var controller = ThreadExecutionControllerRegistry.For(_host.Store);
        var acquired = await controller.TryAcquireAsync(
            new ThreadExecutionStartRequest(child, Guid.NewGuid().ToString("N"), agent));
        acquired.Acquired.Should().BeTrue();
        await _host.Store.AppendThreadEventsAsync(child,
        [
            new PermissionRequestEvent(
                "permission-child",
                "call-child",
                "test",
                PermissionDomains.ToolExecution,
                null,
                null,
                null,
                null,
                null,
                [new PermissionChoice("allow_once", "Allow once", PermissionDecisionKind.Allow)])
            {
                SessionId = child.SessionId,
                ThreadId = child.ThreadId,
                ThreadExecutionId = acquired.Lease!.ThreadExecutionId
            }
        ]);

        try
        {
            using var exact = await GetStateAsync($"/sessions/{sessionId}/threads/{main.ThreadId}/state");
            exact.RootElement.GetProperty("pendingRequests").GetArrayLength().Should().Be(0);

            using var observed = await GetStateAsync(
                $"/sessions/{sessionId}/threads/{main.ThreadId}/state?hierarchy=threadAndDescendants");
            var pending = observed.RootElement.GetProperty("pendingRequests").EnumerateArray().Should().ContainSingle().Subject;
            pending.GetProperty("thread").GetProperty("sessionId").GetString().Should().Be(sessionId);
            pending.GetProperty("thread").GetProperty("threadId").GetString().Should().Be(child.ThreadId);
            pending.GetProperty("request").GetProperty("requestId").GetString().Should().Be("permission-child");
        }
        finally
        {
            await controller.ReleaseAsync(
                acquired.Lease!, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Cancelled));
        }
    }

    [Fact]
    public async Task GetState_WithAnUnknownHierarchy_IsABadRequest()
    {
        var first = (await _host.Runtime.CreateSessionAsync()).Key;

        var response = await _client.GetAsync($"/sessions/{first.SessionId}/threads/{first.ThreadId}/state?hierarchy=everything");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("InvalidEventHierarchy");
    }

    private async Task<JsonDocument> GetStateAsync(string path)
    {
        var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }
}
