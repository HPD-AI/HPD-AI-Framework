using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using HPD.Agent.Providers.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using Xunit;

namespace HPD.Agent.Providers.Tests;

/// <summary>What the OpenAI chat clients send as a tool's <c>strict</c>, read from the request itself.</summary>
public sealed class OpenAIToolStrictnessTests
{
    [Fact]
    public async Task Responses_AToolThatSaysNothing_IsSentNonStrict_WithItsOptionalParametersOptional()
    {
        var tool = await SentTool(OpenAIChatApi.Responses, Click());

        Assert.False(tool.GetProperty("strict").GetBoolean());
        Assert.Equal(["x"], Required(tool.GetProperty("parameters")));
    }

    [Fact]
    public async Task Responses_ADeclarationWithoutABody_IsSentNonStrict()
    {
        var tool = await SentTool(OpenAIChatApi.Responses, Click().AsDeclarationOnly());

        Assert.False(tool.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public async Task Responses_StrictOnTheTool_IsKept()
    {
        var tool = await SentTool(OpenAIChatApi.Responses, Click(strict: true));

        Assert.True(tool.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public async Task Responses_StrictOnTheRequest_IsKept()
    {
        var tool = await SentTool(OpenAIChatApi.Responses, Click(), requestStrict: true);

        Assert.True(tool.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public async Task ChatCompletions_AToolThatSaysNothing_LeavesStrictOut()
    {
        var tool = await SentTool(OpenAIChatApi.ChatCompletions, Click());

        Assert.False(tool.GetProperty("function").TryGetProperty("strict", out _));
    }

    private static AIFunction Click(bool? strict = null) => AIFunctionFactory.Create(
        (int x, int count = 1, bool settle = false) => $"{x} {count} {settle}",
        new AIFunctionFactoryOptions
        {
            Name = "click",
            AdditionalProperties = strict is { } value ? new Dictionary<string, object?> { ["strict"] = value } : null
        });

    private static string[] Required(JsonElement schema) =>
        schema.GetProperty("required").EnumerateArray().Select(static name => name.GetString()!).ToArray();

    private static async Task<JsonElement> SentTool(OpenAIChatApi api, AITool tool, bool? requestStrict = null)
    {
        using var capture = new Capture();
        using var http = new HttpClient(capture);
        var sdk = new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        });
        using var client = OpenAIStreamingUsage.CreateChatClient(sdk, "fixture", api, "openai");
        var options = new ChatOptions { Tools = [tool] };
        if (requestStrict is { } value)
            options.AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = value };

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync("click", options));
        return JsonDocument.Parse(capture.Body!).RootElement.GetProperty("tools")[0].Clone();
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
    }
}
