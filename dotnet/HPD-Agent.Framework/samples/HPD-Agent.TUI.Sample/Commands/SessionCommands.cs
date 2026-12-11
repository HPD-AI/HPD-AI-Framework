using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Components;
using HPD.TUI.Flows;
using HPD.TUI.Layout;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>
/// /sessions and /thread: browse, open, rename and delete stored sessions and the threads in the current one.
/// With no arguments each opens a browser (pick an item, then what to do with it); the subcommands do the same in
/// one line and complete ids from what the last listing saw.
/// </summary>
internal sealed class SessionCommands
{
    private const string MainThread = "main";
    private readonly ChatApp _app;

    // Ids for argument completion. Completion runs synchronously while typing, so it reads these instead of the store.
    private IReadOnlyList<string> _sessionIds = [];
    private IReadOnlyList<string> _threadIds = [];

    private SessionCommands(ChatApp app) => _app = app;

    private IAgentSessionService Sessions => _app.Services.Sessions;

    private IAgentThreadService Threads => _app.Services.Threads;

    public static void Register(ChatApp app)
    {
        var commands = new SessionCommands(app);
        app.Commands
            .Register(new CommandDescriptor("sessions", (context, _) => commands.SessionsAsync(CommandText.Args(context)).AsValueTask())
            {
                Description = "Open, rename, delete or start sessions",
                Category = "Sessions",
                ArgumentHint = "[switch <id> [thread] | new [title] | rename <id> <title> | delete <id>]",
                CompleteArgumentsAsync = CommandText.Complete(
                    static () => ["switch", "new", "rename", "delete"],
                    verb => verb is "switch" or "rename" or "delete" ? commands._sessionIds : []),
                Order = 20
            })
            .Register(new CommandDescriptor("thread", (context, _) => commands.ThreadAsync(CommandText.Args(context)).AsValueTask())
            {
                Description = "Open, rename, delete or start threads",
                Category = "Sessions",
                ArgumentHint = "[switch <id> | new [id] [name] | rename <id> <name> | delete <id> [recursive] | tree]",
                CompleteArgumentsAsync = CommandText.Complete(
                    static () => ["switch", "new", "rename", "delete", "tree"],
                    verb => verb is "switch" or "rename" or "delete" ? commands._threadIds : []),
                Order = 21
            });
        _ = commands.LoadIdsAsync();
    }

    // ---- /sessions -----------------------------------------------------------------------------------------------

    private async Task SessionsAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                await BrowseSessionsAsync();
                break;
            case ["switch", var id, ..]:
                await OpenSessionAsync(id, args.Length > 2 ? args[2] : null);
                break;
            case ["new" or "create", ..]:
                await CreateSessionAsync(string.Join(' ', args.Skip(1)));
                break;
            case ["rename", var id, _, ..]:
                await RenameSessionAsync(id, string.Join(' ', args.Skip(2)));
                break;
            case ["delete", var id]:
                await DeleteSessionAsync(id, confirm: false);
                break;
            default:
                await _app.NoticeAsync("Usage", "/sessions [switch <id> [thread] | new [title] | rename <id> <title> | delete <id>]", TranscriptSeverity.Warning);
                break;
        }
    }

    private sealed class SessionBrowse
    {
        public SessionDto? Session;
    }

    private async Task BrowseSessionsAsync()
    {
        var sessions = await ListSessionsAsync();
        if (sessions.Count == 0)
        {
            await _app.NoticeAsync("No sessions yet", "Send a message to start one.");
            return;
        }

        var current = _app.Thread.Target.SessionId;
        await _app.Dialogs.RunStepsAsync(new SessionBrowse(), steps => steps
            .Step(async (dialogs, state, ct) =>
            {
                var picked = await dialogs.SelectAsync(
                    $"Sessions ({sessions.Count})",
                    sessions,
                    session => DescribeSession(session, current),
                    allowFilter: true,
                    cancellationToken: ct);
                state.Session = picked.Value;
                return picked.ToStep();
            })
            .Step(async (dialogs, state, ct) =>
            {
                var session = state.Session!;
                var isCurrent = session.Id == current;
                string[] actions = isCurrent ? ["Rename", "Back"] : ["Open", "Rename", "Delete", "Back"];
                var action = await dialogs.SelectAsync(DescribeSession(session, current), actions, static action => action, cancellationToken: ct);
                if (!action.IsSubmitted)
                    return action.ToStep();
                switch (action.Value)
                {
                    case "Open":
                        await OpenSessionAsync(session.Id, null);
                        return FlowStep.Finish;
                    case "Rename":
                        var title = await dialogs.InputAsync("New title", ChatApp.TitleOf(session), cancellationToken: ct);
                        if (!title.IsSubmitted)
                            return FlowStep.Back;
                        await RenameSessionAsync(session.Id, title.Value!);
                        return FlowStep.Finish;
                    case "Delete":
                        await DeleteSessionAsync(session.Id, confirm: true);
                        return FlowStep.Finish;
                    default:
                        return FlowStep.Back;
                }
            }));
    }

    private async Task OpenSessionAsync(string sessionId, string? threadId)
    {
        if (await Sessions.GetSessionAsync(sessionId) is not { } session)
        {
            await _app.NoticeAsync($"No session {sessionId}", null, TranscriptSeverity.Warning);
            return;
        }

        if (threadId is null)
        {
            // Open "main" when it exists, otherwise the thread used last.
            var threads = await Threads.ListThreadsAsync(sessionId);
            if (!await _app.SucceededAsync(threads.Status, threads.ErrorMessage, "Could not list the session's threads"))
                return;
            threadId = threads.Value!.FirstOrDefault(static thread => thread.Id == MainThread)?.Id
                       ?? threads.Value!.OrderByDescending(static thread => thread.LastActivity).FirstOrDefault()?.Id;
            if (threadId is null)
            {
                var created = await Threads.CreateThreadAsync(sessionId, new CreateThreadRequest(MainThread, null, null, null));
                if (!await _app.SucceededAsync(created.Status, created.ErrorMessage, "Could not create a thread"))
                    return;
                threadId = MainThread;
            }
        }

        var navigated = await _app.Thread.Actions.NavigateAsync(ThreadTarget.Existing(sessionId, threadId, _app.AgentId));
        if (await _app.SucceededAsync(navigated.Status, navigated.ErrorMessage, $"Could not open session {sessionId}"))
        {
            await _app.ShowSessionTitleAsync(sessionId, ChatApp.TitleOf(session));
            _ = LoadIdsAsync();
        }
    }

    private async Task CreateSessionAsync(string title)
    {
        var metadata = title.Length > 0 ? new Dictionary<string, object> { ["title"] = title } : null;
        var session = await Sessions.CreateSessionAsync(new CreateSessionRequest(Metadata: metadata));
        var created = await Threads.CreateThreadAsync(session.Id, new CreateThreadRequest(MainThread, null, null, null));
        if (await _app.SucceededAsync(created.Status, created.ErrorMessage, "Could not create the session's thread"))
            await OpenSessionAsync(session.Id, MainThread);
    }

    private async Task RenameSessionAsync(string sessionId, string title)
    {
        if (await Sessions.GetSessionAsync(sessionId) is not { } session)
        {
            await _app.NoticeAsync($"No session {sessionId}", null, TranscriptSeverity.Warning);
            return;
        }

        // Keep the other metadata; only the title changes.
        var metadata = session.Metadata?.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value)
                       ?? new Dictionary<string, object?>();
        metadata["title"] = title;
        if (await Sessions.UpdateSessionAsync(sessionId, new UpdateSessionRequest(metadata)) is null)
        {
            await _app.NoticeAsync($"Could not rename {sessionId}", null, TranscriptSeverity.Error);
            return;
        }

        await _app.NoticeAsync("Session renamed", title);
        if (sessionId == _app.Thread.Target.SessionId)
            await _app.ShowSessionTitleAsync(sessionId, title);
    }

    private async Task DeleteSessionAsync(string sessionId, bool confirm)
    {
        if (sessionId == _app.Thread.Target.SessionId)
        {
            await _app.NoticeAsync("That is the current session", "Open another one first.", TranscriptSeverity.Warning);
            return;
        }

        if (confirm && (await _app.Dialogs.ConfirmAsync($"Delete session {sessionId} and all its threads?", false)).Value != true)
            return;
        if (await Sessions.DeleteSessionAsync(sessionId))
            await _app.NoticeAsync("Session deleted", sessionId);
        else
            await _app.NoticeAsync($"No session {sessionId}", null, TranscriptSeverity.Warning);
        _ = LoadIdsAsync();
    }

    // ---- /thread -------------------------------------------------------------------------------------------------

    private async Task ThreadAsync(string[] args)
    {
        if (_app.Thread.Target.SessionId is not { } sessionId)
        {
            await _app.NoticeAsync("No session yet", "Send a message first; the session starts with it.");
            return;
        }

        switch (args)
        {
            case [] or ["list"]:
                await BrowseThreadsAsync(sessionId);
                break;
            case ["switch", var id]:
                await OpenThreadAsync(sessionId, id);
                break;
            case ["new" or "create", ..]:
                await CreateThreadAsync(sessionId, args.Length > 1 ? args[1] : null, args.Length > 2 ? string.Join(' ', args.Skip(2)) : null);
                break;
            case ["rename", var id, _, ..]:
                await RenameThreadAsync(sessionId, id, string.Join(' ', args.Skip(2)));
                break;
            case ["delete", var id, ..]:
                await DeleteThreadAsync(sessionId, id, recursive: args is [_, _, "recursive"], confirm: false);
                break;
            case ["tree"]:
                await ShowTreeAsync(sessionId);
                break;
            default:
                await _app.NoticeAsync("Usage", "/thread [switch <id> | new [id] [name] | rename <id> <name> | delete <id> [recursive] | tree]", TranscriptSeverity.Warning);
                break;
        }
    }

    private sealed class ThreadBrowse
    {
        public ThreadDto? Thread;
    }

    private async Task BrowseThreadsAsync(string sessionId)
    {
        var threads = await ListThreadsAsync(sessionId);
        if (threads is null)
            return;

        var current = _app.Thread.Target.ThreadId;
        await _app.Dialogs.RunStepsAsync(new ThreadBrowse(), steps => steps
            .Step(async (dialogs, state, ct) =>
            {
                var picked = await dialogs.SelectAsync(
                    $"Threads ({threads.Count})",
                    threads,
                    thread => DescribeThread(thread, current),
                    allowFilter: true,
                    cancellationToken: ct);
                state.Thread = picked.Value;
                return picked.ToStep();
            })
            .Step(async (dialogs, state, ct) =>
            {
                var thread = state.Thread!;
                string[] actions = thread.Id == current ? ["Rename", "Back"] : ["Open", "Rename", "Delete", "Back"];
                var action = await dialogs.SelectAsync(DescribeThread(thread, current), actions, static action => action, cancellationToken: ct);
                if (!action.IsSubmitted)
                    return action.ToStep();
                switch (action.Value)
                {
                    case "Open":
                        await OpenThreadAsync(sessionId, thread.Id);
                        return FlowStep.Finish;
                    case "Rename":
                        var name = await dialogs.InputAsync("New name", thread.Name, cancellationToken: ct);
                        if (!name.IsSubmitted)
                            return FlowStep.Back;
                        await RenameThreadAsync(sessionId, thread.Id, name.Value!);
                        return FlowStep.Finish;
                    case "Delete":
                        await DeleteThreadAsync(sessionId, thread.Id, recursive: true, confirm: true);
                        return FlowStep.Finish;
                    default:
                        return FlowStep.Back;
                }
            }));
    }

    private async Task OpenThreadAsync(string sessionId, string threadId)
    {
        var navigated = await _app.Thread.Actions.NavigateAsync(ThreadTarget.Existing(sessionId, threadId, _app.AgentId));
        await _app.SucceededAsync(navigated.Status, navigated.ErrorMessage, $"Could not open thread {threadId}");
    }

    private async Task CreateThreadAsync(string sessionId, string? threadId, string? name)
    {
        var created = await Threads.CreateThreadAsync(
            sessionId,
            new CreateThreadRequest(threadId ?? Guid.NewGuid().ToString("N"), name, null, null));
        if (await _app.SucceededAsync(created.Status, created.ErrorMessage, "Could not create the thread"))
        {
            await OpenThreadAsync(sessionId, created.Value!.Id);
            _ = LoadIdsAsync();
        }
    }

    private async Task RenameThreadAsync(string sessionId, string threadId, string name)
    {
        var updated = await Threads.UpdateThreadAsync(sessionId, threadId, new UpdateThreadRequest(name, null, null));
        if (await _app.SucceededAsync(updated.Status, updated.ErrorMessage, $"Could not rename thread {threadId}"))
            await _app.NoticeAsync("Thread renamed", name);
    }

    private async Task DeleteThreadAsync(string sessionId, string threadId, bool recursive, bool confirm)
    {
        if (threadId == _app.Thread.Target.ThreadId)
        {
            await _app.NoticeAsync("That is the current thread", "Open another one first.", TranscriptSeverity.Warning);
            return;
        }

        if (confirm && (await _app.Dialogs.ConfirmAsync($"Delete thread {threadId} and its forks?", false)).Value != true)
            return;
        var deleted = await Threads.DeleteThreadAsync(sessionId, threadId, recursive);
        if (await _app.SucceededAsync(deleted.Status, deleted.ErrorMessage, $"Could not delete thread {threadId}"))
            await _app.NoticeAsync("Thread deleted", threadId);
        _ = LoadIdsAsync();
    }

    private async Task ShowTreeAsync(string sessionId)
    {
        var threads = await ListThreadsAsync(sessionId);
        if (threads is null)
            return;

        var current = _app.Thread.Target.ThreadId;
        var lines = new List<string>();
        void Walk(string? parent, string indent)
        {
            foreach (var thread in threads.Where(thread => thread.ForkedFrom == parent).OrderBy(static thread => thread.CreatedAt))
            {
                lines.Add(indent + DescribeThread(thread, current));
                Walk(thread.Id, indent + "  ");
            }
        }

        Walk(null, "");
        await _app.NoticeAsync($"Threads in {ChatApp.Short(sessionId)}", string.Join('\n', lines));
    }

    // ---- shared --------------------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<SessionDto>> ListSessionsAsync()
    {
        var sessions = (await Sessions.SearchSessionsAsync(new SearchSessionsRequest(null, Limit: 200)))
            .OrderByDescending(static session => session.LastActivity)
            .ToArray();
        _sessionIds = sessions.Select(static session => session.Id).ToArray();
        return sessions;
    }

    private async Task<IReadOnlyList<ThreadDto>?> ListThreadsAsync(string sessionId)
    {
        var threads = await Threads.ListThreadsAsync(sessionId);
        if (!await _app.SucceededAsync(threads.Status, threads.ErrorMessage, "Could not list threads"))
            return null;
        _threadIds = threads.Value!.Select(static thread => thread.Id).ToArray();
        return threads.Value!.OrderByDescending(static thread => thread.LastActivity).ToArray();
    }

    private async Task LoadIdsAsync()
    {
        try
        {
            await ListSessionsAsync();
            if (_app.Thread.Target.SessionId is { } sessionId &&
                await Threads.ListThreadsAsync(sessionId) is { Status: AgentServiceStatus.Success, Value: { } threads })
                _threadIds = threads.Select(static thread => thread.Id).ToArray();
        }
        catch (Exception)
        {
            // Completion just offers less.
        }
    }

    private static string DescribeSession(SessionDto session, string? current)
    {
        var title = ChatApp.TitleOf(session) ?? "(untitled)";
        var mark = session.Id == current ? "  ● current" : "";
        return $"{ChatApp.Short(session.Id)}  {title}  · {session.LastActivity.ToLocalTime():g}{mark}";
    }

    private static string DescribeThread(ThreadDto thread, string? current)
    {
        var name = thread.Name is { Length: > 0 } && thread.Name != thread.Id ? $"  {thread.Name}" : "";
        var fork = thread.ForkedFrom is { } from ? $"  fork of {ChatApp.Short(from)}" : "";
        var mark = thread.Id == current ? "  ● current" : "";
        return $"{ChatApp.Short(thread.Id)}{name}  {thread.MessageCount} messages{fork}{mark}";
    }
}
