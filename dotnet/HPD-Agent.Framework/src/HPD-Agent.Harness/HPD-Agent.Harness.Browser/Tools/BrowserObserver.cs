using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Looks at a page for <c>BrowserObserve</c>. It sends nothing that the page could notice, and switches no tab.</summary>
internal static class BrowserObserver
{
    public static async Task<BrowserLookResult> RunAsync(BrowserConversation conversation, BrowserLook look, CancellationToken cancellationToken)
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
                TreeLook s => await TreeAsync(reader, s, cancellationToken).ConfigureAwait(false),
                FindLook s => await FindAsync(reader, s, cancellationToken).ConfigureAwait(false),
                BehindLook => await BehindAsync(reader, tab, cancellationToken).ConfigureAwait(false),
                _ => throw new BrowserException(Refusal.ActionUnsupported, "This is not built yet."),
            };
            return result with { Page = reader.State, Tabs = Others(conversation, tab) };
        }
        catch (BrowserException e) { return new() { Ok = false, Error = e.Error, Page = reader?.State, Tabs = Others(conversation, tab) }; }
    }

    private static IReadOnlyList<PageState>? Others(BrowserConversation conversation, BrowserTab? but) =>
        conversation.Tabs.Where(t => t != but).OrderBy(static t => t.Number).Select(static t => t.Seen ?? new PageState(t.Name, "", "")).ToArray() is { Length: > 0 } others ? others : null;

    private static async Task<BrowserLookResult> TreeAsync(PageReader reader, TreeLook look, CancellationToken cancellationToken)
    {
        if (look.Changes) throw new BrowserException(Refusal.ActionUnsupported, "changes is not built yet.");
        var view = await reader.TreeAsync(look.On, look.From ?? 0, look.MaxDepth, look.Interactive, cancellationToken: cancellationToken).ConfigureAwait(false);
        List<Note> notes = [];
        if (view.Status >= 400) notes.Add(new(NoteKinds.Warning, $"The server answered {view.Status} for this page."));
        if (view.Loading) notes.Add(new(NoteKinds.StillLoading, "The page is still loading, so more may come."));
        if (view.Behind) notes.Add(new(NoteKinds.Warning, "A dialog of the page is open, and only that is shown. The page behind it cannot be used until it is closed."));
        return new() { Ok = true, Got = Json(view.Text, BrowserJson.Default.String), Total = view.Total, Next = view.Next, Unread = Any(view.Unread), Notes = Any(notes) };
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
