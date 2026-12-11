using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>/help, /new, /fork, /compact, /clear and /questions: commands about the conversation in front of you.</summary>
internal static class ChatCommands
{
    public static void Register(ChatApp app)
    {
        app.Commands
            .Register(new CommandDescriptor("help", (_, _) => app.OnUi(() => ShowHelp(app)).AsValueTask())
            {
                Description = "List the commands",
                Category = "Chat",
                Order = 0
            })
            .Register(new CommandDescriptor("new", (context, _) => NewAsync(app, CommandText.Args(context)).AsValueTask())
            {
                Description = "Start a new thread (or session)",
                Category = "Chat",
                ArgumentHint = "[session]",
                CompleteArgumentsAsync = CommandText.Complete(static () => ["session"]),
                Order = 10
            })
            .Register(new CommandDescriptor("fork", (_, _) => ForkAsync(app).AsValueTask())
            {
                Description = "Copy this thread and switch to the copy",
                Category = "Chat",
                Order = 11
            })
            .Register(new CommandDescriptor("compact", (_, _) => CompactAsync(app).AsValueTask())
            {
                Description = "Summarise the thread to save context",
                Category = "Chat",
                Order = 12
            })
            .Register(new CommandDescriptor("clear", (_, _) => app.OnUi(() => app.Transcript.ClearAll()).AsValueTask())
            {
                Description = "Clear the screen; the thread keeps it all",
                Category = "Chat",
                Order = 13
            })
            .Register(new CommandDescriptor("questions", (_, _) => QuestionsAsync(app).AsValueTask())
            {
                Description = "Reopen a request you put aside",
                Category = "Chat",
                Order = 14
            });
    }

    private static void ShowHelp(ChatApp app)
    {
        var rows = app.Commands.OrderedCommands
            .Where(static command => !command.Hidden)
            .Select(static command => ($"/{command.SlashName}", command.Description ?? command.Title))
            .Concat([
                ("Esc", "Cancel the running turn, or close a dialog"),
                ("PageUp / PageDown", "Scroll the transcript"),
                ("Ctrl+C", "Quit")
            ]);
        app.Notice("Commands  · type one to see its arguments", Columns.Two(rows, Brand.Cyan, Brand.Muted));
    }

    private static async Task NewAsync(ChatApp app, string[] args)
    {
        if (args is ["session", ..])
        {
            // A draft becomes a session on the first message; the old one stays in /sessions.
            var navigated = await app.Thread.Actions.NavigateAsync(ThreadTarget.Draft(app.AgentId));
            if (await app.SucceededAsync(navigated.Status, navigated.ErrorMessage, "Could not start a session"))
                await app.OnUi(() => app.Notice("New session", "Your next message starts it."));
            return;
        }

        var created = await app.Thread.Actions.NewThreadAsync();
        if (await app.SucceededAsync(created.Status, created.ErrorMessage, "Could not start a thread"))
            await app.NoticeAsync("New thread", created.Value?.Id);
    }

    private static async Task ForkAsync(ChatApp app)
    {
        var forked = await app.Thread.Actions.ForkAsync();
        if (await app.SucceededAsync(forked.Status, forked.ErrorMessage, "Could not fork"))
            await app.NoticeAsync("Forked", $"Now on thread {forked.Value?.Target.Id}.");
    }

    private static async Task CompactAsync(ChatApp app)
    {
        var compacted = await app.Thread.Actions.CompactAsync();
        if (await app.SucceededAsync(compacted.Status, compacted.ErrorMessage, "Could not compact"))
            await app.NoticeAsync("Compacted", "The thread was summarised.");
    }

    private static async Task QuestionsAsync(ChatApp app)
    {
        var minimized = app.Requests.Minimized;
        if (minimized.Count == 0)
        {
            await app.NoticeAsync("No questions waiting");
            return;
        }

        var picked = minimized.Count == 1
            ? minimized[0]
            : (await app.Dialogs.SelectAsync("Reopen which request?", minimized, Describe)).Value;
        if (picked?.Request is IAgentRequestEvent request)
            await app.Requests.ReopenAsync(request.RequestId);
    }

    private static string Describe(PendingAgentRequestDto pending) => pending.Request switch
    {
        PermissionRequestEvent permission => $"Permission: {permission.FunctionName ?? permission.Action ?? permission.PermissionDomain}",
        UserQuestionRequestEvent question => $"Question: {question.Questions.FirstOrDefault()?.Text}",
        ParentQuestionRequestEvent question => $"{question.SourceName} asks: {question.Questions.FirstOrDefault()?.Text}",
        var other => other.GetType().Name
    };
}

internal static class TaskExtensions
{
    public static ValueTask AsValueTask(this Task task) => new(task);
}
