using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.MCP;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace HPD.Agent.Tests.MCPServer;

public sealed class McpToolResultsTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void AnImage_StaysAnImage_WhateverElseTheResultCarries(bool metadata, bool error, bool structured)
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = "the window" }, ImageContentBlock.FromBytes(Png, "image/png")],
            Meta = metadata ? new JsonObject { ["trace"] = "private" } : null,
            IsError = error,
            StructuredContent = structured ? Json("""{"view":1}""") : null,
        };

        var contents = Assert.IsAssignableFrom<IEnumerable<AIContent>>(McpToolResults.ToModel(result)).ToList();

        Assert.Equal(Png, Assert.Single(contents.OfType<DataContent>()).Data.ToArray());
        var texts = contents.OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains("the window", texts);
        Assert.Equal(error, texts[0] == "The tool reported an error.");
        Assert.Equal(structured, texts.Contains("""{"view":1}"""));
        Assert.DoesNotContain(texts, t => t.Contains("private", StringComparison.Ordinal) || t.Contains(Convert.ToBase64String(Png), StringComparison.Ordinal));
    }

    [Fact]
    public void StructuredContent_IsTheResult_WhenTheTextOnlyRepeatsIt()
    {
        var result = new CallToolResult { Content = [new TextContentBlock { Text = """{ "count": 2 }""" }], StructuredContent = Json("""{"count":2}""") };

        Assert.Equal(2, Assert.IsType<JsonElement>(McpToolResults.ToModel(result)).GetProperty("count").GetInt32());
    }

    [Fact]
    public void StructuredContent_FollowsTextThatSaysSomethingElse()
    {
        var result = new CallToolResult { Content = [new TextContentBlock { Text = "two files" }], StructuredContent = Json("""{"count":2}""") };

        Assert.Equal(["two files", """{"count":2}"""], Assert.IsAssignableFrom<IEnumerable<AIContent>>(McpToolResults.ToModel(result)).Cast<TextContent>().Select(t => t.Text));
    }

    [Theory]
    [InlineData("""{"content":"buy milk\n"}""", "buy milk\n")]
    [InlineData("""{"result":"42"}""", "42")]
    [InlineData("""{"result":42}""", "42")]
    [InlineData("""{"result":["a","b"]}""", "a", "b")]
    public void AWrapperAroundTheText_IsNotSentToo(string structured, params string[] texts)
    {
        var result = new CallToolResult { Content = [.. texts.Select(static text => new TextContentBlock { Text = text })], StructuredContent = Json(structured) };

        var model = McpToolResults.ToModel(result);

        Assert.Equal(texts, (model as IEnumerable<AIContent> ?? [Assert.IsType<TextContent>(model)]).Cast<TextContent>().Select(static t => t.Text));
    }

    [Theory]
    [InlineData("""{"result":["a","c"]}""")]
    [InlineData("""{"result":["a"]}""")]
    [InlineData("""{"result":"a","more":1}""")]
    public void AWrapperThatSaysMore_IsSentToo(string structured)
    {
        var result = new CallToolResult { Content = [new TextContentBlock { Text = "a" }, new TextContentBlock { Text = "b" }], StructuredContent = Json(structured) };

        Assert.Equal(3, Assert.IsAssignableFrom<IEnumerable<AIContent>>(McpToolResults.ToModel(result)).Count());
    }

    [Fact]
    public void ATextResult_IsItsText_AndAnEmptyOneIsNothing()
    {
        Assert.Equal("done", Assert.IsType<TextContent>(McpToolResults.ToModel(new CallToolResult { Content = [new TextContentBlock { Text = "done" }], Meta = [] })).Text);
        Assert.Null(McpToolResults.ToModel(new CallToolResult { Content = [] }));
    }
}
