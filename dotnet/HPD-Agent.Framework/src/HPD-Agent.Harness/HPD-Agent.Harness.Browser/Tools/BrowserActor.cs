using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Who does a list of steps, and what may stop it.</summary>
internal sealed record ActOptions
{
    /// <summary>A person has written something: the list ends, so that they are heard.</summary>
    public Func<bool> PersonWaits { get; init; } = static () => false;

    /// <summary>What this answer is called, and whether an earlier one is still in the conversation, whole.</summary>
    public string? Answer { get; init; }
    public Func<string, bool>? Stands { get; init; }

    /// <summary>Asks before a page sends something because of a step. Null: nobody is asked.</summary>
    public Func<BrowserSending, CancellationToken, Task<SendingAnswer>>? Ask { get; init; }

    /// <summary>Gives the page to a person, and comes back when they are done; null when nobody is there who can see it.</summary>
    public Func<BrowserHandOverRequestEvent, CancellationToken, Task<BrowserHandOverResponseEvent>>? HandOver { get; init; }

    /// <summary>Keeps the login as it is now, and gives what there is to say of it.</summary>
    public Func<CancellationToken, Task<string?>>? Keep { get; init; }

    /// <summary>The secrets it was given; null when it has none.</summary>
    public BrowserSecrets? Secrets { get; init; }

    /// <summary>The agent's folders; null when it has none, or files are not allowed.</summary>
    public AgentFolders? Folders { get; init; }

    /// <summary>How many pictures the model is sent; null when it is to get none.</summary>
    public int? Pictures { get; init; }

    /// <summary>How long a collect step goes on, without the time in which a person is asked.</summary>
    public TimeSpan Collects { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>What raw commands may touch.</summary>
    public Func<AccessClass, bool> Allowed { get; init; } = static c => c is AccessClass.Page or AccessClass.Capture;
}

/// <summary>Does the steps of a <c>BrowserAct</c> call in order, each checked before and proven after. The list ends at the first that failed.</summary>
internal sealed partial class BrowserActor(BrowserConversation conversation, ActOptions options)
{
    private readonly List<Note> _notes = [];

    // A page that did not come back from a step is not asked again in the same call: that would take as long once more.
    private BrowserTab? _silent;

    /// <summary>What went wrong with a step, and what it came to.</summary>
    private sealed class StepFailed(StepAnswer answer) : Exception
    {
        public StepAnswer Answer => answer;
    }

    public async Task<BrowserActResult> RunAsync(IReadOnlyList<BrowserStep> steps, CancellationToken cancellationToken)
    {
        var result = await DoAllAsync(steps, cancellationToken).ConfigureAwait(false);
        if (conversation?.Blanks is not { Any: true } blanks) return result;
        // What is for programs alone is no part of the text.
        var clean = blanks.Of(result, BrowserJson.Default.BrowserActResult);
        return clean with { Taken = result.Taken, Steps = [.. clean.Steps.Zip(result.Steps, static (c, r) => c with { Collected = r.Collected, Told = r.Told })] };
    }

    private async Task<BrowserActResult> DoAllAsync(IReadOnlyList<BrowserStep> steps, CancellationToken cancellationToken)
    {
        if (steps.Count == 0) return new() { Ok = false, Steps = [], Error = new(Refusal.InvalidStep.Token(), "There are no steps.", "Give 1 to 64.") };
        var wrong = StepChecks.Of(steps);
        if (wrong.Count > 0) return new() { Ok = false, Steps = [.. steps.Select((s, i) => Answer(s, wrong.ContainsKey(i) ? Effects.Refused : Effects.NotRun) with { Error = wrong.GetValueOrDefault(i) })] };

        await conversation.Acting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var tab in conversation.Tabs) tab.Traffic.Mark();
            Closed();
            List<StepAnswer> answers = [];
            BrowserError? error = null;
            var ended = false;
            foreach (var step in steps)
            {
                if (ended) { answers.Add(Answer(step, Effects.NotRun)); continue; }
                if (options.PersonWaits())
                {
                    error = new(Refusal.UserMessage.Token(), "A person has written something. Read it before you go on.");
                    answers.Add(Answer(step, Effects.NotRun));
                    ended = true;
                    continue;
                }
                answers.Add(await OneAsync(step, cancellationToken).ConfigureAwait(false));
                await SavedAsync(cancellationToken).ConfigureAwait(false);
                ended = answers[^1].Error is not null;
            }

            if (options.Keep is { } keep)
                try { if (await keep(cancellationToken).ConfigureAwait(false) is { } kept) _notes.Add(new(NoteKinds.Warning, kept)); }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { _notes.Add(new(NoteKinds.Warning, $"The login could not be kept: {e.Message}")); }

            var ok = error is null && answers.All(static a => a.Error is null && a.Effect != Effects.NotRun);
            var (page, tabs) = await WhereAsync(cancellationToken).ConfigureAwait(false);
            Closed();
            foreach (var asking in conversation.Tabs)
                if (asking.Dialog is { IsCompletedSuccessfully: true, Result: var asks }) _notes.Add(new(NoteKinds.PageAsks, asks.Told(asking.Name)));
            if (conversation.Current is { } now) _notes.AddRange(now.Traffic.Telling(page?.Address));
            var (view, drawn) = await ViewAsync([.. answers.SelectMany(static a => a.Told ?? []).Select(static r => r.On?.Ref).OfType<string>()], cancellationToken).ConfigureAwait(false);
            var taken = await TakenAsync(view, drawn, cancellationToken).ConfigureAwait(false);
            var result = new BrowserActResult { Ok = ok, Steps = answers, Error = error, Page = page, Tabs = tabs, View = view, Picture = taken?.Result.Got, Taken = taken, Notes = _notes.Count > 0 ? _notes : null };
            await ToldAsync(result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { conversation.Acting.Release(); }
    }

    /// <summary>Says which tabs went by themselves since the agent was told of them.</summary>
    private void Closed()
    {
        foreach (var tab in conversation.Told.Where(static t => t.Closed).ToArray())
        {
            conversation.Told.Remove(tab);
            if (tab.Own) continue;
            _notes.Add(new(NoteKinds.TabClosed, $"{tab.Name} {(tab.Crashed ? "crashed" : "was closed by its page")}{(conversation.Current is { } now ? $", and the steps go on in {now.Name}" : "")}."));
        }
    }

    private static StepAnswer Answer(BrowserStep step, string effect) => new() { Step = BrowserToolHarness.NameOf(step), Effect = effect };

    private async Task<(PageState? Page, IReadOnlyList<PageState>? Tabs)> WhereAsync(CancellationToken cancellationToken)
    {
        var current = conversation.Current;
        if (current is not null && current != _silent)
            try { await Actor(current).WhereAsync(cancellationToken).ConfigureAwait(false); }
            catch (BrowserException) { /* a dialog holds it, or it is on its way: where it was last */ }
        return (current is null ? null : current.Seen ?? new PageState(current.Name, "", ""), conversation.Others(current));
    }

    /// <summary>What the tab shows, as far as it is new to the agent. After a refusal too, so that nobody has to look.</summary>
    private async Task<(string? Text, int Drawn)> ViewAsync(HashSet<string> told, CancellationToken cancellationToken)
    {
        if (conversation.Current is not { } tab || tab == _silent || tab.Dialog.IsCompletedSuccessfully) return (null, 0);
        try
        {
            var (view, text) = await new PageShower(Actor(tab), tab).ShowAsync(answer: options.Answer, stands: options.Stands, told: told, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (view.Behind) _notes.Add(new(NoteKinds.Warning, "A dialog of the page is open, and only that is shown. The page behind it cannot be used until it is closed."));
            if (options.Secrets is { } secrets && text.Contains("(secret, empty)", StringComparison.Ordinal) && secrets.At(tab.Seen?.Address) is var fit && fit.Any() && tab.Offered != tab.Moves.Documents)
            {
                tab.Offered = tab.Moves.Documents;
                _notes.Add(new(NoteKinds.Secret, $"For this site you were given {string.Join(" and ", fit.Select(static s => $"\"{s}\""))}: fill it in with \"secret\" in place of \"value\"."));
            }
            return (text, view.Drawn);
        }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost)
        {
            _notes.Add(new(NoteKinds.Warning, $"The page could not be read: {e.Message}"));
            return (null, 0);
        }
    }

    private const int MostlyDrawn = 30;

    /// <summary>A picture comes along when text does not say enough: much of what is in sight is drawn, or a step pointed into one.</summary>
    private async Task<Capturing?> TakenAsync(string? view, int drawn, CancellationToken cancellationToken)
    {
        if (view is null || !_pointed && drawn < MostlyDrawn || conversation.Current is not { } tab || tab == _silent || tab.Dialog.IsCompletedSuccessfully) return null;
        if (options.Pictures is { } keep)
            try { return await BrowserCapturer.TakeAsync(conversation, Actor(tab), null, false, false, keep, cancellationToken).ConfigureAwait(false) is { Image: not null } taken ? taken : null; }
            catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { _notes.Add(new(NoteKinds.Warning, $"No picture could be taken: {e.Message}")); }
        if (drawn >= MostlyDrawn) _notes.Add(new(NoteKinds.Warning, $"{drawn}% of what is in sight is a drawing, which has no text."));
        return null;
    }

    /// <summary>Each tab is told which of its things are in the answer.</summary>
    private async Task ToldAsync(BrowserActResult result, CancellationToken cancellationToken)
    {
        var said = JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult);
        conversation.Told.UnionWith(conversation.Tabs);
        foreach (var tab in conversation.Tabs.Where(t => t != _silent && !t.Dialog.IsCompletedSuccessfully))
            await Actor(tab).ToldAsync(said, cancellationToken).ConfigureAwait(false);
    }

    private PageActor Actor(BrowserTab tab) => new(conversation.Hub, conversation, tab) { Hold = _hold };

    // What the step that runs is for, as a person is told it, and what stops what comes of it until they have answered.
    private On? _on;
    private SendingHold? _hold;

    // ------------------------------------------------------------------ one step

    private async Task<StepAnswer> OneAsync(BrowserStep step, CancellationToken cancellationToken)
    {
        if (options.Ask is not { } ask || step is not (ClickStep or FillStep or TypeStep or DragStep or AnswerDialogStep or ScriptStep or RawStep or CollectStep)) return await DoAsync(step, cancellationToken).ConfigureAwait(false);
        var name = BrowserToolHarness.NameOf(step);
        _on = step switch { ClickStep s => s.On, TypeStep s => s.On, DragStep s => s.On, CollectStep s => s.More ?? s.On, _ => null };
        try
        {
            var tab = conversation.TabNamed(TabOf(step));
            _hold = await conversation.Sending.HoldAsync(tab, (sending, token) => ask(conversation.Blanks.Of(BrowserSending.Of(sending, name, _on), BrowserJson.Default.BrowserSending), token), cancellationToken).ConfigureAwait(false);
        }
        catch (BrowserException e) { return Answer(step, Effects.Refused) with { Error = e.Error }; }
        var hold = _hold;
        StepAnswer answer;
        try
        {
            answer = await DoAsync(step, cancellationToken).ConfigureAwait(false);
            await hold.SettledAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _hold = null;
            await hold.DisposeAsync().ConfigureAwait(false);
        }

        // What was not sent counts for more than what else came of it.
        foreach (var (sending, end, words, error) in hold.Asked)
            if (end is not (SendingEnd.Sent or SendingEnd.Open))
            {
                var what = BrowserSending.Of(sending, name, null).Short;
                return answer with
                {
                    Effect = Effects.Partial,
                    Error = end switch
                    {
                        SendingEnd.Refused => new(Refusal.PolicyDenied.Token(), $"{what} was not sent: {(string.IsNullOrWhiteSpace(words) ? "the answer was no" : words)}", "Do not try to send it another way."),
                        SendingEnd.GaveUp => new(Refusal.NoChange.Token(), $"{what} was allowed, but the page had given up by then, so it was not sent.", "Do the step again. It goes through without another question."),
                        _ => new(Refusal.PolicyDenied.Token(), $"{what} was not sent: there was no answer{(error is null ? "" : $" ({error.Message})")}.", "Say that it waits for a person."),
                    },
                };
            }
        return answer;
    }

    private async Task<StepAnswer> DoAsync(BrowserStep step, CancellationToken cancellationToken)
    {
        PageActor? actor = null;
        try
        {
            if (step is NavigateStep { } open && (open.Tab == StepChecks.NewTab || open.Tab is null && conversation.Tabs.Count == 0))
            {
                if (open.To is null) throw new BrowserException(Refusal.InvalidStep, "No page is open, so there is none to change the size of.") { Hint = "Give to as well." };
                conversation.Current = await conversation.OpenTabAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else conversation.Current = conversation.TabNamed(step.Tab == StepChecks.NewTab ? null : TabOf(step));

            var tab = conversation.Current!;
            actor = Actor(tab);
            // While a page asks, it stands still, whichever tab it is in: the browser shows one window.
            if (step is not AnswerDialogStep)
                foreach (var asking in conversation.Tabs.Where(static t => t.Dialog.IsCompletedSuccessfully))
                    if (!await AlertAsync(asking, cancellationToken).ConfigureAwait(false)) throw asking.Dialog.Result.Refused(asking.Name);

            var answer = step switch
            {
                NavigateStep s => await NavigateAsync(actor, s, cancellationToken).ConfigureAwait(false),
                ClickStep s => await ClickAsync(actor, s, cancellationToken).ConfigureAwait(false),
                FillStep s => await FillAsync(actor, s, cancellationToken).ConfigureAwait(false),
                TypeStep s => await TypeAsync(actor, s, cancellationToken).ConfigureAwait(false),
                CollectStep s => await CollectAsync(actor, s, cancellationToken).ConfigureAwait(false),
                CloseTabStep => await CloseAsync(actor, cancellationToken).ConfigureAwait(false),
                AnswerDialogStep s => await DialogAsync(tab, s, cancellationToken).ConfigureAwait(false),
                HoverStep s => await HoverAsync(actor, s, cancellationToken).ConfigureAwait(false),
                DragStep s => await DragAsync(actor, s, cancellationToken).ConfigureAwait(false),
                ScrollStep s => await ScrollAsync(actor, s, cancellationToken).ConfigureAwait(false),
                WaitStep s => await WaitAsync(actor, s, cancellationToken).ConfigureAwait(false),
                HandOverStep s => await HandOverAsync(actor, s, cancellationToken).ConfigureAwait(false),
                ScriptStep s => await ScriptAsync(actor, s, cancellationToken).ConfigureAwait(false),
                RawStep s => await SendAsync(actor, s, cancellationToken).ConfigureAwait(false),
                _ => throw new BrowserException(Refusal.ActionUnsupported, "This is not built yet."),
            };
            return answer with { Step = BrowserToolHarness.NameOf(step) };
        }
        catch (StepFailed e) { return e.Answer with { Step = BrowserToolHarness.NameOf(step) }; }
        catch (BrowserException e)
        {
            // What was sent may have been done, whatever went wrong then.
            if (e.Refusal == Refusal.DeliveryUncertain) _silent = actor?.Tab;
            return Answer(step, actor?.Sent == true ? Effects.Unverifiable : Effects.Refused) with { Error = e.Error };
        }
        finally
        {
            // Whatever became of the step: from here on, what the page does is its own.
            if (actor?.Mark is { } mark && actor.Tab != _silent)
                try { await actor.DoneAsync(mark, cancellationToken).ConfigureAwait(false); }
                catch (BrowserException) { /* the next step finds the browser gone, and says so */ }
        }
    }

    /// <summary>An alert has one answer, so it is given, and told. Whether it was one.</summary>
    private async Task<bool> AlertAsync(BrowserTab tab, CancellationToken cancellationToken)
    {
        if (tab.Dialog is not { IsCompletedSuccessfully: true, Result: { Type: "alert" } alert }) return false;
        await Actor(tab).AnswerAsync(true, null, cancellationToken).ConfigureAwait(false);
        _notes.Add(new(NoteKinds.DialogAnswered, $"The page said: \"{alert.Message}\""));
        return true;
    }

    /// <summary>Waits for what a step set off, and says what came of it. A tab that the page opened is gone to.</summary>
    private async Task<PageOutcome> ComesAsync(PageActor actor, PageMark mark, PageFind? thing, CancellationToken cancellationToken, TimeSpan? answers = null, bool look = true)
    {
        await actor.SettleAsync(mark, cancellationToken, answers).ConfigureAwait(false);
        var (tab, spoke) = (actor.Tab, false);
        for (var i = 0; i < 10 && await AlertAsync(tab, cancellationToken).ConfigureAwait(false); i++, spoke = true) await actor.SettleAsync(mark, cancellationToken).ConfigureAwait(false);
        var came = await actor.OutcomeAsync(mark, thing, cancellationToken).ConfigureAwait(false);
        // Before it is said that nothing came of it, a page that takes its time has some more.
        for (var i = 0; i < 3 && look && came.Nothing; i++)
        {
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            await actor.SettleAsync(mark, cancellationToken, answers).ConfigureAwait(false);
            came = await actor.OutcomeAsync(mark, thing, cancellationToken).ConfigureAwait(false);
        }
        await actor.DoneAsync(mark, cancellationToken).ConfigureAwait(false);
        // What it said, and that it went, came of the step as well.
        came = came with { Spoke = spoke || tab.Closed };
        if (came.Passed is { } passed && !conversation.Told.Contains(passed)) _notes.Add(new(NoteKinds.TabClosed, $"The page opened {passed.Name}, which was closed by its page again."));
        if (came.Opened is { } opened)
        {
            // One that nobody says he opened may be the browser's own, which is known when it shows something.
            for (var i = 0; i < 50 && opened.OpenedBy is null && opened is { Closed: false, Moves.Documents: 0 }; i++) await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            if (opened.Own) { conversation.Current = tab; return came with { Opened = null }; }
            conversation.Current = opened;
            _notes.Add(new(NoteKinds.TabOpened, $"The page opened {opened.Name}, and the steps go on there."));
            // From here on the agent knows of it, and is told when it goes, even in the same call.
            conversation.Told.Add(opened);
            try
            {
                await opened.UseAsync(cancellationToken).ConfigureAwait(false);
                // Begun before we look, so what it loads is not counted from here.
                await Actor(opened).SettleAsync(new([new(opened.Id)], opened.Moves.Started, Math.Max(0, opened.Moves.Documents - 1), opened.Moves.Places, opened.Moves.Ended, 0, new HashSet<string>(), System.Environment.TickCount64), cancellationToken).ConfigureAwait(false);
            }
            catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { /* its next step says so */ }
        }
        return came;
    }

    private static JsonElement Json(JsonObject o) => JsonSerializer.SerializeToElement(o, BrowserJson.Default.JsonObject);
    private static JsonElement Json(string s) => JsonSerializer.SerializeToElement(s, BrowserJson.Default.String);

    // ------------------------------------------------------------------ navigate

    private async Task<StepAnswer> NavigateAsync(PageActor actor, NavigateStep step, CancellationToken cancellationToken)
    {
        if (step.Size is { } size) await actor.ResizeAsync(size, cancellationToken).ConfigureAwait(false);
        if (step.To is not { } to)
        {
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            return new() { Effect = Effects.Confirmed };
        }

        var tab = conversation.Current!;
        var (before, mark) = (tab.Seen?.Address, await actor.MarkAsync(null, cancellationToken).ConfigureAwait(false));
        try
        {
            if (to is "back" or "forward" or "reload") await actor.GoAsync(to, cancellationToken).ConfigureAwait(false);
            else await actor.NavigateAsync(to, cancellationToken).ConfigureAwait(false);
        }
        catch (BrowserException e) when (e.Refusal is Refusal.NavigationFailed) { throw new StepFailed(new() { Effect = Effects.SuspectedNoop, Error = e.Error }); }
        catch (BrowserException e) when (e.Refusal is Refusal.NoHistoryEntry) { throw new StepFailed(new() { Effect = Effects.Refused, Error = e.Error }); }

        // Firefox says nothing of a page that it had kept, so it is asked where it is.
        for (var until = System.Environment.TickCount64 + 3000; to is "back" or "forward" && tab.Moves is var m && m.Documents == mark.Documents && m.Places == mark.Moves && System.Environment.TickCount64 < until;)
        {
            try { await actor.WhereAsync(cancellationToken).ConfigureAwait(false); } catch (BrowserException e) when (e.Refusal is not (Refusal.BrowserLost or Refusal.DialogOpen)) { }
            if (tab.Seen?.Address != before) break;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        await actor.SettleAsync(mark, cancellationToken).ConfigureAwait(false);
        await AlertAsync(tab, cancellationToken).ConfigureAwait(false);
        var view = await actor.ReadAsync(200, cancellationToken).ConfigureAwait(false);
        if (actor.NotOpened is { } why) throw new StepFailed(new() { Effect = Effects.SuspectedNoop, Error = (to is "back" or "forward" or "reload" ? new BrowserException(Refusal.NavigationFailed, "The page did not open.") : PageActor.Failed(to, why.Length > 0 ? why : "the browser shows an error")).Error });
        var went = tab.Moves.Documents != mark.Documents || tab.Moves.Places != mark.Moves || tab.Seen?.Address != before;
        if (!went && conversation.Downloads.Begun > mark.Loads) return new() { Effect = Effects.Confirmed };
        if (!went) throw new StepFailed(new() { Effect = Effects.Unverifiable, Error = new(Refusal.WaitTimeout.Token(), $"The page did not open within {BrowserTiming.Load.TotalSeconds:0} seconds.", "It may still come: look at the page.") });
        if (view.Loading) _notes.Add(new(NoteKinds.StillLoading, "The page can be read and is still loading."));
        return new() { Effect = Effects.Confirmed, Got = view.Status >= 400 ? Json(new JsonObject { ["status"] = view.Status }) : null };
    }

    private async Task<StepAnswer> CloseAsync(PageActor actor, CancellationToken cancellationToken)
    {
        var tab = conversation.Current!;
        await actor.CloseAsync(cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 100 && !tab.Closed && !tab.Dialog.IsCompletedSuccessfully; i++) await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        if (tab.Closed) conversation.Told.Remove(tab);
        else if (tab.Dialog.IsCompletedSuccessfully) return new() { Effect = Effects.Unverifiable };
        conversation.Current = conversation.Tabs.FirstOrDefault(t => t.Id == tab.OpenedBy) ?? conversation.Tabs.OrderBy(static t => t.Number).LastOrDefault();
        return new() { Effect = tab.Closed ? Effects.Confirmed : Effects.Unverifiable };
    }

    private async Task<StepAnswer> DialogAsync(BrowserTab current, AnswerDialogStep step, CancellationToken cancellationToken)
    {
        var tab = step.Tab is null ? conversation.Tabs.FirstOrDefault(static t => t.Dialog.IsCompletedSuccessfully) ?? current : current;
        conversation.Current = tab;
        var (actor, asked) = (Actor(tab), tab.Dialog);
        var mark = new PageMark([new(tab.Id)], tab.Moves.Started, tab.Moves.Documents, tab.Moves.Places, tab.Moves.Ended, tab.Traffic.Sequence, new HashSet<string>(conversation.TabsEver.Select(static t => t.Id)), System.Environment.TickCount64) { Loads = conversation.Downloads.Begun };
        await actor.AnswerAsync(step.Accept, step.Text, cancellationToken).ConfigureAwait(false);
        // It is answered, whatever the page does next. What it asks then is told beside it.
        try { await ComesAsync(actor, mark, null, cancellationToken, look: false).ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { }
        return new() { Effect = Effects.Confirmed, Got = Json(asked.Result.Message) };
    }

    // ------------------------------------------------------------------ click

    private static KeyModifiers Held(IReadOnlyList<string>? names, bool mac) => (names ?? []).Aggregate(KeyModifiers.None, (all, name) => all | (name.ToLowerInvariant() is var n && n == KeyChord.Primary
        ? mac ? KeyModifiers.Meta : KeyModifiers.Ctrl : BrowserKeys.Modifiers.First(m => m.Name == n).Modifier));

    private async Task<StepAnswer> ClickAsync(PageActor actor, ClickStep step, CancellationToken cancellationToken)
    {
        if (step.On.Capture is not null)
        {
            var (at, _) = await PointAsync(actor, step.On, cancellationToken).ConfigureAwait(false);
            var what = at.Thing!;
            return await PressAsync(actor, new(what.Ref, what.Role, what.Name, null, null, null, 1, null, true, at.Place, []), step.Button ?? "left", step.Count, await HeldAsync(actor, step.Modifiers, cancellationToken).ConfigureAwait(false), false, cancellationToken,
                () => AimAsync(actor, step.On, cancellationToken)).ConfigureAwait(false);
        }
        var thing = await actor.ResolveAsync(step.On, "press", cancellationToken).ConfigureAwait(false);
        return await PressAsync(actor, thing, step.Button ?? "left", step.Count, Held(step.Modifiers, step.Modifiers?.Any(static m => m.Equals(KeyChord.Primary, StringComparison.OrdinalIgnoreCase)) == true
            && await actor.OnMacAsync(cancellationToken).ConfigureAwait(false)), step.On.Ref is not null, cancellationToken).ConfigureAwait(false);
    }

    private static readonly string[] Shows = ["checked", "expanded", "collapsed", "pressed", "selected"];

    private async Task<StepAnswer> PressAsync(PageActor actor, PageFind thing, string button, int count, KeyModifiers held, bool strict, CancellationToken cancellationToken, Func<Task<(PagePoint At, PageMark Mark)>>? aim = null)
    {
        if (await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false) is { Kind: "file" } file) throw new BrowserException(Refusal.ActionUnsupported, $"{file.Said} opens a window of the system, which nobody can use here.") { Hint = "Give it files with fill." };
        var (at, mark) = aim is not null ? await aim().ConfigureAwait(false) : await actor.AimAsync(thing, strict, () => actor.MarkAsync(thing.Place, cancellationToken), cancellationToken).ConfigureAwait(false);
        var before = at.Thing!;
        _on = before.On;
        await actor.ClickAsync(at, button, count, held, cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, thing, cancellationToken, look: before.Kind != "text").ConfigureAwait(false);
        var answer = new StepAnswer { On = before.On, Effect = Effects.Confirmed };

        // Its own state says most: a box that was ticked, a menu that opened.
        if (!came.Document && came.Dialog is null && Shows.Any(before.Is) | before.Kind == "check" && await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false) is { } now)
        {
            var got = new JsonObject();
            foreach (var state in Shows.Where(s => now.Is(s) != before.Is(s) && s != "collapsed")) got[state] = now.Is(state);
            if (got.Count > 0) return answer with { Got = Json(got) };
            if (before.Kind == "check" && !(before.Radio && before.Is("checked")) && !came.Seen) return answer with { Effect = Effects.SuspectedNoop, Got = Json(new JsonObject { ["checked"] = now.Is("checked") }) };
        }
        if (came.Seen || came.Focus && before.Kind is "text") return answer;
        // A drawing changes without a word of it. The picture that comes along shows it.
        return answer with { Effect = came.Looks > 0 || came.Requests > 0 || aim is not null ? Effects.Unverifiable : Effects.SuspectedNoop };
    }

    private static async Task<PageThing?> HeldAsync(PageActor actor, PageFind thing, CancellationToken cancellationToken)
    {
        try { return (await actor.HeldAsync(thing, null, cancellationToken).ConfigureAwait(false))?.What; }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { return null; }
    }

    // ------------------------------------------------------------------ fill

    private async Task<StepAnswer> FillAsync(PageActor actor, FillStep step, CancellationToken cancellationToken)
    {
        List<(FormField Field, PageFind? Thing, StepAnswer Answer)> done = [];
        foreach (var field in step.Fields)
        {
            if (done.Any(static d => d.Answer.Error is not null)) { done.Add((field, null, new() { On = field.On, Effect = Effects.NotRun })); continue; }
            actor.Sent = false;
            PageFind? thing = null;
            StepAnswer answer;
            try
            {
                thing = await actor.ResolveAsync(step.In is null || field.On.In is not null || field.On.Ref is not null ? field.On : field.On with { In = step.In }, field is CheckedField ? "tick" : field is FilesField ? "file" : "write", cancellationToken).ConfigureAwait(false);
                _on = thing.On;
                conversation.Sending.FilledIn(thing.Place.Frame ?? actor.Tab.Id);
                answer = await FieldAsync(actor, thing, field, cancellationToken).ConfigureAwait(false);
            }
            catch (StepFailed e) { answer = e.Answer; }
            catch (BrowserException e) { answer = new() { On = thing?.On ?? field.On, Effect = actor.Sent ? Effects.Unverifiable : Effects.Refused, Error = e.Error }; }
            done.Add((field, thing, answer));
        }

        // One can change another, so all are looked at once more.
        if (done.Count > 1)
            for (var i = 0; i < done.Count; i++)
                if (done[i] is { Answer: { Effect: Effects.Confirmed, Error: null } answer, Thing: { } thing, Field: var field } && await AgainAsync(actor, thing, field, cancellationToken).ConfigureAwait(false) is { } other && answer.Got?.GetRawText() != other.GetRawText())
                    done[i] = done[i] with { Answer = field is ValueField && other.ValueKind == JsonValueKind.String && other.GetString() is { Length: > 0 } && thing.Role is "textbox" or "searchbox" or "spinbutton"
                        ? answer with { Got = other }           // written its own way, or completed
                        : answer with { Effect = Effects.Partial, Got = other, Error = new(Refusal.NoChange.Token(), $"{thing.Ref} was filled in, and another field of this step changed it again.", "See what it holds now, and fill it in last.") } };

        var answers = done.Select(static d => d.Answer).ToArray();
        var failed = answers.FirstOrDefault(static a => a.Error is not null);
        var effect = answers.Length == 1 ? answers[0].Effect : failed is null ? answers.All(static a => a.Effect == Effects.Confirmed) ? Effects.Confirmed : answers.First(static a => a.Effect != Effects.Confirmed).Effect
            : answers.All(static a => a.Effect is Effects.Refused or Effects.NotRun) ? Effects.Refused : Effects.Partial;
        return new()
        {
            Effect = effect,
            On = answers.Length == 1 ? answers[0].On : null,
            Got = answers.Any(static a => a.Got is not null || a.Error is not null || a.Effect != Effects.Confirmed) ? JsonSerializer.SerializeToElement((IReadOnlyList<StepAnswer>)answers, BrowserJson.Default.IReadOnlyListStepAnswer) : null,
            Error = failed?.Error,
        };
    }

    /// <summary>What a field holds now, if that is not what it was given.</summary>
    private static async Task<JsonElement?> AgainAsync(PageActor actor, PageFind thing, FormField field, CancellationToken cancellationToken)
    {
        try
        {
            if (await actor.HeldAsync(thing, (field as ValueField)?.Value, cancellationToken).ConfigureAwait(false) is not { What: { Secret: false } now } held) return null;
            return field switch
            {
                CheckedField { Checked: var wanted } when now.Kind == "check" && now.Is("checked") != wanted => Json(new JsonObject { ["checked"] = now.Is("checked") }),
                ValueField when held.Same == false && now.Kind is "text" or "direct" or "select" => Json(now.Value ?? ""),
                _ => null,
            };
        }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { return null; }
    }

    private async Task<StepAnswer> FieldAsync(PageActor actor, PageFind thing, FormField field, CancellationToken cancellationToken)
    {
        if (field is FilesField files) return await GiveAsync(actor, thing, files, cancellationToken).ConfigureAwait(false);
        if (field.On.Ref is not null) await actor.SameAsync(thing, cancellationToken).ConfigureAwait(false);
        var (now, _, _) = await actor.HeldAsync(thing, null, cancellationToken).ConfigureAwait(false) ?? throw new BrowserException(Refusal.StaleElement, $"{thing.Ref} is not on the page any more.");
        switch (field)
        {
            case CheckedField { Checked: var wanted }:
                if (now.Kind != "check") throw Cannot(now, "ticked", "Give value, or press it with click.");
                // So already: nothing is sent, and a disabled one is no obstacle.
                if (now.Is("checked") == wanted && !now.Is("indeterminate")) return new() { On = now.On, Effect = Effects.Confirmed };
                if (now.Radio && !wanted) throw Cannot(now, "cleared by itself", "Choose another one of its group.");
                var pressed = await PressAsync(actor, thing, "left", 1, KeyModifiers.None, field.On.Ref is not null, cancellationToken).ConfigureAwait(false);
                // The page may have put a new one in its place.
                var after = await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false);
                if (after is null)
                    try { after = await HeldAsync(actor, await actor.WhichAsync(new() { Role = now.Role, Name = now.Name }, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false); }
                    catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { }
                if (after is null) return pressed with { Effect = Effects.Unverifiable, Got = null };
                return after.Is("checked") == wanted ? new() { On = after.On, Effect = Effects.Confirmed }
                    : throw new StepFailed(new() { On = now.On, Effect = Effects.SuspectedNoop, Error = new(Refusal.NoChange.Token(), $"{now.Said} was pressed and is {(after.Is("checked") ? "still ticked" : "not ticked")}.") });

            case ChosenField { Values: var many }:
                if (now.Kind == "select") return await ChooseAsync(actor, thing, now, many, field.On.Ref is not null, cancellationToken).ConfigureAwait(false);
                if (now.Kind != "list") throw Cannot(now, "given several values", "Give value.");
                List<StepAnswer> each = [];
                foreach (var one in many) each.Add(await OwnListAsync(actor, thing, now, one, field.On.Ref is not null, cancellationToken).ConfigureAwait(false));
                return each.FirstOrDefault(static a => a.Effect != Effects.Confirmed) ?? each[^1] with { Got = null };

            case ValueField { Value: var text }:
                return now.Kind switch
                {
                    "select" => await ChooseAsync(actor, thing, now, [text], field.On.Ref is not null, cancellationToken).ConfigureAwait(false),
                    "direct" => await DirectAsync(actor, thing, text, field.On.Ref is not null, cancellationToken).ConfigureAwait(false),
                    "list" => await OwnListAsync(actor, thing, now, text, field.On.Ref is not null, cancellationToken).ConfigureAwait(false),
                    "check" => throw Cannot(now, "given a text", "Give \"checked\": true or false."),
                    "file" => throw Cannot(now, "given a text", "Give files."),
                    _ => await WriteAsync(actor, thing, text, field.On.Ref is not null, cancellationToken).ConfigureAwait(false),
                };
            case SecretField { Secret: var name }: return await SecretAsync(actor, thing, now, name, field.On.Ref is not null, cancellationToken).ConfigureAwait(false);
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    /// <summary>A field that was filled in seldom waits for a server; suggestions do, and are looked for.</summary>
    private static readonly TimeSpan Field = TimeSpan.FromMilliseconds(400);

    private static BrowserException Cannot(PageThing thing, string what, string hint) => new(Refusal.ActionUnsupported, $"{thing.Said} cannot be {what}.") { Hint = hint };

    private async Task<StepAnswer> DirectAsync(PageActor actor, PageFind thing, string value, bool strict, CancellationToken cancellationToken)
    {
        await actor.ReadyAsync(thing, false, strict, cancellationToken).ConfigureAwait(false);
        var before = await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(thing.Place, cancellationToken).ConfigureAwait(false);
        var said = await actor.FieldAsync(thing, "set", new() { ["value"] = value }, cancellationToken).ConfigureAwait(false);
        if (PageActor.Text(said, "no") is not null)
        {
            actor.Sent = false;
            throw new BrowserException(Refusal.TextDropped, $"{thing.Ref} does not take \"{value}\".") { Hint = PageActor.Text(said, "range") is { } range ? $"It takes what is from {range}, written as {PageActor.Text(said, "form")}." : $"Write it as {PageActor.Text(said, "form")}." };
        }
        await ComesAsync(actor, mark, thing, cancellationToken, Field, false).ConfigureAwait(false);
        return Stayed(before, PageActor.ThingOf(said)!, await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false), value, before?.Value == value);
    }

    /// <summary>What a field holds when the page has had its say: some take a choice back.</summary>
    private static StepAnswer Stayed(PageThing? before, PageThing set, PageThing? now, string wanted, bool already)
    {
        var answer = new StepAnswer { On = set.On, Effect = Effects.Confirmed, Got = (now ?? set).Value is { } holds && holds != wanted ? Json(holds) : null };
        if (now is null || already || now.Value != before?.Value) return answer;
        throw new StepFailed(answer with { Effect = Effects.SuspectedNoop, Error = new(Refusal.NoChange.Token(), $"{now.Said} was given \"{wanted}\", and the page put \"{now.Value}\" back.") });
    }

    private async Task<StepAnswer> ChooseAsync(PageActor actor, PageFind thing, PageThing now, IReadOnlyList<string> values, bool strict, CancellationToken cancellationToken)
    {
        await actor.ReadyAsync(thing, false, strict, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(thing.Place, cancellationToken).ConfigureAwait(false);
        var said = await actor.FieldAsync(thing, "choose", new() { ["values"] = new JsonArray([.. values.Select(static v => (JsonNode)v)]) }, cancellationToken).ConfigureAwait(false);
        if (PageActor.Text(said, "no") is { } no)
        {
            actor.Sent = false;
            var options = string.Join(", ", said.GetProperty("options").EnumerateArray().Select(static o => $"\"{o.GetString()}\""));
            var (count, wanted) = (said.GetProperty("count").GetInt32(), PageActor.Text(said, "wanted"));
            throw no switch
            {
                "single" => Cannot(now, "given several values", "It takes one."),
                "several" => new BrowserException(Refusal.AmbiguousTarget, $"Several choices of {now.Said} fit: {options}.") { Hint = "Give all the words of one." },
                "off" => new BrowserException(Refusal.ElementDisabled, $"\"{wanted}\" of {now.Said} cannot be chosen now."),
                _ => new BrowserException(Refusal.OptionNotFound, $"{now.Said} has no \"{wanted}\". It has {options}{(count > 30 ? $" and {count - 30} more" : "")}."),
            };
        }
        await ComesAsync(actor, mark, thing, cancellationToken, Field, false).ConfigureAwait(false);
        var set = PageActor.ThingOf(said)!;
        var held = await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false);
        return Stayed(now, set, held, values.Count == 1 ? values[0] : set.Value ?? "", said.TryGetProperty("already", out _));
    }

    /// <summary>A list of the page's own: it is opened with a press when it is closed, and the choice is pressed.</summary>
    private async Task<StepAnswer> OwnListAsync(PageActor actor, PageFind thing, PageThing now, string wanted, bool strict, CancellationToken cancellationToken)
    {
        // Any other list that is open belongs to something else. What opened in the step before may be its own.
        if (!now.Is("expanded")) await actor.FieldAsync(thing, "lists", [], cancellationToken).ConfigureAwait(false);
        async Task<JsonElement> ListAsync() => await actor.FieldAsync(thing, "listed", new() { ["wanted"] = wanted }, cancellationToken).ConfigureAwait(false);
        var list = await ListAsync().ConfigureAwait(false);
        if (!list.GetProperty("open").GetBoolean())
        {
            await PressAsync(actor, thing, "left", 1, KeyModifiers.None, strict, cancellationToken).ConfigureAwait(false);
            for (var until = System.Environment.TickCount64 + 2000; ; await Task.Delay(50, cancellationToken).ConfigureAwait(false))
            {
                list = await ListAsync().ConfigureAwait(false);
                if (list.TryGetProperty("one", out _) || System.Environment.TickCount64 > until) break;
            }
        }
        if (!list.TryGetProperty("one", out var one))
            throw new BrowserException(list.GetProperty("several").GetBoolean() ? Refusal.AmbiguousTarget : Refusal.OptionNotFound, !list.GetProperty("open").GetBoolean() ? $"{now.Said} opened no list."
                : $"{(list.GetProperty("several").GetBoolean() ? $"Several choices fit \"{wanted}\"" : $"There is no \"{wanted}\"")} in the list of {now.Said}. It has {string.Join(", ", list.GetProperty("options").EnumerateArray().Select(static o => $"\"{o.GetString()}\""))}.")
            { Things = PageActor.ThingsOf(list) };
        if (one.GetProperty("off").GetBoolean()) throw new BrowserException(Refusal.ElementDisabled, $"\"{wanted}\" cannot be chosen now.");
        // Of several, a press on one that is chosen would take it away.
        if (one.GetProperty("chosen").GetBoolean() && list.GetProperty("multi").GetBoolean()) return new() { On = now.On, Effect = Effects.Confirmed };
        var choice = await actor.WhichAsync(new() { Ref = PageActor.Text(one, "ref") }, cancellationToken).ConfigureAwait(false);
        var pressed = await PressAsync(actor, choice, "left", 1, KeyModifiers.None, false, cancellationToken).ConfigureAwait(false);
        return new() { On = now.On, Effect = pressed.Effect, Got = PageActor.Text(one, "name") is { } name && name != wanted ? Json(name) : null };
    }

    private async Task<StepAnswer> WriteAsync(PageActor actor, PageFind thing, string text, bool strict, CancellationToken cancellationToken, Action<string?>? checks = null)
    {
        await actor.ReadyAsync(thing, false, strict, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(thing.Place, cancellationToken).ConfigureAwait(false);
        var (field, before) = await CursorAsync(actor, thing, true, cancellationToken).ConfigureAwait(false);
        if (before.Line && text.AsSpan().ContainsAny('\n', '\r')) throw new BrowserException(Refusal.TextDropped, $"{before.Said} takes one line, and the text has several.") { Hint = "A line break there would send the form." };
        var (strayed, last) = text.Length > 0 || before.Value is not "" || before.Secret ? await actor.WriteAsync(field.Place, field.Ref, text, cancellationToken, checks).ConfigureAwait(false) : (null, null);
        var broken = actor.Interrupted;
        await ComesAsync(actor, mark, field, cancellationToken, Field, false).ConfigureAwait(false);
        await WholeAsync(actor, field, before, strayed, broken, cancellationToken).ConfigureAwait(false);
        if (last is not null && last != field.Ref) return new() { On = before.On, Effect = Effects.Confirmed };      // a code in several small fields
        return await WrittenAsync(actor, field, before, text, text, true, cancellationToken).ConfigureAwait(false);
    }

    /// <exception cref="StepFailed">Not all of the text was written.</exception>
    private static async Task WholeAsync(PageActor actor, PageFind field, PageThing before, PageThing? strayed, bool broken, CancellationToken cancellationToken)
    {
        if (strayed is null && !broken) return;
        var now = await HeldAsync(actor, field, cancellationToken).ConfigureAwait(false);
        throw new StepFailed(new()
        {
            On = before.On, Effect = Effects.Partial, Got = now is { Secret: false } ? Json(now.Value ?? "") : null,
            Error = new((strayed is null ? Refusal.DialogOpen : Refusal.FocusUnproven).Token(), strayed is null ? "The page opened a dialog while it was typed, and the rest was not."
                : $"The page gave the keyboard to {strayed.Said} while it was typed. The rest was stopped there and went nowhere.", "See what the field holds now."),
        });
    }

    /// <summary>
    /// Gives a field the keyboard, and says which one got it: many open another one when they are used ("Where to?"), and the text goes there.
    /// </summary>
    private async Task<(PageFind Field, PageThing Before)> CursorAsync(PageActor actor, PageFind thing, bool all, CancellationToken cancellationToken)
    {
        var got = await actor.FocusAsync(thing, all, true, cancellationToken).ConfigureAwait(false);
        if (!got.Takes && (await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false))?.Kind is "readonly" or "list")
        {
            // It takes no text itself. Used as a person does, it may open what does.
            await PressAsync(actor, thing, "left", 1, KeyModifiers.None, false, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < 10; i++)
            {
                if (await actor.KeyboardAsync(cancellationToken).ConfigureAwait(false) is { Takes: true } other) { await actor.PlaceAsync(other, all, cancellationToken).ConfigureAwait(false); got = other; break; }
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        if (!got.Takes || got.What is not { } what)
            throw new BrowserException(Refusal.NotEditable, $"{(await HeldAsync(actor, thing, cancellationToken).ConfigureAwait(false))?.Said ?? thing.Ref} takes no text.") { Hint = "If it opens a field when it is pressed, click it first, and then type without on." };
        // A field of mail or numbers has no places that a script can go to, and a person presses a key for it.
        if (!all && !got.Placed && await actor.OnMacAsync(cancellationToken).ConfigureAwait(false) is var mac) await actor.ChordAsync(got.Place, KeyChord.Parse(mac ? "meta+right" : "end"), mac, cancellationToken).ConfigureAwait(false);
        return (new(what.Ref, what.Role, what.Name, null, null, null, 1, null, true, got.Place, []), what);
    }

    /// <summary>What a field suggests. It comes a moment after the text, and what is not chosen of it is often thrown away when the field is left.</summary>
    private static async Task<JsonElement> SuggestionsAsync(PageActor actor, PageFind field, PageThing now, CancellationToken cancellationToken)
    {
        for (var until = System.Environment.TickCount64 + 1000; ; await Task.Delay(50, cancellationToken).ConfigureAwait(false))
        {
            var list = await actor.FieldAsync(field, "listed", [], cancellationToken).ConfigureAwait(false);
            if (now.Role != "combobox" || !now.Is("expanded") && !now.Is("collapsed") || list.GetProperty("count").GetInt32() > 0 || System.Environment.TickCount64 > until) return list;
        }
    }

    /// <summary>Whether the field holds what was written. A page may write it its own way, and then says what it holds.</summary>
    private async Task<StepAnswer> WrittenAsync(PageActor actor, PageFind field, PageThing before, string text, string? wanted, bool fill, CancellationToken cancellationToken)
    {
        var answer = new StepAnswer { On = before.On, Effect = Effects.Confirmed };
        (PageThing What, bool? Same, int Length)? held;
        try { held = await actor.HeldAsync(field, wanted, cancellationToken).ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { held = null; }
        // It went with what was written, as a search field does that opens its results.
        if (held is not var (now, same, length)) return answer with { Effect = Effects.Unverifiable };

        if (fill && text.Length > 0 && before.Kind == "text")
        {
            var list = await SuggestionsAsync(actor, field, now, cancellationToken).ConfigureAwait(false);
            if (list.GetProperty("open").GetBoolean() && list.GetProperty("count").GetInt32() > 0 && (now.Role == "combobox" || list.GetProperty("expanded").GetBoolean()))
                throw new StepFailed(answer with
                {
                    Effect = Effects.Partial, Got = now.Secret ? null : Json(now.Value ?? ""),
                    Error = new(Refusal.SuggestionsOpen.Token(), $"{now.Said} holds the text and shows suggestions, and none is chosen.", "Press the one you mean. To send the text as it is, type with replace and keys enter.", PageActor.ThingsOf(list)),
                });
        }

        if (same == true) return now.Refused is { } why ? answer with { Got = Json($"{(now.Secret ? "" : now.Value)} (the page says: {why})".TrimStart()) } : answer;
        if (wanted is null) return answer with { Effect = now.Value != before.Value || now.Secret ? Effects.Confirmed : Effects.Unverifiable, Got = now.Secret || now.Value is null ? null : Json(Cut(now.Value)) };
        if (now.Secret) return answer with { Effect = length > 0 ? Effects.Unverifiable : Effects.SuspectedNoop };
        if (now.Value == before.Value || now.Value is null or "" && text.Length > 0)
            throw new StepFailed(answer with { Effect = Effects.SuspectedNoop, Got = Json(Cut(now.Value ?? "")), Error = new(Refusal.NoChange.Token(), $"{now.Said} did not take the text. It holds \"{Cut(now.Value ?? "")}\".") });
        return answer with { Got = Json(Cut(now.Value)) };

        static string Cut(string s) => s.Length > 300 ? s[..300] + "…" : s;
    }

    // ------------------------------------------------------------------ type

    private async Task<StepAnswer> TypeAsync(PageActor actor, TypeStep step, CancellationToken cancellationToken)
    {
        PageFind? field = null;
        PageThing? before = null;
        if (step.On is { } on)
        {
            var thing = await actor.ResolveAsync(on, "write", cancellationToken).ConfigureAwait(false);
            await actor.ReadyAsync(thing, false, on.Ref is not null, cancellationToken).ConfigureAwait(false);
            if (step.Text is not null) (field, before) = await CursorAsync(actor, thing, step.Replace, cancellationToken).ConfigureAwait(false);
            else
            {
                var got = await actor.FocusAsync(thing, false, false, cancellationToken).ConfigureAwait(false);
                if (!got.Same) throw new BrowserException(Refusal.FocusUnproven, $"{got.What?.Said ?? thing.Ref} does not take the keyboard.") { Hint = "Press it with click, and give keys without on." };
                (field, before) = (thing, got.What);
            }
        }
        else if (await actor.KeyboardAsync(cancellationToken).ConfigureAwait(false) is { What: { } has } keyboard)
        {
            if (step.Text is not null && !keyboard.Takes) throw new BrowserException(Refusal.NotEditable, $"{has.Said} has the keyboard and takes no text.") { Hint = "Say with on where the text goes." };
            (field, before) = (new(has.Ref, has.Role, has.Name, null, null, null, 1, null, true, keyboard.Place, []), has);
        }
        else if (step.Text is not null) throw new BrowserException(Refusal.FocusUnproven, "Nothing on the page has the keyboard.") { Hint = "Say with on where the text goes." };

        var mark = await actor.MarkAsync(field?.Place, cancellationToken).ConfigureAwait(false);
        StepAnswer? written = null;
        if (before is not null) _on = before.On;
        if (step.Text is { } text)
        {
            conversation.Sending.FilledIn(field!.Place.Frame ?? actor.Tab.Id);
            if (before!.Line && text.AsSpan().ContainsAny('\n', '\r')) throw new BrowserException(Refusal.TextDropped, $"{before.Said} takes one line, and the text has several.") { Hint = "To send it, give keys enter." };
            var (strayed, last) = text.Length > 0 || step.Replace ? await actor.WriteAsync(field!.Place, field.Ref, text, cancellationToken).ConfigureAwait(false) : (null, null);
            var broken = actor.Interrupted;
            if (strayed is not null || broken || step.Keys is not null)
            {
                // Before the keys go: what comes of them can take the field away.
                await ComesAsync(actor, mark, field, cancellationToken, Field, false).ConfigureAwait(false);
                await WholeAsync(actor, field!, before, strayed, broken, cancellationToken).ConfigureAwait(false);
            }
            if (last is not null && last != field!.Ref && step.Keys is null)
            {
                await ComesAsync(actor, mark, field, cancellationToken, Field, false).ConfigureAwait(false);
                return new() { On = before.On, Effect = Effects.Confirmed };
            }
            if (step.Keys is not null)
            {
                // The keys are meant for where the text went.
                if (await actor.KeyboardAsync(cancellationToken).ConfigureAwait(false) is not { Takes: true } has)
                    throw new StepFailed(new() { On = before.On, Effect = Effects.Partial, Error = new(Refusal.FocusUnproven.Token(), $"The text is written, and then the page took the keyboard from {before.Said}. The keys {step.Keys} were not sent.", "Press what you mean.") });
                written = await WrittenAsync(actor, field!, before!, text, Wanted(), false, cancellationToken).ConfigureAwait(false);
                mark = await actor.MarkAsync(field!.Place, cancellationToken).ConfigureAwait(false);
            }
        }

        if (step.Keys is { } keys)
            await actor.ChordAsync(field?.Place ?? new(conversation.Current!.Id), KeyChord.Parse(keys), await actor.OnMacAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, field, cancellationToken).ConfigureAwait(false);
        if (step.Keys is null)
        {
            if (came.Document || came.Dialog is not null) return new() { On = before!.On, Effect = Effects.Confirmed };
            // What it suggests is in the answer, so that nobody has to look for it.
            if (step.Text!.Length > 0) await SuggestionsAsync(actor, field!, before!, cancellationToken).ConfigureAwait(false);
            return await WrittenAsync(actor, field!, before!, step.Text, Wanted(), false, cancellationToken).ConfigureAwait(false);
        }

        var changed = came.Seen || came.Focus || written is null && before is not null && field is not null && await HeldAsync(actor, field, cancellationToken).ConfigureAwait(false) is { } after && (after.Value != before.Value || !after.States.SequenceEqual(before.States));
        return new() { On = before?.On, Got = written?.Got, Effect = changed ? Effects.Confirmed : came.Looks > 0 || came.Requests > 0 || came.Dialog is not null ? Effects.Unverifiable : Effects.SuspectedNoop };

        // With on the cursor was put at the end; without it nobody knows where it was.
        string? Wanted() => step.Replace ? step.Text : step.On is not null ? (before!.Value ?? "") + step.Text : before!.Value is null or "" ? step.Text : null;
    }

    // ------------------------------------------------------------------ script

    private async Task<StepAnswer> ScriptAsync(PageActor actor, ScriptStep step, CancellationToken cancellationToken)
    {
        if (!options.Allowed(AccessClass.Scripts)) throw new BrowserException(Refusal.PolicyDenied, "Scripts are not allowed here.") { Hint = "The other steps and BrowserObserve do without." };
        var thing = step.On is { } on ? await actor.ResolveAsync(on, "press", cancellationToken).ConfigureAwait(false) : null;
        // A frame is where it runs, and not what it is given.
        var inside = thing is null ? null : await actor.FrameOfAsync(thing, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(thing?.Place, cancellationToken).ConfigureAwait(false);
        var value = await actor.ScriptAsync(step.Code, inside ?? thing?.Place ?? new(actor.Tab.Id), inside is null ? thing : null, cancellationToken).ConfigureAwait(false);
        await ComesAsync(actor, mark, null, cancellationToken, look: false).ConfigureAwait(false);
        return new() { On = thing?.On, Effect = Effects.Unverifiable, Got = value.ValueKind == System.Text.Json.JsonValueKind.Undefined ? null : RawCommands.Shown(value, _notes) };
    }

    // ------------------------------------------------------------------ collect

    private async Task<StepAnswer> CollectAsync(PageActor actor, CollectStep step, CancellationToken cancellationToken)
    {
        var answer = await new Collector(conversation, actor, _notes, options, (thing, strict) => PressAsync(actor, thing, "left", 1, KeyModifiers.None, strict, cancellationToken),
            () => AlertAsync(actor.Tab, cancellationToken)).RunAsync(step, cancellationToken).ConfigureAwait(false);
        if (answer.Error?.Code == Refusal.DeliveryUncertain.Token()) _silent = actor.Tab;
        return answer;
    }

    // ------------------------------------------------------------------ send

    private async Task<StepAnswer> SendAsync(PageActor actor, RawStep step, CancellationToken cancellationToken)
    {
        var parameters = await RawCommands.PrepareAsync(conversation, actor, step, options.Allowed, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(null, cancellationToken).ConfigureAwait(false);
        JsonElement answer;
        try { answer = await actor.RawAsync(step.Method, parameters, cancellationToken).ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal == Refusal.BrowserError) { throw new StepFailed(new() { Effect = Effects.Refused, Error = e.Error }); }
        await ComesAsync(actor, mark, null, cancellationToken).ConfigureAwait(false);
        return new() { Effect = Effects.Unverifiable, Got = RawCommands.Shown(answer, _notes) };
    }
}
