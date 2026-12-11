using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Permissions;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.TUI.Core;
using static HPD.Agent.TUI.Tests.TestSupport;

namespace HPD.Agent.TUI.Tests;

public sealed class AgentRequestsTests
{
    private static readonly AgentRunConfig Questions = new() { AllowUserQuestions = true };

    [Fact]
    public async Task Permission_ShowsADialog_AndTheAnswerReachesTheAskingThread()
    {
        var erased = 0;
        await using var host = await AgentTestHost.CreateAsync(
            config => config.WithNativeFunction(HPDAIFunctionFactory.Create(
                (_, _, _) => { Interlocked.Increment(ref erased); return Task.FromResult<object?>("erased"); },
                new HPDAIFunctionFactoryOptions
                {
                    Name = "erase",
                    Description = "Erases the disk.",
                    FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
                })),
            permissions: true);
        host.Chat.ToolCall("erase", "call-1");
        host.Chat.Text("done");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        var (dialogs, dialogHost) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs));

        await thread.Actions.SubmitAsync("erase it");
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the permission dialog opens");
        Assert.Contains("erase", await host.Dispatcher.Run(() => Plain(dialogHost)));
        Assert.Single(await host.Dispatcher.Run(() => thread.PendingRequests.ToArray()));

        await host.Dispatcher.Run(() => dialogHost.HandleInput(Key(KeyCode.Enter)));

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");
        var (asker, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(thread.Key, asker);
        var permission = Assert.IsType<PermissionResponseEvent>(response);
        Assert.Equal("allow_once", permission.ChoiceId);
        Assert.Equal(1, erased);
        Assert.False(await host.Dispatcher.Run(() => dialogs.HasOpenDialog));
        await host.Dispatcher.WaitUntilAsync(() => thread.PendingRequests.Count == 0, "the request is no longer pending");
    }

    [Fact]
    public async Task Question_EscapeMinimizes_AndReopenAsksAgain()
    {
        await using var host = await AgentTestHost.CreateAsync(config => config.AllowUserQuestions = true);
        AskOneQuestion(host);
        host.Chat.Text("thanks");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        thread.Actions.RunConfig = Questions;
        var (dialogs, dialogHost) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs));

        await thread.Actions.SubmitAsync("ask me");
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the question opens");
        Assert.Contains("Which color?", await host.Dispatcher.Run(() => Plain(dialogHost)));

        await host.Dispatcher.Run(() => dialogHost.HandleInput(Key(KeyCode.Escape)));

        await host.Dispatcher.WaitUntilAsync(() => requests.Minimized.Count == 1 && !dialogs.HasOpenDialog, "the question is minimized");
        Assert.Empty(host.Responses.Answers);
        Assert.True(await host.Dispatcher.Run(() => thread.IsRunning));

        var requestId = ((UserQuestionRequestEvent)requests.Minimized[0].Request).RequestId;
        var reopened = requests.ReopenAsync(requestId);
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the question opens again");
        Assert.Empty(requests.Minimized);
        await host.Dispatcher.Run(() =>
        {
            foreach (var key in Typed("blue"))
                dialogHost.HandleInput(key);
            dialogHost.HandleInput(Key(KeyCode.Enter));
        });
        await reopened.WaitAsync(WaitLimit);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "thanks"), "the run completes");
        var answer = Assert.IsType<QuestionResponseEvent>(Assert.Single(host.Responses.Answers).Response);
        Assert.Equal(QuestionOutcome.Answered, answer.Outcome);
        Assert.Equal("blue", Assert.Single(answer.Answers).CustomText);
    }

    [Fact]
    public async Task RestoredPendingRequest_IsShownOnOpen()
    {
        await using var host = await AgentTestHost.CreateAsync(config => config.AllowUserQuestions = true);
        AskOneQuestion(host);
        host.Chat.Text("thanks");
        ThreadKey key;
        {
            var (first, _) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
            await using var __ = first;
            first.Actions.RunConfig = Questions;
            await first.Actions.SubmitAsync("ask me");
            await host.Dispatcher.WaitUntilAsync(() => first.PendingRequests.Count == 1, "the question is pending");
            key = first.Key!.Value;
        }

        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId, AgentTestHost.AgentId));
        await using var _ = thread;
        var (dialogs, dialogHost) = host.CreateDialogs();
        var restored = new TaskCompletionSource<bool>();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs).Handle<UserQuestionRequestEvent>(
            async (request, context, cancellationToken) =>
            {
                restored.TrySetResult(context.IsRestored);
                Assert.Equal(key, context.Asker);
                var text = await context.Dialogs.InputAsync(request.Questions[0].Text, cancellationToken: cancellationToken);
                return new QuestionResponseEvent(request.RequestId, request.SourceName, QuestionOutcome.Answered,
                    [new QuestionAnswer(request.Questions[0].Id, [], text.Value)]);
            }));

        Assert.True(await restored.Task.WaitAsync(WaitLimit));
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the restored question opens");
        await host.Dispatcher.Run(() =>
        {
            foreach (var typed in Typed("red"))
                dialogHost.HandleInput(typed);
            dialogHost.HandleInput(Key(KeyCode.Enter));
        });

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "thanks"), "the run completes");
        var (asker, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(key, asker);
        Assert.Equal("red", ((QuestionResponseEvent)response).Answers[0].CustomText);
    }

    [Fact]
    public async Task TerminatedRequest_ClosesItsDialog()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation) = await OpenScriptedAsync(host);
        await using var _ = thread;
        var (dialogs, _) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs));

        observation.Send(Permission("permission-1"), sequence: 1);
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the permission dialog opens");
        observation.Send(new AgentRequestTerminatedEvent("permission-1", "test", AgentRequestTerminalKind.Cancelled, "gone", DateTimeOffset.UtcNow), sequence: 2);

        await host.Dispatcher.WaitUntilAsync(() => !dialogs.HasOpenDialog, "the dialog closes");
        await host.Dispatcher.WaitUntilAsync(() => thread.PendingRequests.Count == 0, "the request is no longer pending");
        await Task.Delay(100);
        Assert.Empty(host.Responses.Answers);
    }

    [Fact]
    public async Task Requests_AreShownOneAtATimeInArrivalOrder()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation) = await OpenScriptedAsync(host);
        await using var _ = thread;
        var (dialogs, dialogHost) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs));

        observation.Send(Permission("first"), sequence: 1).Send(Permission("second"), sequence: 2);
        await host.Dispatcher.WaitUntilAsync(() => dialogs.HasOpenDialog, "the first dialog opens");
        Assert.Equal(1, await host.Dispatcher.Run(() => dialogHost.Count));

        await host.Dispatcher.Run(() => dialogHost.HandleInput(Key(KeyCode.Enter)));
        await host.Dispatcher.WaitUntilAsync(() => host.Responses.Answers.Count == 1 && dialogs.HasOpenDialog, "the second dialog opens");
        await host.Dispatcher.Run(() => dialogHost.HandleInput(Key(KeyCode.Enter)));
        await host.Dispatcher.WaitUntilAsync(() => host.Responses.Answers.Count == 2, "both are answered");

        Assert.Equal(["first", "second"], host.Responses.Answers.Select(answer => answer.Response.RequestId).ToArray());
    }

    [Fact]
    public async Task ClientTool_Registered_RunsAndAnswers()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation) = await OpenScriptedAsync(host);
        await using var _ = thread;
        var (dialogs, _) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs)
            .ClientTool("pick", (request, _) => ValueTask.FromResult<object?>($"picked {request.Arguments["what"]}")));

        observation.Send(ClientToolRequest("tool-1", "pick"), sequence: 1);

        await host.Dispatcher.WaitUntilAsync(() => host.Responses.Answers.Count == 1, "the tool is answered");
        var (asker, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(thread.Key, asker);
        var outcome = Assert.IsType<ClientToolInvokeOutcomeEvent>(response);
        Assert.Equal(ClientToolInvokeOutcomeKind.Completed, outcome.Outcome);
        Assert.Equal("picked apple", Assert.IsType<HPD.Agent.ClientTools.TextContent>(Assert.Single(outcome.Content!)).Text);
    }

    [Fact]
    public async Task ClientTool_Unregistered_IsAnsweredUnavailable()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation) = await OpenScriptedAsync(host);
        await using var _ = thread;
        var (dialogs, _) = host.CreateDialogs();
        using var requests = await host.Dispatcher.Run(() => thread.ShowRequestsWith(dialogs));

        observation.Send(ClientToolRequest("tool-1", "unknown"), sequence: 1);

        await host.Dispatcher.WaitUntilAsync(() => host.Responses.Answers.Count == 1, "the tool is answered");
        var outcome = Assert.IsType<ClientToolInvokeOutcomeEvent>(Assert.Single(host.Responses.Answers).Response);
        Assert.Equal(ClientToolInvokeOutcomeKind.Rejected, outcome.Outcome);
        Assert.Contains("unknown", outcome.ErrorMessage);
    }

    private static void AskOneQuestion(AgentTestHost host)
        => host.Chat.ToolCall("AskUser", "ask", new Dictionary<string, object?>
        {
            ["questions"] = JsonDocument.Parse("""[{"id":"color","text":"Which color?"}]""").RootElement.Clone()
        });

    private static async Task<(AgentThread Thread, ScriptedObservation Observation)> OpenScriptedAsync(AgentTestHost host)
    {
        var key = await AgentThreadTests.CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(ThreadJournalCursor.Start, null, []);
        var thread = await AgentThread.OpenAsync(host.Services, host.Dispatcher, ThreadTarget.Existing(key.SessionId, key.ThreadId));
        return (thread, observation);
    }

    private static PermissionRequestEvent Permission(string id) => new(
        id,
        "call-" + id,
        "test",
        PermissionDomains.ToolExecution,
        null,
        null,
        null,
        null,
        null,
        [
            new PermissionChoice("allow_once", "Allow once", PermissionDecisionKind.Allow),
            new PermissionChoice("deny_once", "Deny", PermissionDecisionKind.Deny)
        ]);

    private static ClientToolInvokeRequestEvent ClientToolRequest(string id, string tool) => new(
        id,
        tool,
        "call-" + id,
        new Dictionary<string, object?> { ["what"] = "apple" },
        AgentInvocationMode.Synchronous);
}
