using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Serialization;

/// <summary>What a client is sent for an event, and what is accepted back.</summary>
public sealed class AgentEventWireTests
{
    private static readonly AgentEventCodec Codec = CoreAgentEventComposition.Instance.Codec;

    public static TheoryData<AgentEvent> CommonEvents() => new()
    {
        new TextMessageStartEvent("m1", "assistant"),
        new TextDeltaEvent("hello", "m1"),
        new TextMessageEndEvent("m1"),
        new ReasoningMessageStartEvent("m1", "assistant"),
        new ReasoningDeltaEvent("think", "m1", "signed"),
        new ReasoningMessageEndEvent("m1"),
        new AgentTurnStartedEvent(1),
        new IterationStartEvent("Agent", 1, 10, 5, 3, 2, 1),
        new ToolCallStartEvent("c1", "Search", "m1", "Web"),
        new ToolCallArgsEvent("c1", """{"query":"a \"b\""}"""),
        new ToolCallEndEvent("c1", "m1", "Search", "{}"),
        new ToolCallResultEvent("c1", new ToolResultPayload(Text: "ok")) { Disposition = FunctionInvocationDisposition.Success },
        new ToolCallResultEvent("c1", new ToolResultPayload(Json: JsonSerializer.SerializeToElement(new { count = 2, score = 0.5 }))) { Disposition = FunctionInvocationDisposition.Success },
        new MiddlewareErrorEvent("Middleware", "oops"),
        new CircuitBreakerTriggeredEvent("Agent", "Search", 3, 1, DateTimeOffset.Parse("2026-10-31T12:34:56Z")),
    };

    [Theory, MemberData(nameof(CommonEvents))]
    public void AnEventReadBack_IsTheSameEvent(AgentEvent value)
    {
        var json = Codec.Serialize(value);
        var read = Codec.DeserializeEvent(json);

        Assert.Equal(value.GetType(), read.GetType());
        Assert.Equal(json, Codec.Serialize(read));
    }

    [Fact]
    public void AnEventIsSentFlat_WithCamelCaseNames()
    {
        using var document = JsonDocument.Parse(Codec.Serialize(new ToolCallStartEvent("c1", "Search", "m1", "Web")));
        var root = document.RootElement;

        Assert.Equal(["version", "type"], root.EnumerateObject().Take(2).Select(property => property.Name));
        Assert.Equal("c1", root.GetProperty("callId").GetString());
        Assert.Equal("Search", root.GetProperty("name").GetString());
        Assert.Equal("m1", root.GetProperty("messageId").GetString());
        Assert.Equal("Web", root.GetProperty("toolHarnessName").GetString());
    }

    [Fact]
    public void AValueThatIsMissing_IsLeftOut_AndAnEmptyTextIsNot()
    {
        var missing = Codec.Serialize(new ReasoningDeltaEvent("think", "m1"));
        var empty = Codec.Serialize(new ReasoningDeltaEvent("", "m1", ""));

        Assert.DoesNotContain("protectedData", missing);
        Assert.DoesNotContain("metadata", missing);
        Assert.Contains("\"text\":\"\"", empty);
        Assert.Contains("\"protectedData\":\"\"", empty);
    }

    [Theory]
    [InlineData("quotes \" and \\ and \n and \t")]
    [InlineData("héllo 日本 🙂")]
    [InlineData("</script>")]
    [InlineData("\u0000\u2028")]
    public void AnyText_ArrivesAsItWasSent(string text)
    {
        var json = Codec.Serialize(new TextDeltaEvent(text, "m1"));

        // An event is one line: a stream to a client ends an event at a line break.
        Assert.DoesNotContain('\n', json);
        Assert.Equal(text, Assert.IsType<TextDeltaEvent>(Codec.DeserializeEvent(json)).Text);
    }

    [Fact]
    public void AnEventOfASubAgent_KeepsWhereItCameFrom()
    {
        var value = new TextDeltaEvent("hello", "m1")
        {
            Metadata = new AgentMetadata
            {
                AgentName = "DataFetcher",
                AgentId = "agent-3",
                ParentAgentId = "agent-2",
                AgentChain = ["Orchestrator", "DomainExpert", "DataFetcher"],
                Depth = 2
            }
        };

        var read = Codec.DeserializeEvent(Codec.Serialize(value)).Metadata!;

        Assert.Equal(("DataFetcher", "agent-3", "agent-2", 2), (read.AgentName, read.AgentId, read.ParentAgentId, read.Depth));
        Assert.Equal(["Orchestrator", "DomainExpert", "DataFetcher"], read.AgentChain);
    }

    [Fact]
    public void AnError_IsMarkedAsOne_AndNothingElseIs()
    {
        var error = Codec.Serialize(new MiddlewareErrorEvent("Middleware", "oops"));

        Assert.Contains("\"isError\":true", error);
        Assert.Contains("\"errorMessage\":\"oops\"", error);
        Assert.DoesNotContain("isError", Codec.Serialize(new TextDeltaEvent("oops", "m1")));
    }

    [Fact]
    public void AFieldThisVersionDoesNotKnow_IsIgnored()
    {
        var read = Codec.DeserializeEvent(
            """{"version":"1.0","type":"TEXT_DELTA","text":"hi","messageId":"m1","addedLater":{"a":[1]}}""");

        Assert.Equal(("hi", "m1"), (Assert.IsType<TextDeltaEvent>(read).Text, ((TextDeltaEvent)read).MessageId));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":"1.0","type":"TEXT_DELTA","text":"hel""")]
    [InlineData("{}")]
    [InlineData("""{"version":"1.0","text":"hi","messageId":"m1"}""")]
    [InlineData("""{"version":"1.0","type":null,"text":"hi","messageId":"m1"}""")]
    [InlineData("""{"version":"1.0","type":5}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"TEXT_DELTA\"")]
    public void WhatIsNoEvent_IsRefusedAsBadJson(string json)
    {
        Assert.ThrowsAny<JsonException>(() => Codec.DeserializeEvent(json));
        Assert.ThrowsAny<JsonException>(() => Codec.DeserializeStoredEvent(json));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"version":"1.0","type":"USER_MESSAGES_INPUT","messages":[],"subAgentRunConfigs":[5]}""")]
    [InlineData("""{"version":"1.0","type":"USER_MESSAGES_INPUT","messages":[],"subAgentRunConfigs":[null]}""")]
    public void WhatIsNoInput_IsRefusedAsBadJson(string json)
    {
        var codec = new AgentInputCodec(HPD.Agent.Providers.ProviderComposition.Create([]));

        Assert.Contains("must be an object", Assert.ThrowsAny<JsonException>(() => codec.Deserialize(json)).Message);
    }

    [Theory, InlineData(""), InlineData("  ")]
    public void NothingAtAll_IsRefused(string json) =>
        Assert.Throws<ArgumentException>(() => Codec.DeserializeEvent(json));
}
