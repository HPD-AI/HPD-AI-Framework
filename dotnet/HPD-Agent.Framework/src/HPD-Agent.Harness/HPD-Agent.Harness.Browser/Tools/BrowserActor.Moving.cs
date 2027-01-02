using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>The steps that move the pointer or the page, and the one that waits.</summary>
internal sealed partial class BrowserActor
{
    /// <summary>A screen less than what fits, so that what was the last line is still there.</summary>
    private const double Screenful = 0.9;

    private async Task<KeyModifiers> HeldAsync(PageActor actor, IReadOnlyList<string>? names, CancellationToken cancellationToken) =>
        Held(names, names?.Any(static m => m.Equals(KeyChord.Primary, StringComparison.OrdinalIgnoreCase)) == true && await actor.OnMacAsync(cancellationToken).ConfigureAwait(false));

    // ------------------------------------------------------------------ points of pictures

    // A picture comes back after a step at a point: who had to point has nothing else to see it by.
    private bool _pointed;

    private (TakenPicture Picture, double X, double Y) Meant(On on)
    {
        var picture = conversation.Pictures.Of(on.Capture!);
        if (on.X > picture.Width || on.Y > picture.Height) throw new BrowserException(Refusal.InvalidStep, $"{picture.Name} is {picture.Width} x {picture.Height}, and the point is not in it.");
        var (x, y) = picture.PlaceOf(on.X!.Value, on.Y!.Value);
        return (picture, x, y);
    }

    private async Task<(PagePoint At, string Hit)> PointAsync(PageActor actor, On on, CancellationToken cancellationToken)
    {
        var (picture, x, y) = Meant(on);
        var point = await actor.PointedAsync(picture.Name, x, y, cancellationToken).ConfigureAwait(false);
        // With both, as labels give them, it has to be that thing.
        if (on.Ref is { } name && name != point.What.Ref) throw PageActor.Changed(picture.Name);
        _pointed = true;
        return (new(new(actor.Tab.Id), point.X, point.Y, point.X, point.Y, false, point.What), point.Hit);
    }

    private async Task<(PagePoint At, PageMark Mark)> AimAsync(PageActor actor, On on, CancellationToken cancellationToken)
    {
        await PointAsync(actor, on, cancellationToken).ConfigureAwait(false);
        var (picture, x, y) = Meant(on);
        return await actor.AimAsync(picture.Name, x, y, () => actor.MarkAsync(null, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A step that points into a picture goes to the tab the picture is of.</summary>
    private string? TabOf(BrowserStep step) => step.Tab ?? (step switch { ClickStep s => s.On.Capture, HoverStep s => s.On.Capture, DragStep s => s.On.Capture ?? s.To.Capture, ScrollStep s => s.On?.Capture, _ => null } is { } name ? conversation.Pictures.Of(name).Tab.Name : null);

    // ------------------------------------------------------------------ hover

    private async Task<StepAnswer> HoverAsync(PageActor actor, HoverStep step, CancellationToken cancellationToken)
    {
        var thing = step.On.Capture is null ? await actor.ResolveAsync(step.On, "press", cancellationToken).ConfigureAwait(false) : null;
        var at = thing is null ? (await PointAsync(actor, step.On, cancellationToken).ConfigureAwait(false)).At : await actor.ReadyAsync(thing, true, step.On.Ref is not null, cancellationToken).ConfigureAwait(false);
        var mark = await actor.MarkAsync(at.Place, cancellationToken).ConfigureAwait(false);
        await actor.HoverAsync(at, cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, thing, cancellationToken).ConfigureAwait(false);
        return new() { On = at.Thing!.On, Effect = came.Seen ? Effects.Confirmed : came.Nothing ? Effects.SuspectedNoop : Effects.Unverifiable };
    }

    // ------------------------------------------------------------------ drag

    private async Task<StepAnswer> DragAsync(PageActor actor, DragStep step, CancellationToken cancellationToken)
    {
        var held = await HeldAsync(actor, step.Modifiers, cancellationToken).ConfigureAwait(false);
        if (step.On.Capture is not null || step.To.Capture is not null) return await DragPointsAsync(actor, step, held, cancellationToken).ConfigureAwait(false);
        var (from, to) = (await actor.ResolveAsync(step.On, "press", cancellationToken).ConfigureAwait(false), await actor.ResolveAsync(step.To, "press", cancellationToken).ConfigureAwait(false));
        // Both are only words: what lies between them is chosen, and nothing is moved.
        if (step.On is { Text: { } first, Ref: null, Role: null, Name: null } && step.To is { Text: { } last, Ref: null, Role: null, Name: null }) return await ChooseWordsAsync(actor, from, first, to, last, held, cancellationToken).ConfigureAwait(false);

        if (step.To.Ref is not null) await actor.SameAsync(to, cancellationToken).ConfigureAwait(false);
        var (at, mark) = await actor.AimAsync(from, step.On.Ref is not null, () => actor.MarkAsync(from.Place, cancellationToken), cancellationToken).ConfigureAwait(false);
        _on = at.Thing!.On;
        var lay = await actor.LiesAsync(from, cancellationToken).ConfigureAwait(false);
        if (!await actor.CarryAsync(from, to, held, cancellationToken).ConfigureAwait(false)) await actor.DragAsync(at.TopX, at.TopY, async () => await actor.SpotAsync(to, cancellationToken).ConfigureAwait(false) is var (x, y, _) ? (x, y) : default, held, cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, from, cancellationToken).ConfigureAwait(false);
        // In another place with the same words: nothing that is read is different, and yet it was moved.
        var moved = !came.Seen && came.Looks > 0 && lay is not null && await actor.LiesAsync(from, cancellationToken).ConfigureAwait(false) is { } lies && lies != lay;
        return new() { On = at.Thing.On, Effect = came.Seen || moved ? Effects.Confirmed : came.Nothing ? Effects.SuspectedNoop : Effects.Unverifiable };
    }

    /// <summary>With a point of a picture at one end or at both.</summary>
    private async Task<StepAnswer> DragPointsAsync(PageActor actor, DragStep step, KeyModifiers held, CancellationToken cancellationToken)
    {
        var (from, to) = (step.On.Capture is null ? await actor.ResolveAsync(step.On, "press", cancellationToken).ConfigureAwait(false) : null, step.To.Capture is null ? await actor.ResolveAsync(step.To, "press", cancellationToken).ConfigureAwait(false) : null);
        // Before anything is pressed: both have to be there.
        if (to is null) await PointAsync(actor, step.To, cancellationToken).ConfigureAwait(false);
        var (at, mark) = from is null ? await AimAsync(actor, step.On, cancellationToken).ConfigureAwait(false) : await actor.AimAsync(from, step.On.Ref is not null, () => actor.MarkAsync(from.Place, cancellationToken), cancellationToken).ConfigureAwait(false);
        _on = at.Thing!.On;
        await actor.DragAsync(at.TopX, at.TopY, async () =>
        {
            if (to is not null) return await actor.SpotAsync(to, cancellationToken).ConfigureAwait(false) is var (x, y, _) ? (x, y) : default;
            try { return await PointAsync(actor, step.To, cancellationToken).ConfigureAwait(false) is var (end, _) ? (end.TopX, end.TopY) : default; }
            // What is dragged, or what the page draws meanwhile, can lie there by now.
            catch (BrowserException e) when (e.Refusal == Refusal.LayoutChanged) { return await actor.LaidAsync(conversation.Pictures.Of(step.To.Capture!).PlaceOf(step.To.X!.Value, step.To.Y!.Value), cancellationToken).ConfigureAwait(false); }
        }, held, cancellationToken).ConfigureAwait(false);
        var came = await ComesAsync(actor, mark, null, cancellationToken).ConfigureAwait(false);
        return new() { On = at.Thing.On, Effect = came.Seen ? Effects.Confirmed : Effects.Unverifiable };
    }

    private async Task<StepAnswer> ChooseWordsAsync(PageActor actor, PageFind from, string first, PageFind to, string last, KeyModifiers held, CancellationToken cancellationToken)
    {
        if (from.Place.Frame != to.Place.Frame) throw new BrowserException(Refusal.ActionUnsupported, "The words are in two frames, and nobody can choose across them.");
        var mark = await actor.MarkAsync(from.Place, cancellationToken).ConfigureAwait(false);
        var (x, y, what) = await actor.EdgeAsync(from, first, false, cancellationToken).ConfigureAwait(false);
        await actor.DragAsync(x, y, async () => await actor.EdgeAsync(to, last, true, cancellationToken).ConfigureAwait(false) is var (toX, toY, _) ? (toX, toY) : default, held, cancellationToken).ConfigureAwait(false);
        await ComesAsync(actor, mark, null, cancellationToken, look: false).ConfigureAwait(false);
        var chosen = await actor.ChosenAsync(from.Place, cancellationToken).ConfigureAwait(false);
        static bool Has(string all, string part) => all.Contains(string.Join(' ', part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), StringComparison.OrdinalIgnoreCase);
        // Firefox loses moves when it has much to do.
        if (!Has(chosen, first) || !Has(chosen, last)) chosen = await actor.ChooseAsync(from, first, to, last, cancellationToken).ConfigureAwait(false);
        return new() { On = what?.On, Effect = chosen.Length > 0 ? Effects.Confirmed : Effects.SuspectedNoop, Got = chosen.Length > 0 ? Json(chosen.Length > 300 ? chosen[..300] + "…" : chosen) : null };
    }

    // ------------------------------------------------------------------ scroll

    private async Task<StepAnswer> ScrollAsync(PageActor actor, ScrollStep step, CancellationToken cancellationToken)
    {
        if (step.To is { } to)
        {
            var thing = await actor.ResolveAsync(to, "press", cancellationToken).ConfigureAwait(false);
            var mark = await actor.MarkAsync(thing.Place, cancellationToken).ConfigureAwait(false);
            var (_, _, what) = await actor.SpotAsync(thing, cancellationToken).ConfigureAwait(false);
            await ComesAsync(actor, mark, null, cancellationToken, look: false).ConfigureAwait(false);
            return new() { On = what?.On ?? thing.On, Effect = Effects.Confirmed };
        }

        var held = await HeldAsync(actor, step.Modifiers, cancellationToken).ConfigureAwait(false);
        var pointed = step.On?.Capture is not null ? (PagePoint?)(await PointAsync(actor, step.On, cancellationToken).ConfigureAwait(false)).At : null;
        var box = step.On is { Capture: null } on ? await actor.ResolveAsync(on, "press", cancellationToken).ConfigureAwait(false) : null;
        var down = step.Down is not null;
        var was = pointed is not null ? null : await actor.ScrollerAsync(box, down, cancellationToken).ConfigureAwait(false);
        if (was is null && held == KeyModifiers.None && box is null && pointed is null) return new() { Effect = Effects.SuspectedNoop, Got = Json(new JsonObject { ["end"] = true }) };
        var marked = await actor.MarkAsync(box?.Place, cancellationToken).ConfigureAwait(false);

        // A map takes the wheel for itself, and nothing says how far it went.
        if (was is null || held != KeyModifiers.None)
        {
            var (x, y) = pointed is not null ? (pointed.TopX, pointed.TopY) : box is null ? (was!.AtX, was.AtY) : await actor.SpotAsync(box, cancellationToken).ConfigureAwait(false) is var (spotX, spotY, _) ? (spotX, spotY) : default;
            await actor.WheelAsync(x, y, 600 * (step.Right ?? 0), 600 * (step.Down ?? 0), held, cancellationToken).ConfigureAwait(false);
            var came = await ComesAsync(actor, marked, box, cancellationToken).ConfigureAwait(false);
            return new() { On = box?.On ?? pointed?.Thing?.On, Effect = came.Seen ? Effects.Confirmed : Effects.Unverifiable };
        }

        var (right, below) = ((step.Right ?? 0) * was.Width * Screenful, (step.Down ?? 0) * was.Height * Screenful);
        // With the wheel, as pages that load more listen to it. What it left out, because it turned in another box or the page took it, is made up for.
        await actor.WheelAsync(was.AtX, was.AtY, right, below, held, cancellationToken).ConfigureAwait(false);
        var now = await actor.StandsAsync(box?.Place, cancellationToken).ConfigureAwait(false) ?? throw new BrowserException(Refusal.StaleElement, "What scrolled is not on the page any more.");
        var (wantX, wantY) = (Math.Clamp(was.X + right, 0, now.MostX), Math.Clamp(was.Y + below, 0, now.MostY));
        if (Math.Abs(now.X - wantX) > 2 || Math.Abs(now.Y - wantY) > 2) now = await actor.ScrollToAsync(box?.Place, wantX, wantY, cancellationToken).ConfigureAwait(false) ?? now;
        await ComesAsync(actor, marked, null, cancellationToken, look: false).ConfigureAwait(false);
        bool end;
        // At the end many pages bring more, a moment later.
        for (var until = System.Environment.TickCount64 + 800; ; await Task.Delay(50, cancellationToken).ConfigureAwait(false))
        {
            now = await actor.StandsAsync(box?.Place, cancellationToken).ConfigureAwait(false) ?? now;
            end = below > 0 && now.Y >= now.MostY - 1 || below < 0 && now.Y <= 1 || right > 0 && now.X >= now.MostX - 1 || right < 0 && now.X <= 1;
            if (!end || below <= 0 && right <= 0 || System.Environment.TickCount64 > until) break;
        }
        var moved = Math.Abs(now.X - was.X) > 1 || Math.Abs(now.Y - was.Y) > 1;
        return new() { On = box?.On, Effect = moved || end ? Effects.Confirmed : Effects.SuspectedNoop, Got = end ? Json(new JsonObject { ["end"] = true }) : null };
    }

    // ------------------------------------------------------------------ wait

    private const int WaitsFor = 5000, FewestLooks = 4;

    private async Task<StepAnswer> WaitAsync(PageActor actor, WaitStep step, CancellationToken cancellationToken)
    {
        var (until, patience) = (System.Environment.TickCount64 + (step.TimeoutMs ?? WaitsFor), step.TimeoutMs ?? WaitsFor);
        string last;
        // What the agent was shown is what it waits to see change. When it was shown nothing yet, what is there now.
        var mark = step.On is null && step.Address is null && actor.Tab.Shown.Page is null ? await actor.MarkAsync(null, cancellationToken).ConfigureAwait(false) : null;
        for (var looks = 1; ; looks++, await Task.Delay(100, cancellationToken).ConfigureAwait(false))
        {
            if (options.PersonWaits()) throw new BrowserException(Refusal.UserMessage, "A person has written something. Read it before you go on.");
            try
            {
                if (step.Address is { } address)
                {
                    await actor.WhereAsync(cancellationToken).ConfigureAwait(false);
                    last = $"The tab is at {actor.Tab.Seen?.Address}.";
                    if (actor.Tab.Address?.Contains(address, StringComparison.OrdinalIgnoreCase) == true != step.Gone) return new() { Effect = Effects.Confirmed, Got = Json(actor.Tab.Seen!.Address) };
                }
                else if (step.On is { } on)
                {
                    var (found, total) = await ThereAsync(actor, on, cancellationToken).ConfigureAwait(false);
                    last = total == 0 ? "Nothing like it is there." : $"{(total == 1 ? "It is" : $"{total} are")} still there.";
                    if (total > 0 != step.Gone) return new() { On = found ?? (step.Gone ? on : null), Effect = Effects.Confirmed };
                }
                else
                {
                    last = "The page is as you were shown it.";
                    if (mark is not null ? (await actor.OutcomeAsync(mark, null, cancellationToken).ConfigureAwait(false)).Seen
                        : !(await new PageShower(actor, actor.Tab).ShowAsync(keep: false, cancellationToken: cancellationToken).ConfigureAwait(false)).Text.EndsWith("Nothing on the page is different.", StringComparison.Ordinal))
                    {
                        await actor.SettleAsync(mark ?? await actor.MarkAsync(null, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                        return new() { Effect = Effects.Confirmed };
                    }
                }
            }
            // Between two pages there is nothing to look at.
            catch (BrowserException e) when (e.Refusal is Refusal.ScriptFailed or Refusal.BrowserError) { last = e.Message; }
            if (System.Environment.TickCount64 > until && looks >= FewestLooks)
                throw new BrowserException(Refusal.WaitTimeout, $"It did not come within {patience / 1000.0:0.#} s. {last}") { Hint = "The answer shows what is there." };
        }
    }

    /// <summary>What fits, if one does, and how many do. Several are there as well as one.</summary>
    private static async Task<(On? Found, int Total)> ThereAsync(PageActor actor, On on, CancellationToken cancellationToken)
    {
        try { return ((await actor.WhichAsync(on, cancellationToken).ConfigureAwait(false)).On, 1); }
        catch (BrowserException e) when (e.Refusal is Refusal.NotFound or Refusal.StaleElement) { return (null, 0); }
        catch (BrowserException e) when (e.Refusal is Refusal.AmbiguousTarget) { return (e.Things?[0], e.Things?.Count ?? 2); }
    }
}
