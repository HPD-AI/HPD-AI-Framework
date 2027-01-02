using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Looks at a page for <c>BrowserObserve</c>. It sends nothing that the page could notice, and switches no tab.</summary>
internal static class BrowserObserver
{
    public static async Task<BrowserLookResult> RunAsync(BrowserConversation conversation, BrowserLook look, CancellationToken cancellationToken) =>
        conversation.Blanks.Of(await LookAsync(conversation, look, cancellationToken).ConfigureAwait(false), BrowserJson.Default.BrowserLookResult);

    private static async Task<BrowserLookResult> LookAsync(BrowserConversation conversation, BrowserLook look, CancellationToken cancellationToken)
    {
        if (StepChecks.Of(look) is { } wrong) return new() { Ok = false, Error = wrong };
        PageReader? reader = null;
        BrowserTab? tab = null;
        try
        {
            tab = conversation.TabNamed(look.Tab);
            reader = new PageReader(conversation.Hub, conversation, tab);
            var result = look switch
            {
                TreeLook s => await TreeAsync(reader, tab, s, cancellationToken).ConfigureAwait(false),
                FindLook s => await FindAsync(reader, s, cancellationToken).ConfigureAwait(false),
                TableLook s => await TableAsync(reader, s, cancellationToken).ConfigureAwait(false),
                BehindLook => await BehindAsync(reader, tab, cancellationToken).ConfigureAwait(false),
                TextLook s => await TextAsync(reader, s, cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(look)),
            };
            await reader.ToldAsync(result.Got?.GetRawText() ?? "", cancellationToken).ConfigureAwait(false);
            return result with { Page = reader.State, Tabs = Others(conversation, tab) };
        }
        catch (BrowserException e) { return new() { Ok = false, Error = e.Error, Page = reader?.State, Tabs = Others(conversation, tab) }; }
    }

    private static IReadOnlyList<PageState>? Others(BrowserConversation conversation, BrowserTab? but) =>
        conversation.Tabs.Where(t => t != but).OrderBy(static t => t.Number).Select(static t => t.Seen ?? new PageState(t.Name, "", "")).ToArray() is { Length: > 0 } others ? others : null;

    private static async Task<BrowserLookResult> TreeAsync(PageReader reader, BrowserTab tab, TreeLook look, CancellationToken cancellationToken)
    {
        // What is different is chosen by what the agent has seen, and is short by itself.
        if (look.Changes && (look.From is not null || look.MaxDepth is not null || look.Interactive)) throw new BrowserException(Refusal.InvalidStep, "changes goes with on alone.") { Hint = "Leave out from, maxDepth and interactive." };
        var (view, text) = look.Changes
            ? await new PageShower(reader, tab).ShowAsync(look.On, keep: false, cancellationToken: cancellationToken).ConfigureAwait(false)
            : (await reader.TreeAsync(look.On, look.From ?? 0, look.MaxDepth, look.Interactive, cancellationToken: cancellationToken).ConfigureAwait(false), null);
        List<Note> notes = [];
        if (view.Status >= 400) notes.Add(new(NoteKinds.Warning, $"The server answered {view.Status} for this page."));
        if (view.Loading) notes.Add(new(NoteKinds.StillLoading, "The page is still loading, so more may come."));
        if (view.Behind) notes.Add(new(NoteKinds.Warning, "A dialog of the page is open, and only that is shown. The page behind it cannot be used until it is closed."));
        return new() { Ok = true, Got = Json(text ?? view.Text, BrowserJson.Default.String), Total = look.Changes ? null : view.Total, Next = view.Next, Unread = Any(view.Unread), Notes = Any(notes) };
    }

    private static async Task<BrowserLookResult> FindAsync(PageReader reader, FindLook look, CancellationToken cancellationToken)
    {
        var (found, total, unread) = await reader.FindAsync(look.On, look.Pattern, look.Limit, look.Links, cancellationToken).ConfigureAwait(false);
        return new()
        {
            Ok = true, Total = total, Unread = Any(unread),
            Got = Json([.. found.Select(static f => new Match(f.On, f.Text, f.Under, f.Screen, f.Address))], BrowserJson.Default.IReadOnlyListMatch),
        };
    }

    private static async Task<BrowserLookResult> TextAsync(PageReader reader, TextLook look, CancellationToken cancellationToken)
    {
        var (text, total, next) = await reader.TextAsync(look.On, look.From ?? 0, cancellationToken).ConfigureAwait(false);
        return new() { Ok = true, Got = Json(text, BrowserJson.Default.String), Total = total, Next = next };
    }

    private static async Task<BrowserLookResult> TableAsync(PageReader reader, TableLook look, CancellationToken cancellationToken)
    {
        var from = look.From ?? 0;
        var table = await reader.RowsAsync(look.On, look.Columns, from, look.Limit, look.Links, cancellationToken).ConfigureAwait(false);
        List<Note> notes = [];
        if (table.Missing.Count > 0) notes.Add(new(NoteKinds.Warning, $"There is no column {string.Join(", ", table.Missing.Select(static m => $"'{m}'"))}. The columns are: {string.Join(", ", table.Rows.Columns ?? [])}."));
        if (table.More is not null) notes.Add(new(NoteKinds.Warning, table.Next is { } next
            ? $"These are the rows of this page of the list. {next} brings the next: {{\"step\": \"collect\", \"on\": {{\"ref\": \"{look.On.Ref ?? table.Rows.All.FirstOrDefault()?.On?.Ref}\"}}, \"more\": {{\"ref\": \"{next}\"}}}} gets them all."
            : "These are the rows that are loaded. More come when it is scrolled, as the collect step does."));
        var end = from + table.Rows.All.Count;
        return new() { Ok = true, Got = Json(table.Rows, BrowserJson.Default.Rows), Total = table.Total ?? (table.More is null ? table.Rows.Found : null), Next = end < table.Rows.Found ? end : null, Notes = Any(notes) };
    }

    private static async Task<BrowserLookResult> BehindAsync(PageReader reader, BrowserTab tab, CancellationToken cancellationToken)
    {
        var (notes, total) = tab.Traffic.Look();
        // Where the tab is belongs to every answer, and is no reason to have none.
        try { await reader.WhereAsync(cancellationToken).ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { notes = [.. notes, new(NoteKinds.Warning, e.Message)]; }
        return new() { Ok = true, Got = Json(notes, BrowserJson.Default.IReadOnlyListNote), Total = total };
    }

    private static JsonElement Json<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.SerializeToElement(value, type);
    private static IReadOnlyList<T>? Any<T>(IReadOnlyList<T> list) => list.Count > 0 ? list : null;
}
