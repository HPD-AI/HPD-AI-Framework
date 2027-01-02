using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>Where a list stands in what scrolls it, a box or the page, in pixels.</summary>
/// <param name="X">With <paramref name="Y"/> a point in that document where the wheel turns it.</param>
/// <param name="Top">How far it is scrolled, and <paramref name="Rest"/> how far it still can be.</param>
/// <param name="High">How much of it is seen at once.</param>
/// <param name="Row">Where the last row begins, from the top of what is seen.</param>
/// <param name="Above">All of the list is further up.</param>
/// <param name="Passed">The end of the list is in sight, and it keeps no room for rows that are not drawn yet.</param>
/// <param name="Behind">Another tab is in front of it. Firefox gives its page the wheel and scrolls nothing.</param>
internal sealed record PageReach(PagePlace Place, double X, double Y, double Top, double Rest, double High, double Row, bool Above, bool Passed, bool Behind);

internal sealed partial class PageActor
{
    /// <summary>Where a list stands, once nothing scrolls any more.</summary>
    /// <param name="rows">Some of its rows, the last ones among them.</param>
    public async Task<PageReach> ReachAsync(PagePlace place, string list, IEnumerable<string> rows, CancellationToken cancellationToken)
    {
        var said = await SayAsync(place, "reach", new() { ["on"] = list, ["last"] = new JsonArray([.. rows.Select(static r => (JsonNode)r)]) }, cancellationToken).ConfigureAwait(false);
        if (Text(said, "no") is { } no) throw Refused(no, list, null, said);
        double Number(string name) => said.GetProperty(name).GetDouble();
        return new(place, Number("x"), Number("y"), Number("top"), Number("rest"), Number("high"), Number("row"), said.GetProperty("above").GetBoolean(), said.GetProperty("passed").GetBoolean(), said.GetProperty("behind").GetBoolean());
    }

    public async Task RewindAsync(PagePlace place, string list, IEnumerable<string> rows, double top, CancellationToken cancellationToken) =>
        await SayAsync(place, "rewind", new() { ["on"] = list, ["last"] = new JsonArray([.. rows.Select(static r => (JsonNode)r)]), ["top"] = top }, cancellationToken).ConfigureAwait(false);

    /// <summary>Brings the tab in front of the others.</summary>
    public Task ShowTabAsync(CancellationToken cancellationToken) => RunAsync(BrowserAction.SwitchTab, new() { ["frame"] = Tab.Id }, cancellationToken);

    /// <summary>Turns the wheel over a point, as a person does: some pages look at the wheel itself, and not at how far they are scrolled.</summary>
    public async Task WheelAsync(PagePlace place, double x, double y, double down, CancellationToken cancellationToken)
    {
        var (topX, topY, scaled) = await TopAsync(place, x, y, null, cancellationToken).ConfigureAwait(false);
        var values = Pointer(new(place, x, y, topX, topY, scaled, null));
        (values["dx"], values["dy"]) = (0, (int)Math.Round(down));
        await RunInputAsync(BrowserAction.Scroll, values, KeyModifiers.None, cancellationToken).ConfigureAwait(false);
    }
}
