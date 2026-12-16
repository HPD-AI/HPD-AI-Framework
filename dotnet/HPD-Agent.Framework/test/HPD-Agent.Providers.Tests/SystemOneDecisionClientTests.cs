#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.Providers.Ollama;
using HPD.Agent.Providers.OpenRouter;
using HPD.Agent.Providers.TypeSafe;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// <see cref="SystemOneDecisionClient"/> speaks the System One decisions protocol, and the Ollama, OpenRouter and
/// TypeSafe providers create it.
/// </summary>
public sealed class SystemOneDecisionClientTests
{
    private const string FullResponse = """
        {
          "model": "jev-1.14.0",
          "answers": {
            "refund": { "type": "noul", "noul": 0.91 },
            "team": { "type": "choice", "choice": "billing", "confidence": 0.8,
                      "probabilities": { "billing": 0.8, "bugs": 0.2 } },
            "urgency": { "type": "score", "score": 1.4, "confidence": 0.6,
                         "probabilities": { "0": 0.1, "1": 0.4, "2": 0.5 },
                         "legend": { "0": "not urgent", "2": "now" } }
          },
          "usage": { "input_tokens": 466, "output_tokens": 59 }
        }
        """;

    [Fact]
    public async Task ARequest_IsSentInTheSystemOneShape()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "jev-latest");

        await client.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://api.example.test/v1/systemone", sent.Uri.ToString());
        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal("jev-latest", (string)body["model"]!);
        Assert.Equal("Please refund my blender.", (string)body["state"]!);
        Assert.Equal(["state", "model", "questions"], body.AsObject().Select(property => property.Key));
        var questions = body["questions"]!.AsObject();
        Assert.Equal(["refund", "team", "urgency"], questions.Select(question => question.Key));
        Assert.Equal(
            """{"type":"noul","instructions":"Does the customer want a refund?","criteria":{"true":"They ask for money back.","false":"They do not."}}""",
            questions["refund"]!.ToJsonString());
        Assert.Equal(
            """{"type":"choice","instructions":"Which team handles this?","criteria":{"billing":"Payments and refunds.","bugs":"Defects."}}""",
            questions["team"]!.ToJsonString());
        Assert.Equal(
            """{"type":"score","instructions":"How urgent is it?","criteria":["Not urgent.","Soon.","Now."]}""",
            questions["urgency"]!.ToJsonString());
    }

    [Fact]
    public async Task Answers_AreMappedToMicrosoftExtensionsAI()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "jev-latest");

        var response = await client.GetDecisionAsync(Request());

        Assert.Equal("jev-1.14.0", response.ModelId);
        Assert.Equal((466L, 59L, 525L), (response.Usage!.InputTokenCount, response.Usage.OutputTokenCount, response.Usage.TotalTokenCount));
        Assert.Equal(0.91, Assert.IsType<BinaryDecisionAnswer>(response.GetAnswer("refund")).TrueProbability);

        var team = Assert.IsType<ChoiceDecisionAnswer>(response.GetAnswer("team"));
        Assert.Equal("billing", team.SelectedCandidateId);
        Assert.Equal([("billing", 0.8), ("bugs", 0.2)], team.Probabilities.Select(p => (p.Id, p.Value)));
        Assert.Equal(0.8, team.AdditionalProperties![SystemOneDecisionClient.ConfidenceKey]);

        var urgency = Assert.IsType<ScoreDecisionAnswer>(response.GetAnswer("urgency"));
        Assert.Equal(1.4, urgency.Score);
        Assert.Equal([("low", 0.1), ("medium", 0.4), ("high", 0.5)], urgency.Probabilities.Select(p => (p.Id, p.Value)));
        Assert.Equal(0.6, urgency.AdditionalProperties![SystemOneDecisionClient.ConfidenceKey]);
        var legend = Assert.IsType<Dictionary<string, JsonElement>>(urgency.AdditionalProperties[SystemOneDecisionClient.LegendKey]);
        Assert.Equal(["low", "high"], legend.Keys);
        Assert.Equal("now", legend["high"].GetString());
        Assert.IsType<JsonElement>(urgency.RawRepresentation);
    }

    [Fact]
    public async Task AScoreOutsideTheScale_IsClampedToTheLevels()
    {
        var server = new FakeServer("""
            { "model": "m", "answers": { "urgency": { "type": "score", "score": 7.5, "probabilities": { "0": 0, "1": 0, "2": 1.0 } } } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Urgency()]) { Contents = [new TextContent("x")] });

        Assert.Equal(2d, Assert.IsType<ScoreDecisionAnswer>(response.GetAnswer("urgency")).Score);
        Assert.Null(response.Usage);
    }

    [Fact]
    public async Task AQuestionTheResponseLeavesOut_IsUnanswered()
    {
        var server = new FakeServer("""{ "model": "m", "answers": { "refund": { "type": "noul", "noul": 0.1 } } }""");
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var response = await client.GetDecisionAsync(Request());

        var team = Assert.IsType<UnansweredDecisionAnswer>(response.GetAnswer("team"));
        Assert.Equal(DecisionKind.Choice, team.Kind);
        Assert.IsType<UnansweredDecisionAnswer>(response.GetAnswer("urgency"));
    }

    [Theory]
    [InlineData("""{ "answers": { "refund": { "type": "choice", "choice": "billing" } } }""", "does not match")]
    [InlineData("""{ "answers": { "team": { "type": "choice", "choice": "sales" } } }""", "not a candidate")]
    [InlineData("""{ "answers": { "refund": { "type": "noul", "noul": 1.5 } } }""", "not a probability")]
    [InlineData("""{ "model": "m" }""", "no answers")]
    [InlineData("""not json""", "not JSON")]
    public async Task AnInvalidResponse_Throws(string payload, string reason)
    {
        var server = new FakeServer(payload);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync(Request()));

        Assert.Contains(reason, failure.Message);
    }

    [Fact]
    public async Task ARefusal_IsAnUnansweredDecisionWithTheRefusalReason()
    {
        var server = new FakeServer("""
            { "model": "liquid/d1.2", "answers": { "refund": { "type": "refusal" } }, "usage": { "input_tokens": 39, "output_tokens": 0 } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "openrouter", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Refund()]) { Contents = [new TextContent("x")] });

        var refused = Assert.IsType<UnansweredDecisionAnswer>(response.GetAnswer("refund"));
        Assert.Equal(DecisionUnansweredReason.Refusal, refused.Reason);
        Assert.Equal(DecisionKind.Binary, refused.Kind);
    }

    [Fact]
    public async Task CachedInputTokens_AreReported()
    {
        var server = new FakeServer("""
            { "model": "m", "answers": { "refund": { "type": "noul", "noul": 0.97 } },
              "usage": { "input_tokens": 39, "output_tokens": 0, "input_tokens_details": { "cached_tokens": 25 } } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "openrouter", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Refund()]) { Contents = [new TextContent("x")] });

        Assert.Equal((39L, 25L), (response.Usage!.InputTokenCount, response.Usage.CachedInputTokenCount));
    }

    [Fact]
    public async Task KeysABackendAdds_AreIgnored()
    {
        // Laya adds keys of its own to the body and to each answer.
        var server = new FakeServer("""
            { "model": "laya-rl-agent",
              "answers": {
                "refund": { "type": "noul", "noul": 0.91, "confidence": 0.91, "answer_confidence": 0.91, "action": { "act_probability": 1.0 } },
                "team": { "type": "choice", "choice": "billing", "probabilities": { "billing": 0.93, "bugs": 0.07 },
                          "confidence": 0.63, "answer_confidence": 0.93, "action": { "act_probability": 1.0 } } },
              "usage": { "input_tokens": 74, "output_tokens": 0 },
              "routing": { "model": "english", "reason": "English Latin text" } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Refund(), Team()]) { Contents = [new TextContent("x")] });

        Assert.Equal(0.91, Assert.IsType<BinaryDecisionAnswer>(response.GetAnswer("refund")).TrueProbability);
        Assert.Equal("billing", Assert.IsType<ChoiceDecisionAnswer>(response.GetAnswer("team")).SelectedCandidateId);
        Assert.Equal(74L, response.Usage!.InputTokenCount);
    }

    [Theory]
    [InlineData("""{ "billing": 0.6, "bugs": 0.39 }""")]
    [InlineData("""{ "billing": 0.9426758241011313, "bugs": 0.057324175898868755 }""")]
    [InlineData("""{ "billing": 0.9426758289337158, "bugs": 0.05732417851686478 }""")]
    public async Task RoundedOrUnroundedProbabilities_AreAccepted(string probabilities)
    {
        var server = new FakeServer($$"""
            { "model": "m", "answers": { "team": { "type": "choice", "choice": "billing", "probabilities": {{probabilities}} } } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Team()]) { Contents = [new TextContent("x")] });

        Assert.Equal(2, Assert.IsType<ChoiceDecisionAnswer>(response.GetAnswer("team")).Probabilities.Count);
    }

    [Theory]
    [InlineData("""{ "team": { "type": "choice", "choice": "billing", "probabilities": { "billing": 1.0 } } }""", "no probability for 'bugs'")]
    [InlineData("""{ "team": { "type": "choice", "choice": "billing", "probabilities": { "billing": 0.8, "bugs": 0.1 } } }""", "sum to")]
    [InlineData("""{ "team": { "type": "choice", "choice": "billing", "probabilities": { "billing": -1, "bugs": 2 } } }""", "not a probability")]
    [InlineData("""{ "team": { "type": "choice", "choice": "billing", "confidence": 2.0, "probabilities": { "billing": 0.9, "bugs": 0.1 } } }""", "not a probability")]
    [InlineData("""{ "team": { "type": "choice", "choice": "billing" } }""", "no probabilities")]
    [InlineData("""{ "urgency": { "type": "score", "score": 1.7, "probabilities": { "0": 0.05, "1": 0.2 } } }""", "no probability for 'high'")]
    [InlineData("""{ "urgency": { "type": "score", "score": 1.7, "probabilities": { "0": 0.05, "1": 0.2, "2": 0.7 } } }""", "sum to")]
    public async Task AMalformedDistribution_IsRefused(string answers, string reason)
    {
        var server = new FakeServer($$"""{ "model": "m", "answers": {{answers}} }""");
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetDecisionAsync(new DecisionRequest([Team(), Urgency()]) { Contents = [new TextContent("x")] }));

        Assert.Contains(reason, failure.Message);
    }

    [Theory]
    [InlineData("input_tokens")]
    [InlineData("output_tokens")]
    public async Task NegativeTokenCounts_AreRefused(string field)
    {
        var server = new FakeServer($$"""
            { "model": "m", "answers": { "refund": { "type": "noul", "noul": 0.5 } },
              "usage": { "input_tokens": 42, "output_tokens": 0, "{{field}}": -1 } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetDecisionAsync(new DecisionRequest([Refund()]) { Contents = [new TextContent("x")] }));

        Assert.Contains("negative", failure.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ErrorStatuses_KeepTheirStatusCode(HttpStatusCode status)
    {
        var server = new FakeServer("""{"error":{"message":"No endpoints found for perplexity/pplx-decider-v1.3."}}""", status);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "openrouter", "m");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync(Request()));

        Assert.Equal(status, failure.StatusCode);
    }

    [Fact]
    public async Task AnErrorStatus_ThrowsWithTheStatusAndBody()
    {
        var server = new FakeServer("""{"error":{"code":"max_tokens_exceeded"}}""", HttpStatusCode.BadRequest);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "typesafe", "m");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync(Request()));

        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Contains("max_tokens_exceeded", failure.Message);
        Assert.Contains("typesafe", failure.Message);
    }

    [Fact]
    public async Task Media_IsRefusedByATextOnlyBackend()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");
        var request = new DecisionRequest([Refund()])
        {
            Contents = [new DataContent(new byte[] { 1, 2, 3 }, "image/png")]
        };

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(request));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Images_AreAssetsWhosePlaceholdersStandInTheState()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(
            server.Client(), new Uri("https://api.example.test"), "test", "m", media: SystemOneMedia.Assets,
            mediaHeaders: new Dictionary<string, string> { ["X-Images"] = "true" });
        var request = new DecisionRequest([Refund()])
        {
            Contents = [new TextContent("Receipt:"), new DataContent(new byte[] { 1, 2, 3 }, "image/jpeg"), new TextContent("Box:"), new DataContent(new byte[] { 4 }, "image/png")]
        };

        await client.GetDecisionAsync(request);

        var sent = Assert.Single(server.Requests);
        Assert.Equal("true", sent.Headers["X-Images"]);
        var body = JsonNode.Parse(sent.Body)!;
        var assets = body["assets"]!.AsObject().ToList();
        Assert.Equal(2, assets.Count);
        Assert.Equal("""{"type":"image","format":"jpeg","data_base64":"AQID"}""", assets[0].Value!.ToJsonString());
        Assert.Equal("""{"type":"image","format":"png","data_base64":"BA=="}""", assets[1].Value!.ToJsonString());
        Assert.Equal($"Receipt:\n\n{assets[0].Key}\n\nBox:\n\n{assets[1].Key}", (string)body["state"]!);
        Assert.True(Guid.TryParse(assets[0].Key, out _));
    }

    [Fact]
    public async Task ATextOnlyRequest_SendsNoMediaHeaders()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(
            server.Client(), new Uri("https://api.example.test"), "test", "m", media: SystemOneMedia.Assets,
            mediaHeaders: new Dictionary<string, string> { ["X-Images"] = "true" });

        await client.GetDecisionAsync(Request());

        Assert.False(server.Requests[0].Headers.ContainsKey("X-Images"));
        Assert.Null(JsonNode.Parse(server.Requests[0].Body)!["assets"]);
    }

    [Theory]
    [InlineData("image/webp")]
    [InlineData("image/gif")]
    public async Task AssetsOtherThanPngAndJpeg_AreRefused(string mediaType)
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m", media: SystemOneMedia.Assets);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(
            new DecisionRequest([Refund()]) { Contents = [new DataContent(new byte[] { 1 }, mediaType)] }));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ImagesAndWav_AreOllamaImages()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("http://localhost:11434"), "test", "m", media: SystemOneMedia.Images);
        var request = new DecisionRequest([Refund()])
        {
            Contents = [new TextContent("Call and photo:"), new DataContent(new byte[] { 1 }, "audio/wav"), new DataContent(new byte[] { 2 }, "image/webp")]
        };

        await client.GetDecisionAsync(request);

        var body = JsonNode.Parse(server.Requests[0].Body)!;
        Assert.Equal("""["AQ==","Ag=="]""", body["images"]!.ToJsonString());
        Assert.Equal("Call and photo:", (string)body["state"]!);
    }

    [Fact]
    public async Task MediaByAddress_IsRefused()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m", media: SystemOneMedia.Assets);

        var failure = await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(
            new DecisionRequest([Refund()]) { Contents = [new UriContent("https://example.test/a.png", "image/png")] }));

        Assert.Contains("DataContent", failure.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task OpenRoutersIdProviderAndCost_AreKept()
    {
        var server = new FakeServer("""
            { "id": "gen-dec-1", "model": "typesafe/jev-1.14-20261101", "provider": "TypeSafe",
              "answers": { "refund": { "type": "noul", "noul": 0.9 } },
              "usage": { "input_tokens": 10, "output_tokens": 0, "cost": 0.00042, "is_byok": false } }
            """);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        var response = await client.GetDecisionAsync(new DecisionRequest([Refund()]) { Contents = [new TextContent("x")] });

        Assert.Equal("typesafe/jev-1.14-20261101", response.ModelId);
        Assert.Equal("gen-dec-1", response.AdditionalProperties![SystemOneDecisionClient.ResponseIdKey]);
        Assert.Equal("TypeSafe", response.AdditionalProperties[SystemOneDecisionClient.ProviderKey]);
        Assert.Equal(0.00042m, response.AdditionalProperties[SystemOneDecisionClient.CostKey]);
        Assert.Equal(false, response.AdditionalProperties[SystemOneDecisionClient.ByokKey]);
    }

    [Fact]
    public async Task AnExplicitRequestAddress_IsUsed()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(
            server.Client(), new Uri("https://api.example.test"), "test", "m", requestUri: new Uri("https://api.example.test/alpha/decisions"));

        await client.GetDecisionAsync(Request());

        Assert.Equal("https://api.example.test/alpha/decisions", server.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task AQuestionWithoutInstructions_IsRefusedBeforeSending()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");
        var request = new DecisionRequest([new ChoiceDecisionQuestion("team", [new DecisionCandidate("a", "A"), new DecisionCandidate("b", "B")])])
        {
            Contents = [new TextContent("x")]
        };

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(request));

        Assert.Contains("requires them on every question", failure.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TheBackendsLimits_AreCheckedBeforeSending()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(
            server.Client(), new Uri("https://api.example.test"), "test", "m", new DecisionRequestLimits(MaxScoreLevels: 2));

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(Request()));

        Assert.Contains("3 levels", failure.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task AJsonStateIsSentAsJson_AndStatePlusContentAsOneText()
    {
        var server = new FakeServer("""{ "model": "m", "answers": {} }""");
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");
        var ticket = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["subject"] = "Refund" });

        await client.GetDecisionAsync(new DecisionRequest([Refund()]) { State = ticket });
        await client.GetDecisionAsync(new DecisionRequest([Refund()]) { State = ticket, Contents = [new TextContent("Please hurry.")] });

        Assert.Equal("""{"subject":"Refund"}""", JsonNode.Parse(server.Requests[0].Body)!["state"]!.ToJsonString());
        Assert.Equal("{\"subject\":\"Refund\"}\n\nPlease hurry.", (string)JsonNode.Parse(server.Requests[1].Body)!["state"]!);
    }

    [Fact]
    public async Task ARawRepresentation_IsMergedIntoTheBody()
    {
        var server = new FakeServer("""{ "model": "m", "answers": {} }""");
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"), "test", "m");

        await client.GetDecisionAsync(Request(), new DecisionOptions
        {
            ModelId = "per-call",
            RawRepresentationFactory = _ => new JsonObject { ["priority"] = "low" }
        });

        var body = JsonNode.Parse(server.Requests[0].Body)!;
        Assert.Equal("per-call", (string)body["model"]!);
        Assert.Equal("low", (string)body["priority"]!);
    }

    [Fact]
    public async Task WithoutAModel_TheRequestIsRefused()
    {
        var server = new FakeServer(FullResponse);
        using var client = new SystemOneDecisionClient(server.Client(), new Uri("https://api.example.test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync(Request()));
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("http://localhost:11434", "http://localhost:11434/v1/systemone")]
    [InlineData("http://localhost:11434/", "http://localhost:11434/v1/systemone")]
    [InlineData("https://openrouter.ai/api/v1/", "https://openrouter.ai/api/v1/systemone")]
    [InlineData("https://api.typesafe.ai/v1", "https://api.typesafe.ai/v1/systemone")]
    public void TheRequestAddress_IsResolvedFromTheBase(string baseUri, string expected) =>
        Assert.Equal(expected, SystemOneDecisionClient.ResolveRequestUri(new Uri(baseUri)).ToString());

    [Fact]
    public void Metadata_DescribesTheClient()
    {
        using var client = new SystemOneDecisionClient(new HttpClient(), new Uri("https://api.example.test"), "typesafe", "jev-latest");

        var metadata = client.GetService<DecisionClientMetadata>()!;

        Assert.Equal(("typesafe", "jev-latest"), (metadata.ProviderName, metadata.DefaultModelId));
        Assert.Equal([DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score], metadata.SupportedKinds);
        Assert.Same(client, client.GetService<SystemOneDecisionClient>());
    }

    [Fact]
    public async Task TypeSafe_SendsJevRequestsWithTheApiKey()
    {
        var server = new FakeServer(FullResponse);
        var config = new AgentConfig { Name = "decider" }
            .WithTypeSafe("jev-latest", "typesafe-test-key");

        var decisions = await ResolveAsync(config, server);
        await decisions.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("https://api.typesafe.ai/v1/systemone", sent.Uri.ToString());
        Assert.Equal("Bearer typesafe-test-key", sent.Authorization);
        Assert.Equal("jev-latest", (string)JsonNode.Parse(sent.Body)!["model"]!);
        Assert.Equal("typesafe", decisions.GetService<DecisionClientMetadata>()!.ProviderName);
    }

    [Fact]
    public async Task TypeSafe_SendsImagesAsAssetsWithItsImagesHeader()
    {
        var server = new FakeServer(FullResponse);
        var config = new AgentConfig { Name = "decider" }.WithTypeSafe("jev-latest", "typesafe-test-key");
        var decisions = await ResolveAsync(config, server);

        await decisions.GetDecisionAsync(new DecisionRequest([Refund()])
        {
            Contents = [new TextContent("Receipt:"), new DataContent(new byte[] { 1 }, "image/png")]
        });

        var sent = Assert.Single(server.Requests);
        Assert.Equal("true", sent.Headers["TypeSafe-Danger-Zone-Images"]);
        Assert.False(sent.Headers.ContainsKey("TypeSafe-Danger-Zone-Long-Context"));
        Assert.Single(JsonNode.Parse(sent.Body)!["assets"]!.AsObject());
    }

    [Fact]
    public async Task TypeSafe_LongContext_SendsItsHeader()
    {
        var server = new FakeServer(FullResponse);
        var config = new AgentConfig { Name = "decider" }.WithTypeSafe("jev-latest", "typesafe-test-key");
        config = config.WithClientConfig<DecisionClientConfig>(HPD.Agent.Providers.ProviderClientFamily.Decision, c => c with { ProviderConfig = new HPD.Agent.Providers.TypeSafe.TypeSafeProviderConfig { LongContext = true } });
        var decisions = await ResolveAsync(config, server);

        await decisions.GetDecisionAsync(Request());

        Assert.Equal("true", server.Requests[0].Headers["TypeSafe-Danger-Zone-Long-Context"]);
        Assert.False(server.Requests[0].Headers.ContainsKey("TypeSafe-Danger-Zone-Images"));
    }

    [Fact]
    public async Task TypeSafe_EnforcesJevsScoreLevelLimit()
    {
        var server = new FakeServer(FullResponse);
        var levels = Enumerable.Range(0, 11).Select(index => new DecisionScoreLevel($"l{index}", $"Level {index}.")).ToArray();
        var config = new AgentConfig { Name = "decider" }.WithTypeSafe("jev-latest", "typesafe-test-key");
        var decisions = await ResolveAsync(config, server);

        await Assert.ThrowsAsync<ArgumentException>(() => decisions.GetDecisionAsync(
            new DecisionRequest([new ScoreDecisionQuestion("s", levels, "How much?")]) { Contents = [new TextContent("x")] }));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Ollama_SendsDecisionsToTheLocalServer()
    {
        var server = new FakeServer(FullResponse);
        var config = new AgentConfig { Name = "decider" }.WithOllama("llama3");
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = config.Clients.Chat!.Provider,
            ModelName = "clm-latest"
        } } };

        var decisions = await ResolveAsync(config, server);
        await decisions.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("http://localhost:11434/v1/systemone", sent.Uri.ToString());
        Assert.Null(sent.Authorization);
        await Assert.ThrowsAsync<ArgumentException>(() => decisions.GetDecisionAsync(new DecisionRequest(
            Enumerable.Range(0, 65).Select(index => (DecisionQuestion)new BinaryDecisionQuestion($"q{index}", "Urgent?")).ToArray())
        {
            Contents = [new TextContent("x")]
        }));
        Assert.Equal("clm-latest", (string)JsonNode.Parse(sent.Body)!["model"]!);
        Assert.Equal("ollama", decisions.GetService<DecisionClientMetadata>()!.ProviderName);
    }

    [Fact]
    public async Task OpenRouter_SendsDecisionsWithTheApiKey()
    {
        var server = new FakeServer(FullResponse);
        var config = new AgentConfig { Name = "decider" }.WithOpenRouter("openai/gpt-5", "openrouter-test-key");
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = config.Clients.Chat!.Provider,
            ModelName = "typesafe/jev-latest"
        } } };

        var decisions = await ResolveAsync(config, server);
        await decisions.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("https://openrouter.ai/api/alpha/decisions", sent.Uri.ToString());
        Assert.Equal("Bearer openrouter-test-key", sent.Authorization);
        Assert.Equal("typesafe/jev-latest", (string)JsonNode.Parse(sent.Body)!["model"]!);
        Assert.Equal("openrouter", decisions.GetService<DecisionClientMetadata>()!.ProviderName);
    }

    private static async Task<IDecisionClient> ResolveAsync(AgentConfig config, FakeServer server)
    {
        var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
            .WithServiceProvider(new HttpServices(server))
            .AddAgent("decider", config)
            .BuildAsync(CancellationToken.None);
        var clients = await runtime.AcquireClientsAsync("decider");
        return (await clients.GetDecisionClientAsync())
            ?? throw new InvalidOperationException("The agent has no decision client.");
    }

    private static DecisionRequest Request() =>
        new([Refund(), Team(), Urgency()]) { Contents = [new TextContent("Please refund my blender.")] };

    private static BinaryDecisionQuestion Refund() =>
        new("refund", "Does the customer want a refund?", "They ask for money back.", "They do not.");

    private static ChoiceDecisionQuestion Team() =>
        new("team", [new DecisionCandidate("billing", "Payments and refunds."), new DecisionCandidate("bugs", "Defects.")],
            "Which team handles this?");

    private static ScoreDecisionQuestion Urgency() =>
        new("urgency",
            [new DecisionScoreLevel("low", "Not urgent."), new DecisionScoreLevel("medium", "Soon."), new DecisionScoreLevel("high", "Now.")],
            "How urgent is it?");

    private sealed record SentRequest(HttpMethod Method, Uri Uri, string? Authorization, string Body, IReadOnlyDictionary<string, string> Headers);

    private sealed class FakeServer(string responseBody, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        public HttpClient Client() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body,
                request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase)));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class HttpServices(FakeServer server) : IServiceProvider, IHttpClientFactory
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IHttpClientFactory))
                return this;
            // The runtime asks for optional registrations as IEnumerable<T>: there are none.
            return serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? Array.CreateInstance(serviceType.GetGenericArguments()[0], 0)
                : null;
        }

        public HttpClient CreateClient(string name) => server.Client();
    }
}
