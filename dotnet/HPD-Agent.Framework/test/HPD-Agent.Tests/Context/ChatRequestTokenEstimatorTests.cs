using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Context;

public class ChatRequestTokenEstimatorTests
{
    private static ChatMessage ToolResult(int chars) =>
        new(ChatRole.Tool, [new FunctionResultContent("call-1", new string('x', chars))]);

    [Fact]
    public void LargeToolResult_IsCountedByContent_NotToString()
    {
        var tokens = ChatRequestTokenEstimator.EstimateMessages([ToolResult(50_000)]);
        tokens.Should().BeInRange(12_500, 12_520);
    }

    [Fact]
    public void ImageDataContent_IsNotCountedAsToStringLength()
    {
        var image = new DataContent(new byte[40_000], "image/png") { Name = "shot.png" };
        var tokens = ChatRequestTokenEstimator.EstimateMessages(
            [new ChatMessage(ChatRole.User, [image])]);
        tokens.Should().BeGreaterThan(9_000);
    }

    [Fact]
    public void FunctionCall_CountsNameAndArguments()
    {
        var call = new FunctionCallContent("c1", "read_file",
            new Dictionary<string, object?> { ["path"] = new string('p', 4_000) });
        var tokens = ChatRequestTokenEstimator.EstimateMessages(
            [new ChatMessage(ChatRole.Assistant, [call])]);
        tokens.Should().BeGreaterThan(1_000);
    }

    [Fact]
    public void Utf8Bytes_NotCharacters_AreCounted()
    {
        var ascii = ChatRequestTokenEstimator.EstimateMessages([new ChatMessage(ChatRole.User, new string('a', 400))]);
        var cjk = ChatRequestTokenEstimator.EstimateMessages([new ChatMessage(ChatRole.User, new string('世', 400))]);
        cjk.Should().Be(ascii * 3);
    }

    [Fact]
    public void Estimate_IsDeterministic()
    {
        var messages = new[] { ToolResult(1_234) };
        ChatRequestTokenEstimator.EstimateRequest(messages).Should()
            .Be(ChatRequestTokenEstimator.EstimateRequest(messages));
    }

    [Fact]
    public void InstructionsAndTools_AreBrokenOutAndChangeTotal()
    {
        var tool = AIFunctionFactory.Create(
            (string query, int limit) => query + limit, "search", "Searches the corpus for documents.");
        var messages = new[] { new ChatMessage(ChatRole.User, "hello") };

        var bare = ChatRequestTokenEstimator.EstimateRequest(messages);
        var full = ChatRequestTokenEstimator.EstimateRequest(messages, new string('i', 800), [tool]);

        full.MessagesTokens.Should().Be(bare.MessagesTokens);
        full.InstructionsTokens.Should().Be(200);
        full.ToolDefinitionTokens.Should().BeGreaterThan(10);
        full.TotalTokens.Should().Be(bare.TotalTokens + 200 + full.ToolDefinitionTokens);
    }

    [Fact]
    public void UnknownContent_GetsConservativeAllowance()
    {
        var estimate = ChatRequestTokenEstimator.EstimateRequest(
            [new ChatMessage(ChatRole.User, [new UnknownContent()])]);
        estimate.HasUnmeasuredContent.Should().BeTrue();
        estimate.MessagesTokens.Should().Be(ChatRequestTokenEstimator.UnknownContentBytes / 4);
    }

    [Fact]
    public void JsonElementResult_UsesRawJson()
    {
        using var doc = JsonDocument.Parse("{\"a\":\"" + new string('z', 400) + "\"}");
        var tokens = ChatRequestTokenEstimator.EstimateMessages(
            [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", doc.RootElement.Clone())])]);
        tokens.Should().BeGreaterThan(100);
    }

    private sealed class UnknownContent : AIContent;
}
