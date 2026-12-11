using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.TUI.Core;
using HPD.TUI.Markdown;
using HPD.TUI.Rendering;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI.Tests;

internal static class TestSupport
{
    internal static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static readonly TranscriptRenderers Renderers = new TranscriptRenderers().AddAgentCells();

    internal static async Task<(AgentThread Thread, TranscriptModel Transcript)> OpenMappedAsync(
        AgentTestHost host,
        ThreadTarget target,
        AgentTranscriptOptions? options = null,
        AgentThreadOptions? threadOptions = null)
    {
        var thread = await AgentThread.OpenAsync(host.Services, host.Dispatcher, target, threadOptions);
        var transcript = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript, options));
        return (thread, transcript);
    }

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
                " Faults on dispatcher: " + string.Join(" | ", host.Dispatcher.Errors.Select(error => error.Message)));
        }
    }

    internal static string Describe(TranscriptEntry entry) => entry.Cell switch
    {
        MarkdownCell markdown => $"{entry.Key}[{entry.State},{markdown.Stream.State}]='{markdown.Stream.Document.Source}'",
        ToolCallCell tool => $"{entry.Key}[{entry.State},{tool.Call.Status}]",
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
}
