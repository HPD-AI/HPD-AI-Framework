using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>
/// Runs actions of the vocabulary in a tab. So far what needs no script in the page: connecting, contexts, tabs and addresses. The rest
/// comes with the tool.
/// </summary>
internal class BrowserSteps(BrowserHub hub, BrowserConversation? conversation = null, BrowserTab? tab = null) : IStepHost
{
    private BrowserTab? _tab = tab;

    public BrowserProtocol Protocol => hub.Client.Protocol;
    protected BrowserHub Hub => hub;
    public BrowserTab Tab => _tab ?? throw new InvalidOperationException("The step needs a tab.");

    public Task RunAsync(SessionWork work, StepValues values, CancellationToken cancellationToken) =>
        StepRunner.RunAsync(this, BrowserActions.For(work, Protocol), values, cancellationToken);

    public Task RunAsync(BrowserAction action, StepValues values, CancellationToken cancellationToken)
    {
        var routes = BrowserActions.For(action).Routes;
        return RunAsync(routes.First(static r => r.Css is null), values, cancellationToken);
    }

    public async Task RunAsync(ActionRoute route, StepValues values, CancellationToken cancellationToken)
    {
        if (conversation is not null) values["context"] = conversation.Id;
        if (_tab is not null) Use(_tab, values);
        if (route.Uses is { } other) await RunAsync(other, values, cancellationToken).ConfigureAwait(false);
        else await StepRunner.RunAsync(this, route.Steps(Protocol), values, cancellationToken).ConfigureAwait(false);
    }

    private void Use(BrowserTab tab, StepValues values)
    {
        _tab = tab;
        values["tab"] = values["target"] = tab.Id;
        values.TryAdd("frame", tab.Id);
    }

    public virtual async Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken)
    {
        string? session = null;
        if (Protocol == BrowserProtocol.Cdp && step.To != StepTarget.Browser)
        {
            if (values.TryGetValue("session", out var given)) session = (string?)given;
            else
            {
                await Tab.UseAsync(cancellationToken).ConfigureAwait(false);
                session = Tab.Session;
            }
        }

        if (step.Method is "Target.closeTarget" or "browsingContext.close" && conversation?.Sending.Hold is { } hold) await hold.LeaveAsync(Tab).ConfigureAwait(false);
        // Each in a window of its own: of a window Firefox draws only the tab in front, and the page of one behind it neither scrolls nor shows what a scrolled page brings. So conversations would stop each other.
        if (step.Method == "browsingContext.create") parameters = StepTemplate.Fill("""{"type":"window","userContext":"$context"}""", values);
        var changesTabs = step.Method is "browsingContext.create" or "browsingContext.close" or "browser.removeUserContext";
        if (changesTabs) await hub.TabChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        // To be let in is still a part of its start, and on a busy machine takes as long.
        TimeSpan? within = step.Method is "session.new" or "Browser.getVersion" ? StartedBrowser.GreetingTime : null;
        try { values.Last = await hub.Client.SendAsync(step.Method, parameters, session, within, cancellationToken).ConfigureAwait(false); }
        catch (BrowserException refused) when (step.Repeat == StepRepeat.Events && hub.Client.End is null)
        {
            // One event the browser does not know is no reason to have none.
            hub.Unheard[(string)values["event"]!] = refused.Message;
            return;
        }
        finally { if (changesTabs) hub.TabChange.Release(); }

        // A new tab: on CDP it is used once it was prepared, on BiDi at once.
        if (step.Method is "Target.createTarget" or "browsingContext.create")
        {
            BrowserTab opened;
            for (var again = NewTabs; ; again--)
            {
                opened = await FindAsync(values.Last.GetProperty(step.Method == "Target.createTarget" ? "targetId" : "context").GetString()!, cancellationToken).ConfigureAwait(false);
                if (again == 0) await opened.UseAsync(cancellationToken).ConfigureAwait(false);
                else if (!await opened.IsReadyAsync(BrowserTiming.NewTab, cancellationToken).ConfigureAwait(false))
                {
                    // The process of a new tab can hang while the browser goes on. Nothing has happened in it, so another one takes its place.
                    opened.End("it never answered");
                    _ = LeaveAsync(opened.Id);
                    values.Last = await hub.Client.SendAsync(step.Method, parameters, session, cancellationToken: cancellationToken).ConfigureAwait(false);
                    continue;
                }
                break;
            }

            conversation?.Add(opened);
            // One size in every browser, so that a page is the same in each. Left alone, one without a window is as small as a tablet, and sites hide half of what they have.
            var size = BrowserActions.For(BrowserAction.SetViewport).Routes[0].Steps(Protocol).OfType<SendStep>().Single();
            await hub.Client.SendAsync(size.Method, StepTemplate.Fill(size.Params, new Dictionary<string, object?> { ["tab"] = opened.Id, ["width"] = PageWidth, ["height"] = PageHeight, ["scale"] = 1, ["mobile"] = false }), opened.Session, cancellationToken: cancellationToken).ConfigureAwait(false);
            Use(opened, values);
            values["frame"] = opened.Id;
        }
    }

    private const int PageWidth = 1280, PageHeight = 800;

    /// <summary>How often another tab is opened in place of one that never answered.</summary>
    private const int NewTabs = 2;

    private async Task LeaveAsync(string tab)
    {
        try { await hub.Client.SendAsync("Target.closeTarget", System.Text.Encoding.UTF8.GetBytes($"{{\"targetId\":{JsonSerializer.Serialize(tab)}}}")).ConfigureAwait(false); }
        catch (BrowserException) { /* it goes with the conversation */ }
    }

    /// <summary>The event that tells of a tab can come after the answer that names it.</summary>
    private async Task<BrowserTab> FindAsync(string id, CancellationToken cancellationToken)
    {
        for (var until = System.Environment.TickCount64 + (long)BrowserTiming.Wait.TotalMilliseconds; System.Environment.TickCount64 < until; await Task.Delay(5, cancellationToken).ConfigureAwait(false))
            if (hub.Tab(id) is { } found) return found;
        throw new BrowserException(Refusal.DeliveryUncertain, "The browser opened a tab and did not tell of it.");
    }

    public virtual bool Holds(StepCondition condition, StepValues values) => condition switch
    {
        StepCondition.Tab => values["type"] is "page",
        StepCondition.TabOrFrame => values["type"] is "page" or "iframe",
        StepCondition.HasAddress => values.ContainsKey("url"),
        _ => throw NotYet(condition),
    };

    public virtual IEnumerable<StepValues> Rounds(StepRepeat repeat, StepValues values) => repeat switch
    {
        StepRepeat.Events => Enum.GetValues<BrowserEvent>().Where(static k => BrowserEvents.Access(k) == AccessClass.Page)
            .SelectMany(k => BrowserEvents.Sources(k, Protocol)).Select(static e => e.Method).Distinct().Select(static e => new StepValues { ["event"] = e }),
        _ => throw NotYet(repeat),
    };

    public virtual Task RunAsync(PageFunction function, StepValues values, CancellationToken cancellationToken) => throw NotYet(function);

    public virtual Task RunAsync(HarnessWork work, StepValues values, CancellationToken cancellationToken)
    {
        switch (work)
        {
            case HarnessWork.AllowedUrl:
                if (values.TryGetValue("url", out var url)) CheckUrl((string)url!);
                return Task.CompletedTask;
            case HarnessWork.KnownTab:
                _ = (conversation ?? throw new InvalidOperationException("The step needs a conversation.")).Tab(Tab.Id);
                return Task.CompletedTask;
            default: throw NotYet(work);
        }
    }

    /// <summary>Refuses an address that is not one of the web, such as a file or a page of the browser's own.</summary>
    internal static void CheckUrl(string url)
    {
        if (url == "about:blank" || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "data" or "blob")) return;
        throw new BrowserException(Refusal.UrlNotAllowed, $"{Refusal.UrlNotAllowed.Explanation()} Give a whole address, such as https://example.com.");
    }

    private static NotSupportedException NotYet<T>(T what) where T : struct, Enum => new($"{typeof(T).Name} '{what}' is not built yet.");
}
