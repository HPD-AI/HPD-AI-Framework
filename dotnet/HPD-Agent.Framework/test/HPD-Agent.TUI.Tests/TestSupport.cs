using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Rendering;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Tests;

internal static class TestSupport
{
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static readonly TranscriptRenderers Renderers = new TranscriptRenderers().AddAgentCells();

    internal static Task<AgentThread> OpenAsync(this AgentTestHost host, ThreadTarget target, AgentThreadOptions? options = null)
        => AgentThread.OpenAsync(host.Services, host.Dispatcher.AsThreadDispatcher(), target, options);

    internal static async Task<(AgentThread Thread, TranscriptModel Transcript)> OpenMappedAsync(
        AgentTestHost host,
        ThreadTarget target,
        AgentTranscriptOptions? options = null,
        AgentThreadOptions? threadOptions = null)
    {
        var thread = await host.OpenAsync(target, threadOptions);
        var transcript = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript, options));
        return (thread, transcript);
    }

    /// <summary>Reads the projection on the dispatcher.</summary>
    internal static Task<T> ReadAsync<T>(this AgentTestHost host, AgentThread thread, Func<ThreadProjection, T> read)
        => host.Dispatcher.Run(() => read(thread.Projection));

    internal static async Task WaitUntilAsync(this AgentTestHost host, AgentThread thread, Func<ThreadProjection, bool> condition, string because)
    {
        try
        {
            await host.Dispatcher.WaitUntilAsync(() => condition(thread.Projection), because);
        }
        catch (TimeoutException exception)
        {
            var messages = await host.ReadAsync(thread, projection => projection.Transcript.Select(message =>
                $"{message.Id}[{message.Role},{message.Placement},{(message.IsStreaming ? "streaming" : "done")}]='{message.Text}'").ToArray());
            throw new TimeoutException(exception.Message + " Transcript: " + string.Join(" | ", messages), exception);
        }
    }

    /// <summary>
    /// Submits, and lets a gated reply start only once the thread is followed: a client whose event stream opens in the middle of a
    /// reply gets the text whole at its end, not as it is streamed.
    /// </summary>
    internal static async Task SubmitFollowedAsync(this AgentTestHost host, AgentThread thread, string text)
    {
        var followed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Chat.Start = followed.Task;
        await thread.Actions.SubmitAsync(text);
        await host.WaitUntilAsync(
            thread,
            projection => projection.Transcript.Any(message => message.Role == "user" && message.Placement == MessagePlacement.Transcript),
            "the thread's events are read");
        followed.SetResult();
    }

    internal static Task WaitIdleAsync(this AgentTestHost host, AgentThread thread)
        => host.WaitUntilAsync(thread, projection => !projection.Activity.IsBusy, "the run ends");

    internal static Task<IReadOnlyList<TranscriptEntry>> EntriesAsync(this AgentTestHost host, TranscriptModel transcript)
        => host.Dispatcher.Run(() => transcript.Snapshot().Entries);

    internal static async Task WaitForEntryAsync(this AgentTestHost host, TranscriptModel transcript, Func<TranscriptEntry, bool> match, string because)
    {
        try
        {
            await host.Dispatcher.WaitUntilAsync(() => transcript.Snapshot().Entries.Any(match), because);
        }
        catch (TimeoutException exception)
        {
            var entries = await host.EntriesAsync(transcript);
            throw new TimeoutException(
                exception.Message + " Entries: " + string.Join(" | ", entries.Select(Describe)) +
                $" [mode={host.Mode} chatCalls={host.Chat.Calls} observeCalls={host.Streaming.ObserveCalls} reads={host.Faults.Started}/{host.Faults.Open} submitted={host.Streaming.Submitted.Count}]" +
                " Faults on dispatcher: " + string.Join(" | ", host.Dispatcher.Errors.Select(error => error.Message)));
        }
    }

    internal static string Describe(TranscriptEntry entry) => entry.Cell switch
    {
        MarkdownCell markdown => $"{entry.Key}[{entry.State},{markdown.Stream.State}]='{markdown.Stream.Document.Source}'",
        ToolCallCell tool => $"{entry.Key}[{entry.State},{tool.Call.Status}]",
        ToolGroupCell group => $"{entry.Key}[{entry.State},{group.Group.Status}]",
        _ => $"{entry.Key}[{entry.State}]='{Plain(entry).Trim()}'"
    };

    internal static bool IsFinalAssistant(TranscriptEntry entry, string text)
        => entry.Key?.StartsWith("assistant:", StringComparison.Ordinal) == true &&
           entry.State == TranscriptEntryState.Final &&
           entry.Cell is MarkdownCell markdown &&
           markdown.Stream.Document.Source == text;

    internal static string Plain(TranscriptEntry entry, int width = 80)
        => TuiCapture.RenderToString(Renderers.Create(entry, width, Theme.Default, ColorSystem.TrueColor), width, 12, trimTrailingBlankLines: true);

    internal static string Plain(IComponent component, int width = 100, int height = 30)
        => TuiCapture.RenderToString(component, width, height, trimTrailingBlankLines: true);

    internal static KeyEvent Key(KeyCode code) => new(code);

    internal static IEnumerable<KeyEvent> Typed(string text) => text.Select(c => new KeyEvent(KeyCode.Character, new System.Text.Rune(c)));

    internal static async Task<ThreadKey> CreateThreadAsync(AgentTestHost host)
        => (await host.Runtime.CreateSessionAsync()).Key;
}
