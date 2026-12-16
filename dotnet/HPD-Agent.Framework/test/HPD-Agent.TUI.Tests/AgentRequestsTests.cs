using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Transcript;
using HPD.TUI.Core;
using static HPD.Agent.TUI.Tests.TestSupport;

namespace HPD.Agent.TUI.Tests;

/// <summary>
/// The request scenarios that run the real runtime, written once and run in both hosting modes: in-process
/// (<see cref="AgentRequestsTests"/>) and against a server over HTTP (<see cref="AgentRequestsRemoteTests"/>).
/// </summary>
public abstract class AgentRequestScenarios(HostMode mode)
{
    private static readonly AgentRunConfig Questions = new() { AllowUserQuestions = true };

    protected Task<AgentTestHost> CreateHostAsync(Func<AgentConfig, AgentConfig>? configure = null, bool permissions = false)
        => AgentTestHost.CreateAsync(configure, permissions, mode);

    [Fact]
    public async Task Permission_ShowsADialog_AndTheAnswerReachesTheAskingThread()
    {
        var erased = 0;
        await using var host = await CreateHostAsync(
            config => config = config.WithNativeFunction(HPDAIFunctionFactory.Create(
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
        Assert.Single(await host.Dispatcher.Run(() => thread.Projection.PendingRequests.ToArray()));

        await host.Dispatcher.Run(() => dialogHost.HandleInput(Key(KeyCode.Enter)));

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");
        var (asker, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(thread.Key, asker);
        var permission = Assert.IsType<PermissionResponseEvent>(response);
        Assert.Equal("allow_once", permission.ChoiceId);
        Assert.Equal(1, erased);
        Assert.False(await host.Dispatcher.Run(() => dialogs.HasOpenDialog));
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 0, "the request is no longer pending");
    }

    [Fact]
    public async Task Question_EscapeMinimizes_AndReopenAsksAgain()
    {
        await using var host = await CreateHostAsync(config => config with { AllowUserQuestions = true });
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
        Assert.True(await host.Dispatcher.Run(() => thread.Projection.Activity.IsBusy));

        var minimized = Assert.Single(requests.Minimized);
        Assert.Contains("Which color?", minimized.Description);
        var requestId = minimized.RequestId;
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
        await using var host = await CreateHostAsync(config => config with { AllowUserQuestions = true });
        AskOneQuestion(host);
        host.Chat.Text("thanks");
        ThreadKey key;
        {
            var (first, _) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
            await using var __ = first;
            first.Actions.RunConfig = Questions;
            await first.Actions.SubmitAsync("ask me");
            await host.Dispatcher.WaitUntilAsync(() => first.Projection.PendingRequests.Count == 1, "the question is pending");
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

    private static Func<AgentConfig, AgentConfig> EraseTool(Action onCall) => config => config = config.WithNativeFunction(HPDAIFunctionFactory.Create(
        (_, _, _) => { onCall(); return Task.FromResult<object?>("erased"); },
        new HPDAIFunctionFactoryOptions
        {
            Name = "erase",
            Description = "Erases the disk.",
            FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
        }));

    [Fact]
    public async Task Permission_PendingAfterReopen_AnsweredThroughActions_CompletesTheTurn()
    {
        var erased = 0;
        await using var host = await CreateHostAsync(EraseTool(() => Interlocked.Increment(ref erased)), permissions: true);
        host.Chat.ToolCall("erase", "call-1");
        host.Chat.Text("done");
        ThreadKey key;
        string requestId;
        {
            var (first, _) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
            await using var __ = first;
            await first.Actions.SubmitAsync("erase it");
            await host.Dispatcher.WaitUntilAsync(() => first.Projection.PendingRequests.Count == 1, "the permission is pending");
            key = first.Key!.Value;
            requestId = (await host.ReadAsync(first, projection => projection.PendingRequests[0].Id));
        }

        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId, AgentTestHost.AgentId));
        await using var _ = thread;
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 1, "the pending permission is visible after reopening");
        var pending = await host.ReadAsync(thread, projection => projection.PendingRequests[0]);
        Assert.Equal(requestId, pending.Id);
        Assert.Equal(RuntimeRequestKind.Permission, pending.Kind);
        Assert.Equal(key, pending.Thread);
        Assert.Equal(0, erased);

        var approved = await thread.Actions.ApproveAsync(requestId);

        Assert.Equal(AgentServiceStatus.Success, approved.Status);
        Assert.Equal(AgentRespondStatus.Accepted, approved.Value!.Status);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 0, "the request is no longer pending");
        Assert.Equal(1, erased);
        var (asker, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(key, asker);
        Assert.Equal("allow_once", Assert.IsType<PermissionResponseEvent>(response).ChoiceId);
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");
    }

    [Theory]
    [InlineData(ObservationFaultKind.Drop)]
    [InlineData(ObservationFaultKind.FellBehind)]
    public async Task Permission_StaysPendingAcrossAReconnect_AndTheAnswerCompletesTheTurn(ObservationFaultKind fault)
    {
        var erased = 0;
        await using var host = await CreateHostAsync(EraseTool(() => Interlocked.Increment(ref erased)), permissions: true);
        host.Chat.ToolCall("erase", "call-1");
        host.Chat.Text("done");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        await thread.Actions.SubmitAsync("erase it");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 1, "the permission is pending");
        var requestId = await host.ReadAsync(thread, projection => projection.PendingRequests[0].Id);
        await host.Dispatcher.WaitUntilAsync(() => host.Faults.Open == 1, "one observation is being read");
        var started = host.Faults.Started;

        if (fault == ObservationFaultKind.Drop)
            host.Faults.Drop();
        else
            host.Faults.FellBehind();
        await host.Dispatcher.WaitUntilAsync(() => host.Faults.Started == started + 1 && host.Faults.Open == 1 && thread.Feed == AgentThreadFeed.Live,
            "the thread reads again");

        var pending = await host.ReadAsync(thread, projection => projection.PendingRequests.Select(request => request.Id).ToArray());
        Assert.Equal([requestId], pending);
        Assert.Equal(0, erased);
        Assert.Equal(AgentServiceStatus.Success, (await thread.Actions.ApproveAsync(requestId)).Status);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 0, "the request is no longer pending");
        Assert.Equal(1, erased);
        Assert.Single(host.Responses.Answers);
        Assert.Single(await host.EntriesAsync(transcript), entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal) && IsFinalAssistant(entry, "done"));
    }

    [Fact]
    public async Task Question_AnsweredThroughActions_CompletesTheTurn()
    {
        await using var host = await CreateHostAsync(config => config with { AllowUserQuestions = true });
        AskOneQuestion(host);
        host.Chat.Text("thanks");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        thread.Actions.RunConfig = Questions;

        await thread.Actions.SubmitAsync("ask me");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 1, "the question is pending");
        var pending = await host.ReadAsync(thread, projection => projection.PendingRequests[0]);
        Assert.Equal(RuntimeRequestKind.Question, pending.Kind);
        Assert.True(await host.ReadAsync(thread, projection => projection.Activity.IsBusy));

        var answered = await thread.Actions.AnswerQuestionAsync(pending.Id, "blue");

        Assert.Equal(AgentRespondStatus.Accepted, answered.Value!.Status);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "thanks"), "the run completes");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 0, "the request is no longer pending");
        var answer = Assert.IsType<QuestionResponseEvent>(Assert.Single(host.Responses.Answers).Response);
        Assert.Equal(QuestionOutcome.Answered, answer.Outcome);
        Assert.Equal("blue", Assert.Single(answer.Answers).CustomText);
        var unknown = await thread.Actions.AnswerQuestionAsync("missing", "x");
        Assert.Equal(AgentRespondStatus.NotFound, unknown.Value!.Status);
    }

    [Fact]
    public async Task AskUserToolCall_ShowsItsQuestionAndAnswerAsText()
    {
        await using var host = await CreateHostAsync(config => config with { AllowUserQuestions = true });
        AskOneQuestion(host);
        host.Chat.Text("thanks");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        thread.Actions.RunConfig = Questions;

        await thread.Actions.SubmitAsync("ask me");
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 1, "the question is pending");
        var pending = await host.ReadAsync(thread, projection => projection.PendingRequests[0]);
        await thread.Actions.AnswerQuestionAsync(pending.Id, "blue");

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "thanks"), "the run completes");
        var call = Plain(Assert.Single(await host.EntriesAsync(transcript), entry => entry.Key!.Contains("ask", StringComparison.Ordinal) && entry.Key.StartsWith("tool", StringComparison.Ordinal)));
        Assert.Contains("Which color?", call);
        Assert.Contains("blue", call);
        Assert.DoesNotContain("{", call);
        Assert.DoesNotContain("requestId", call, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("questions", call, StringComparison.OrdinalIgnoreCase);
    }

    private static void AskOneQuestion(AgentTestHost host)
        => host.Chat.ToolCall("AskUser", "ask", new Dictionary<string, object?>
        {
            ["questions"] = JsonDocument.Parse("""[{"id":"color","text":"Which color?"}]""").RootElement.Clone()
        });
}

/// <summary>The scenarios against the in-process services, and those that script the observation itself.</summary>
public sealed class AgentRequestsTests() : AgentRequestScenarios(HostMode.InProcess)
{
    [Fact]
    public async Task AnsweredQuestion_LeavesAMarkerThatReadsAsText()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation) = await OpenScriptedAsync(host);
        await using var _ = thread;
        var transcript = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript));
        var question = new UserQuestionRequestEvent("q-1", "questions",
            [new AgentQuestion("color", "Which color?", Options: [new QuestionOption("r", "Red"), new QuestionOption("b", "Blue")])]);

        observation.Send(question, sequence: 1);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == "request:q-1" && Plain(entry).Contains("Waiting"), "the waiting marker is shown");
        observation.Send(new QuestionResponseEvent("q-1", "questions", QuestionOutcome.Answered,
            [new QuestionAnswer("color", ["b"], "and a little green")]), sequence: 2);

        await host.WaitForEntryAsync(transcript, entry => entry.Key == "request:q-1" && entry.State == TranscriptEntryState.Final,
            "the marker shows the answer");
        var marker = Plain(Assert.Single(await host.EntriesAsync(transcript), entry => entry.Key == "request:q-1"));
        Assert.Contains("Which color?", marker);
        Assert.Contains("Blue, and a little green", marker);
        Assert.DoesNotContain("{", marker);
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
        await host.Dispatcher.WaitUntilAsync(() => thread.Projection.PendingRequests.Count == 0, "the request is no longer pending");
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

    private static async Task<(AgentThread Thread, ScriptedObservation Observation)> OpenScriptedAsync(AgentTestHost host)
    {
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(ThreadJournalCursor.Start, null, []);
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId));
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

/// <summary>The same scenarios against a server over HTTP, through the remote hosting services.</summary>
public sealed class AgentRequestsRemoteTests() : AgentRequestScenarios(HostMode.Remote)
{
}
