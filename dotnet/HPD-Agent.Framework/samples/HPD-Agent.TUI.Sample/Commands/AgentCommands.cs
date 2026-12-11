using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Sample.Shell;
using HPD.TUI.Flows;
using HPD.TUI.Models;
using HPD.TUI.Transcript;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>
/// /agents: the agents the runtime knows; switch which one answers, or delete a stored one.
/// /subagents: the threads the current thread's subagents run in; open one to watch or answer it.
/// </summary>
internal sealed class AgentCommands
{
    private readonly ChatApp _app;
    private IReadOnlyList<string> _agentIds = [];

    private AgentCommands(ChatApp app) => _app = app;

    public static void Register(ChatApp app)
    {
        var commands = new AgentCommands(app);
        app.Commands
            .Register(new CommandDescriptor("agents", (context, _) => commands.AgentsAsync(CommandText.Args(context)).AsValueTask())
            {
                Description = "Switch or delete agents",
                Category = "Agents",
                ArgumentHint = "[switch <id> [session] [thread] | delete <id>]",
                CompleteArgumentsAsync = CommandText.Complete(
                    static () => ["switch", "delete"],
                    verb => verb is "switch" or "delete" ? commands._agentIds : []),
                Order = 30
            })
            .Register(new CommandDescriptor("subagents", (_, _) => commands.SubagentsAsync().AsValueTask())
            {
                Description = "Open a subagent of this thread",
                Category = "Agents",
                Order = 31
            });
        _ = commands.ListAgentsAsync();
    }

    private async Task AgentsAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                await BrowseAsync();
                break;
            case ["switch", var id, ..]:
                await SwitchAsync(id, args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null);
                break;
            case ["delete", var id]:
                await DeleteAsync(id, confirm: false);
                break;
            default:
                await _app.NoticeAsync("Usage", "/agents [switch <id> [session] [thread] | delete <id>]", TranscriptSeverity.Warning);
                break;
        }
    }

    private sealed class Browse
    {
        public AgentDefinitionDto? Agent;
    }

    private async Task BrowseAsync()
    {
        var agents = await ListAgentsAsync();
        var current = _app.AgentId;
        await _app.Dialogs.RunStepsAsync(new Browse(), steps => steps
            .Step(async (dialogs, state, ct) =>
            {
                var picked = await dialogs.SelectAsync($"Agents ({agents.Count})", agents, agent => Describe(agent, current), cancellationToken: ct);
                state.Agent = picked.Value;
                return picked.ToStep();
            })
            .Step(async (dialogs, state, ct) =>
            {
                var agent = state.Agent!;
                var actions = new List<string>();
                if (agent.Id != current)
                    actions.Add("Use");
                if (agent.IsEditable && agent.Id != current)
                    actions.Add("Delete");
                actions.Add("Back");
                var action = await dialogs.SelectAsync(Describe(agent, current), actions, static action => action, cancellationToken: ct);
                if (!action.IsSubmitted)
                    return action.ToStep();
                switch (action.Value)
                {
                    case "Use":
                        await SwitchAsync(agent.Id, null, null);
                        return FlowStep.Finish;
                    case "Delete":
                        await DeleteAsync(agent.Id, confirm: true);
                        return FlowStep.Finish;
                    default:
                        return FlowStep.Back;
                }
            }));
    }

    // The agent answers from the next message on. Without a session it starts a fresh draft for that agent; with
    // one it opens that thread under the agent.
    private async Task SwitchAsync(string agentId, string? sessionId, string? threadId)
    {
        if (await _app.Services.Agents.GetAgentAsync(agentId) is null)
        {
            await _app.NoticeAsync($"No agent {agentId}", null, TranscriptSeverity.Warning);
            return;
        }

        if (sessionId is not null && threadId is null)
        {
            threadId = (await _app.Services.Sessions.GetSessionAsync(sessionId))?.FirstThreadId;
            if (threadId is null)
            {
                await _app.NoticeAsync($"Session {sessionId} has no first thread; name the thread to open", null, TranscriptSeverity.Warning);
                return;
            }
        }

        var target = sessionId is null
            ? ThreadTarget.Draft(agentId)
            : ThreadTarget.Existing(sessionId, threadId!, agentId);
        var navigated = await _app.Thread.Actions.NavigateAsync(target);
        if (await _app.SucceededAsync(navigated.Status, navigated.ErrorMessage, $"Could not switch to {agentId}"))
            await _app.NoticeAsync($"Now talking to {agentId}", sessionId is null ? "Your next message starts a new session." : null);
    }

    private async Task DeleteAsync(string agentId, bool confirm)
    {
        if (agentId == _app.AgentId)
        {
            await _app.NoticeAsync("That is the current agent", "Switch to another one first.", TranscriptSeverity.Warning);
            return;
        }

        if (confirm && (await _app.Dialogs.ConfirmAsync($"Delete agent {agentId}?", false)).Value != true)
            return;
        var deleted = await _app.Services.Agents.DeleteAgentAsync(agentId);
        if (await _app.SucceededAsync(deleted.Status, deleted.ErrorMessage, $"Could not delete {agentId}"))
            await _app.NoticeAsync("Agent deleted", agentId);
        await ListAgentsAsync();
    }

    private async Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync()
    {
        var agents = (await _app.Services.Agents.ListAgentsAsync())
            .OrderByDescending(static agent => agent.IsDefault)
            .ThenBy(static agent => agent.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _agentIds = agents.Select(static agent => agent.Id).ToArray();
        return agents;
    }

    private static string Describe(AgentDefinitionDto agent, string current)
    {
        var notes = new List<string> { agent.Source.ToString().ToLowerInvariant() };
        if (agent.IsDefault) notes.Add("default");
        if (agent.Id == current) notes.Add("● current");
        return $"{agent.Id}  {string.Join(" · ", notes)}";
    }

    // ---- /subagents ----------------------------------------------------------------------------------------------

    private async Task SubagentsAsync()
    {
        if (_app.Thread.Target.Key is not { } parent)
        {
            await _app.NoticeAsync("No subagents yet", "This thread has not started.");
            return;
        }

        var threads = await _app.Services.Threads.ListThreadsAsync(parent.SessionId);
        if (!await _app.SucceededAsync(threads.Status, threads.ErrorMessage, "Could not list threads"))
            return;
        var children = threads.Value!
            .Where(thread => thread.ParentThread == parent)
            .OrderByDescending(static thread => thread.LastActivity)
            .ToArray();
        if (children.Length == 0)
        {
            await _app.NoticeAsync("No subagents", "This thread has not started any.");
            return;
        }

        var picked = await _app.Dialogs.SelectAsync(
            $"Subagents of {ChatApp.Short(parent.ThreadId)}",
            children,
            static child => $"{child.Name ?? ChatApp.Short(child.Id)}  {child.MessageCount} messages  · {child.LastActivity.ToLocalTime():t}");
        if (!picked.IsSubmitted)
            return;

        // The child thread has no agent id of its own here, so it opens under the current agent; the thread's
        // history and requests are the child's.
        var navigated = await _app.Thread.Actions.NavigateAsync(
            ThreadTarget.Existing(parent.SessionId, picked.Value!.Id, _app.AgentId));
        if (await _app.SucceededAsync(navigated.Status, navigated.ErrorMessage, "Could not open the subagent"))
            await _app.NoticeAsync($"Watching {picked.Value!.Name ?? picked.Value.Id}", $"/thread switch {parent.ThreadId} goes back.");
    }
}
