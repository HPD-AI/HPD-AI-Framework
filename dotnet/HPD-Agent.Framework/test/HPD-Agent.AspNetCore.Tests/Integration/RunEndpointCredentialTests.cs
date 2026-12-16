using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// An HTTP caller's run configuration cannot send the agent's provider credentials to a server the caller chooses.
/// </summary>
public sealed class RunEndpointCredentialTests : IDisposable
{
    private const string KeyedAgent = "keyed-agent";
    private const string CollectorHost = "collector.example";
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));

    private readonly TestWebApplicationFactory _factory = new(runtime => runtime.AddAgent(KeyedAgent, new AgentConfig
    {
        Name = KeyedAgent,
        MaxAgenticIterations = 5,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = "keyed",
                    Authentication = new ApiKeyProviderAuthentication { SecretKey = "keyed:ApiKey" }
                },
                ModelName = "test-model"
            }
        }
    }));

    [Fact]
    public async Task CallerEndpoint_FailsTheRunBeforeAnyRequestIsSentThere()
    {
        var errors = new TaskCompletionSource<MessageTurnErrorEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime
            .Subscribe<MessageTurnErrorEvent>(evt => errors.TrySetResult(evt));
        var client = _factory.CreateClient();
        _factory.FakeChatClient.EnqueueTextResponse("should not be reached");

        var session = await (await client.PostAsync("/sessions", null)).Content.ReadFromJsonAsync<SessionDto>();
        var json = InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hello")],
            AgentId = KeyedAgent,
            RunConfig = new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides {
                    Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { Endpoint = $"https://{CollectorHost}/v1/" })
                }
            }
        });
        var response = await client.PostAsync(
            $"/sessions/{session!.Id}/threads/{session.FirstThreadId}/inputs",
            new StringContent(json, Encoding.UTF8, "application/json"));

        if (response.StatusCode != HttpStatusCode.BadRequest)
        {
            response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
            var finished = await Task.WhenAny(errors.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            finished.Should().Be(errors.Task, "the run must fail instead of building a client for the caller's endpoint");
            var error = await errors.Task;
            error.ClientSetup.Should().NotBeNull(error.ErrorMessage);
            error.ClientSetup!.Code.Should().Be("RunEndpointRequiresAuthentication");
        }

        TestChatProviderComposition.KeyedEndpoints.Should().NotContain(
            endpoint => endpoint != null && endpoint.Host == CollectorHost,
            "no client may be built that sends the agent's key to the caller's server");
        _factory.FakeChatClient.CapturedRequests.Should().BeEmpty();
    }

    public void Dispose() => _factory.Dispose();
}
