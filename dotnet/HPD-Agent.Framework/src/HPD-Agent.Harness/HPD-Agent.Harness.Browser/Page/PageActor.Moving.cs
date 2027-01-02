using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What scrolls, and how far it is.</summary>
/// <param name="AtX">A point where the wheel reaches it.</param>
internal sealed record PageScroll(double X, double Y, double MostX, double MostY, double Width, double Height, double AtX = 0, double AtY = 0);

internal sealed partial class PageActor
{
    // ------------------------------------------------------------------ places

    /// <summary>The middle of a thing, in the tab. It is brought into sight, and may be covered: what is dragged onto it can lie over it itself.</summary>
    public async Task<(double X, double Y, PageThing? What)> SpotAsync(PageFind thing, CancellationToken cancellationToken) =>
        await PlacedAsync(thing, "spot", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false);

    /// <summary>Where words begin, or end.</summary>
    public async Task<(double X, double Y, PageThing? What)> EdgeAsync(PageFind thing, string text, bool last, CancellationToken cancellationToken) =>
        await PlacedAsync(thing, "edge", new() { ["on"] = thing.Ref, ["text"] = text, ["last"] = last }, cancellationToken).ConfigureAwait(false);

    private async Task<(double X, double Y, PageThing? What)> PlacedAsync(PageFind thing, string script, JsonObject with, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing.Place, script, with, cancellationToken).ConfigureAwait(false);
        var what = What(said);
        if (Text(said, "no") is { } no) throw Refused(no, thing.Ref, what, said);
        var (x, y, _) = await TopAsync(thing.Place, said.GetProperty("x").GetDouble(), said.GetProperty("y").GetDouble(), what, cancellationToken).ConfigureAwait(false);
        return (x, y, what);
    }

    /// <summary>Where a thing stands in its page: another answer means that it was moved. Null: it is not there.</summary>
    public async Task<string?> LiesAsync(PageFind thing, CancellationToken cancellationToken)
    {
        try { return Text(await SayAsync(thing.Place, "lies", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false), "at") is { Length: > 0 } at ? at : null; }
        catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { return null; }
    }

    /// <summary>The words that are chosen in a frame.</summary>
    public async Task<string> ChosenAsync(PagePlace place, CancellationToken cancellationToken) => Text(await SayAsync(place, "chosen", [], cancellationToken).ConfigureAwait(false), "text") ?? "";

    /// <summary>A place of the page as it is on the screen now, whatever is there.</summary>
    public async Task<(double X, double Y)> LaidAsync((double X, double Y) place, CancellationToken cancellationToken) =>
        await ScreenAsync(cancellationToken).ConfigureAwait(false) is var screen ? (place.X - screen.Sight.X, place.Y - screen.Sight.Y) : default;

    public async Task<string> ChooseAsync(PageFind from, string first, PageFind to, string last, CancellationToken cancellationToken) =>
        Text(await SayAsync(from.Place, "chooseWords", new() { ["on"] = from.Ref, ["text"] = first, ["to"] = to.Ref, ["until"] = last }, cancellationToken).ConfigureAwait(false), "text") ?? "";

    // ------------------------------------------------------------------ dragging

    /// <summary>Drags from a point that was aimed at. Where it ends is asked for when it is held, and once more before it is let go: a page scrolls and makes room meanwhile.</summary>
    public async Task DragAsync(double x, double y, Func<Task<(double X, double Y)>> end, KeyModifiers held, CancellationToken cancellationToken)
    {
        var values = Spot(x, y);
        (values["at"], values["end"]) = ((x, y), end);
        Tab.Carried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = false;
        try
        {
            await RunInputAsync(BrowserAction.Drag, values, held, cancellationToken).ConfigureAwait(false);
            done = true;
        }
        finally
        {
            Tab.Carried = null;
            // Nothing may stay held when it broke off in the middle.
            if (!done && Protocol == BrowserProtocol.Cdp && Tab is { Closed: false, Dialog.IsCompletedSuccessfully: false, Down: var (method, up) })
            {
                Tab.Down = null;
                try
                {
                    await Hub.Client.SendAsync(method, up, Tab.Session, LetGo, CancellationToken.None).ConfigureAwait(false);
                    await Hub.Client.SendAsync("Input.setInterceptDrags", """{"enabled":false}"""u8.ToArray(), Tab.Session, LetGo, CancellationToken.None).ConfigureAwait(false);
                }
                catch (BrowserException) { }
            }
        }
    }

    /// <summary>
    /// Firefox begins to carry what is declared draggable and never lets go of it for who drives it from outside. So there the page is told what it would be told. False: it is not of this kind, and the pointer does it.
    /// </summary>
    public async Task<bool> CarryAsync(PageFind thing, PageFind to, KeyModifiers held, CancellationToken cancellationToken)
    {
        if (Protocol != BrowserProtocol.Bidi || thing.Place.Frame != to.Place.Frame || !(await SayAsync(thing.Place, "carries", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false)).GetProperty("carried").GetBoolean()) return false;
        Sent = true;
        var keys = new JsonObject { ["ctrlKey"] = held.HasFlag(KeyModifiers.Ctrl), ["altKey"] = held.HasFlag(KeyModifiers.Alt), ["shiftKey"] = held.HasFlag(KeyModifiers.Shift), ["metaKey"] = held.HasFlag(KeyModifiers.Meta) };
        if (Text(await SayAsync(thing.Place, "carry", new() { ["on"] = thing.Ref, ["to"] = to.Ref, ["keys"] = keys }, cancellationToken).ConfigureAwait(false), "no") is "gone") throw Gone(thing.Ref);
        return true;
    }

    /// <summary>A point of the tab, for input that names no frame. Firefox takes whole numbers only.</summary>
    private StepValues Spot(double x, double y)
    {
        var (values, whole) = (Input(Whole), Protocol == BrowserProtocol.Bidi);
        (values["x"], values["y"]) = (whole ? Math.Floor(x) : x, whole ? Math.Floor(y) : y);
        return values;
    }

    private async Task DragEndAsync(StepValues values)
    {
        // The browser says at once that it carries something, or never.
        if (Tab.Carried is { } carried && !values.ContainsKey("carried") && Protocol == BrowserProtocol.Cdp && await Task.WhenAny(carried.Task, Task.Delay(150)).ConfigureAwait(false) == carried.Task)
            values["carried"] = await carried.Task.ConfigureAwait(false);
        var (x, y) = await ((Func<Task<(double X, double Y)>>)values["end"]!)().ConfigureAwait(false);
        var whole = Protocol == BrowserProtocol.Bidi;
        (values["to_x"], values["to_y"]) = (whole ? Math.Floor(x) : x, whole ? Math.Floor(y) : y);
    }

    private static IEnumerable<StepValues> Starts(StepValues values)
    {
        var (x, y) = ((double, double))values["at"]!;
        for (var n = 1; n <= BrowserTiming.DragStarts; n++)
        {
            values["at"] = (x + 4 * n, y + 2 * n);
            yield return new() { ["at_x"] = x + 4 * n, ["at_y"] = y + 2 * n };
        }
    }

    private static IEnumerable<StepValues> Moves(StepValues values)
    {
        var ((x, y), toX, toY) = (((double, double))values["at"]!, (double)values["to_x"]!, (double)values["to_y"]!);
        for (var n = 1; n <= BrowserTiming.DragMoves; n++)
            yield return new() { ["at_x"] = Math.Round(x + (toX - x) * n / BrowserTiming.DragMoves), ["at_y"] = Math.Round(y + (toY - y) * n / BrowserTiming.DragMoves) };
    }

    // ------------------------------------------------------------------ scrolling

    /// <summary>What scrolls around a thing, or the page. Null: nothing does in that direction.</summary>
    public async Task<PageScroll?> ScrollerAsync(PageFind? thing, bool down, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing?.Place ?? Whole, "scroller", new() { ["on"] = thing?.Ref, ["direction"] = down ? "y" : "x" }, cancellationToken).ConfigureAwait(false);
        switch (Text(said, "no"))
        {
            case "none": return null;
            case "gone": throw Gone(thing!.Ref);
        }
        var at = said.GetProperty("at");
        var (x, y, _) = await TopAsync(thing?.Place ?? Whole, at.GetProperty("x").GetDouble(), at.GetProperty("y").GetDouble(), null, cancellationToken).ConfigureAwait(false);
        return Scrolled(said)! with { AtX = x, AtY = y };
    }

    /// <summary>Where what was asked for last stands, once it does.</summary>
    public async Task<PageScroll?> StandsAsync(PagePlace? place, CancellationToken cancellationToken) => Scrolled(await SayAsync(place ?? Whole, "stands", [], cancellationToken).ConfigureAwait(false));

    public async Task<PageScroll?> ScrollToAsync(PagePlace? place, double x, double y, CancellationToken cancellationToken) =>
        Scrolled(await SayAsync(place ?? Whole, "scrollTo", new() { ["x"] = x, ["y"] = y }, cancellationToken).ConfigureAwait(false));

    private static PageScroll? Scrolled(JsonElement said)
    {
        if (Text(said, "no") is not null) return null;
        double N(string name) => said.GetProperty(name).GetDouble();
        return new(N("x"), N("y"), N("mostX"), N("mostY"), N("width"), N("height"));
    }

    /// <summary>Turns the wheel at a point of the tab.</summary>
    public Task WheelAsync(double x, double y, double right, double down, KeyModifiers held, CancellationToken cancellationToken)
    {
        var values = Spot(x, y);
        (values["dx"], values["dy"]) = (Math.Round(right), Math.Round(down));
        return RunInputAsync(BrowserAction.Scroll, values, held, cancellationToken);
    }
}
