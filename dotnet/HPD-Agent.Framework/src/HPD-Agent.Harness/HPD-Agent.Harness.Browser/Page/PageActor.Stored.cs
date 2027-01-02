using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

internal sealed partial class PageActor
{
    /// <summary>What the page's site has stored in the browser; null when it can have nothing, or the page is not there.</summary>
    public async Task<(string Site, JsonObject Items)?> StoredAsync(CancellationToken cancellationToken)
    {
        try
        {
            var said = await SayAsync(Whole, "stored", [], cancellationToken).ConfigureAwait(false);
            return Text(said, "site") is { } site ? (site, JsonObject.Create(said.GetProperty("items"))!) : null;
        }
        catch (Connection.BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { return null; }
    }

    public async Task StoreAsync(string site, JsonObject items, CancellationToken cancellationToken) =>
        await SayAsync(Whole, "store", new() { ["site"] = site, ["items"] = items.DeepClone() }, cancellationToken).ConfigureAwait(false);
}
