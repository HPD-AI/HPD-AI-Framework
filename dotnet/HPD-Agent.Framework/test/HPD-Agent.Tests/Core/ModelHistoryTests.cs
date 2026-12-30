using System.Text.Json;
using HPD.Agent.Tests.Notifications;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>Where a notification goes in what the model is sent, and which thinking goes back to it (066).</summary>
public sealed class ModelHistoryTests
{
    private const string Maker = "maker/default";
    private static readonly JsonElement Json = JsonDocument.Parse("""{"ok":true}""").RootElement;

    [Fact]
    public void ANoteAfterAToolResult_IsAddedToTheLastResult_AndTheHistoryDoesNotChange()
    {
        var tool = InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "first"), new FunctionResultContent("b", "second")]));
        List<ChatMessage> history = [User("t1"), Call("t1", "a", "b"), tool, Note("t1", "one"), Note("t1", "two")];

        var view = ModelHistory.Project(history, "t1", false, Maker);

        Assert.Equal(3, view.Count);
        var results = view[2].Contents.Cast<FunctionResultContent>().ToList();
        Assert.Equal("first", results[0].Result);
        Assert.StartsWith("second\n\n<agent_notification ", Assert.IsType<string>(results[1].Result));
        Assert.Equal(["one", "two"], NotificationReader.Of(view).Select(static seen => seen.Text));
        Assert.Equal("second", ((FunctionResultContent)tool.Contents[1]).Result);
        Assert.Equal(5, history.Count);
    }

    [Fact]
    public void ANoteAfterAJsonOrImageResult_KeepsWhatTheToolReturned()
    {
        var json = Assert.IsType<string>(ResultWithNote(Json));
        Assert.StartsWith("""{"ok":true}""" + "\n\n<agent_notification ", json);

        var image = new DataContent(new byte[] { 1, 2 }, "image/png");
        foreach (var result in new object[] { image, new AIContent[] { new TextContent("shot"), image } })
        {
            var parts = Assert.IsAssignableFrom<IEnumerable<AIContent>>(ResultWithNote(result)).ToList();
            Assert.Contains(image, parts);
            Assert.StartsWith("<agent_notification ", Assert.IsType<TextContent>(parts[^1]).Text);
        }
    }

    [Fact]
    public void ANoteWithNoResultOfItsTurnBeforeIt_IsAMessageOfItsOwn()
    {
        var earlier = InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "first")]));
        var unread = ModelHistory.Project([User("t1"), Call("t1", "a"), earlier, Note("t2", "late")], "t2", false, Maker);
        Assert.Equal("first", Assert.Single(unread[2].Contents.OfType<FunctionResultContent>()).Result);
        Assert.Equal(ChatRole.User, unread[3].Role);

        var afterReply = ModelHistory.Project([User("t1"), InTurn("t1", new ChatMessage(ChatRole.Assistant, "hi")), Note("t1", "x")], "t1", false, Maker);
        Assert.Equal(3, afterReply.Count);
    }

    [Fact]
    public void ANoteWithAnImage_IsAMessageOfItsOwn()
    {
        var note = Note("t1", "x");
        note.Contents.Add(new DataContent(new byte[] { 1 }, "image/png"));
        var tool = InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "first")]));

        Assert.Same(note, ModelHistory.Project([User("t1"), Call("t1", "a"), tool, note], "t1", false, Maker)[3]);
    }

    [Fact]
    public void EachRequestOfATurn_StartsWithTheOneBefore()
    {
        List<ChatMessage> history = [User("t1"), Call("t1", "a"), InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", Json)])), Note("t1", "x")];
        var first = ModelHistory.Project(history, "t1", false, Maker).Select(Shown).ToList();
        history.AddRange([Call("t1", "b"), InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("b", "2")])), Note("t1", "y")]);
        var second = ModelHistory.Project(history, "t1", false, Maker).Select(Shown).ToList();

        Assert.Equal(first, second.Take(first.Count));

        static string Shown(ChatMessage message) => message.Role + ":" + string.Join("|", message.Contents.Select(static content =>
            content is TextReasoningContent thinking ? "thought " + thinking.Text : content is FunctionCallContent call ? "call " + call.CallId : NotificationReader.TextOf(content)));
    }

    [Fact]
    public void ThinkingGoesBackOnlyToTheProviderThatMadeIt()
    {
        var unknown = InTurn("t1", new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("whose?"), new TextContent("hi")]));
        List<ChatMessage> history = [User("t1"), Call("t1", "a"), InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "1")])), unknown, User("t2")];

        Assert.Equal(["why a"], Thoughts(ModelHistory.Project(history, "t2", true, Maker)));
        Assert.Empty(Thoughts(ModelHistory.Project(history, "t2", true, "other/default")));
        // In the running turn too, but there thinking whose maker is not known is kept.
        Assert.Equal(["why a", "whose?"], Thoughts(ModelHistory.Project(history, "t1", false, Maker)));
        Assert.Equal(["whose?"], Thoughts(ModelHistory.Project(history, "t1", false, "other/default")));

        static IEnumerable<string> Thoughts(IEnumerable<ChatMessage> view) =>
            view.SelectMany(static message => message.Contents).OfType<TextReasoningContent>().Select(static thought => thought.Text);
    }

    [Fact]
    public void TheRunningTurnKeepsItsThinking_WithItsSignature_AndEarlierTurnsKeepItOnlyWhenAsked()
    {
        List<ChatMessage> history =
        [
            User("t1"), Call("t1", "a"), InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "1")])),
            User("t2"), Call("t2", "b"), InTurn("t2", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("b", "2")])),
        ];

        var running = ModelHistory.Project(history, "t2", false, Maker);
        var thought = Assert.Single(running.SelectMany(static message => message.Contents).OfType<TextReasoningContent>());
        Assert.Equal("why b", thought.Text);
        Assert.Equal("signed b", thought.ProtectedData);
        Assert.Equal(2, ModelHistory.Project(history, "t2", true, Maker).SelectMany(static message => message.Contents).OfType<TextReasoningContent>().Count());
        Assert.Empty(ModelHistory.Project(history, null, false, Maker).SelectMany(static message => message.Contents).OfType<TextReasoningContent>());
    }

    private static object? ResultWithNote(object result) => Assert.IsType<FunctionResultContent>(ModelHistory.Project(
        [User("t1"), Call("t1", "a"), InTurn("t1", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", result)])), Note("t1", "x")],
        "t1", false, Maker)[2].Contents[0]).Result;

    private static ChatMessage User(string turn) => InTurn(turn, new ChatMessage(ChatRole.User, "go"));

    private static ChatMessage Call(string turn, params string[] ids)
    {
        var call = InTurn(turn, new ChatMessage(ChatRole.Assistant,
            [new TextReasoningContent("why " + ids[0]) { ProtectedData = "signed " + ids[0] }, .. ids.Select(static id => new FunctionCallContent(id, "look"))]));
        ModelHistory.StampOrigin(call, Maker);
        return call;
    }

    private static ChatMessage Note(string turn, string text) => InTurn(turn, AgentNotificationDispatcher.ToNotificationMessage(new AgentNotification
    {
        NotificationId = text,
        Source = AgentNotificationSource.ForHarness("computer", "desktop"),
        Result = new ToolResultPayload(Text: text)
    }));

    private static ChatMessage InTurn(string turn, ChatMessage message)
    {
        MessageTurnIdProperty.StampIfAbsent(message, turn);
        return message;
    }
}
