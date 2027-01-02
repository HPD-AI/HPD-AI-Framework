using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Secrets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// The cookies and what pages stored (localStorage), kept between conversations in the host's secrets: who has them is signed in. In one form for all browsers.
/// Several conversations can begin with one, and see nothing of each other.
/// </summary>
internal sealed class BrowserLogin(BrowserConversation conversation, string name, ISecretStore store)
{
    private const int MostOfOneSite = 200_000, MostInAll = 2_000_000;

    private readonly SortedDictionary<string, JsonObject> _stored = new(StringComparer.Ordinal);
    private readonly HashSet<string> _told = [];

    /// <summary>What is in the store, as we know it; null for nothing.</summary>
    private string? _known;
    private bool _others;

    private string Key => $"browser-login:{name}";
    private bool Cdp => conversation.Hub.Client.Protocol == BrowserProtocol.Cdp;

    private Task<JsonElement> SendAsync(string method, JsonObject with, string? session = null, CancellationToken cancellationToken = default) =>
        conversation.Hub.Client.SendAsync(method, Encoding.UTF8.GetBytes(with.ToJsonString()), session, cancellationToken: cancellationToken);

    // ------------------------------------------------------------------ at the beginning

    public async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (await store.ResolveAsync(Key, cancellationToken).ConfigureAwait(false) is not { Value: { Length: > 0 } kept }) return;
        _known = Digest(kept);
        JsonObject all;
        try { all = JsonNode.Parse(kept) as JsonObject ?? []; }
        catch (JsonException) { return; }                // somebody else's: it is left alone, as it is not what we would write

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cookies = (all["cookies"] as JsonArray ?? []).OfType<JsonObject>().Where(c => c["expires"] is not { } e || e.GetValue<double>() > now).ToArray();
        if (Cdp && cookies.Length > 0)
            await SendAsync("Storage.setCookies", new() { ["browserContextId"] = conversation.Id, ["cookies"] = new JsonArray([.. cookies.Select(ForCdp)]) }, cancellationToken: cancellationToken).ConfigureAwait(false);
        else
            foreach (var cookie in cookies)
                await SendAsync("storage.setCookie", new() { ["cookie"] = ForBidi(cookie), ["partition"] = Partition }, cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var (site, items) in (all["storage"] as JsonObject ?? []).ToArray()) if (items is JsonObject { Count: > 0 } o) _stored[site] = (JsonObject)o.DeepClone();
        if (_stored.Count > 0) await RestoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Only a page of a site can store something for it. So each gets an empty one, which never leaves the browser.</summary>
    private async Task RestoreAsync(CancellationToken cancellationToken)
    {
        var named = conversation.Numbers.Tab;
        var tab = await conversation.OpenTabAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        tab.Empty = true;
        var intercept = "";
        try
        {
            if (Cdp) await SendAsync("Fetch.enable", new() { ["patterns"] = new JsonArray(new JsonObject { ["urlPattern"] = "*" }) }, tab.Session, cancellationToken).ConfigureAwait(false);
            else intercept = (await SendAsync("network.addIntercept", new() { ["phases"] = new JsonArray("beforeRequestSent"), ["contexts"] = new JsonArray(tab.Id) }, cancellationToken: cancellationToken).ConfigureAwait(false)).GetProperty("intercept").GetString()!;
            var actor = new PageActor(conversation.Hub, conversation, tab);
            foreach (var (site, items) in _stored)
            {
                var was = tab.Moves.Documents;
                if (Cdp) await SendAsync("Page.navigate", new() { ["url"] = site + "/" }, tab.Session, cancellationToken).ConfigureAwait(false);
                else await SendAsync("browsingContext.navigate", new() { ["context"] = tab.Id, ["url"] = site + "/", ["wait"] = "interactive" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                for (var until = System.Environment.TickCount64 + 5000; tab.Moves.Documents == was && System.Environment.TickCount64 < until;) await Task.WhenAny(tab.Moves.Next, Task.Delay(50, cancellationToken)).ConfigureAwait(false);
                await actor.StoreAsync(site, items, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            tab.Empty = false;
            if (intercept.Length > 0) await SendAsync("network.removeIntercept", new() { ["intercept"] = intercept }, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            await new PageActor(conversation.Hub, conversation, tab).CloseAsync(CancellationToken.None).ConfigureAwait(false);
            for (var i = 0; i < 100 && !tab.Closed; i++) await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
            conversation.BeginAnew(named);
        }
    }

    /// <summary>Answers what an empty tab asks for with nothing.</summary>
    public static void Empty(BrowserHub hub, BrowserMessage m)
    {
        var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
        var answer = cdp
            ? new JsonObject { ["requestId"] = m.Params.GetProperty("requestId").GetString(), ["responseCode"] = 200, ["responseHeaders"] = new JsonArray(new JsonObject { ["name"] = "Content-Type", ["value"] = "text/html" }), ["body"] = "" }
            : new JsonObject { ["request"] = m.Params.GetProperty("request").GetProperty("request").GetString(), ["statusCode"] = 200, ["reasonPhrase"] = "OK",
                ["headers"] = new JsonArray(new JsonObject { ["name"] = "Content-Type", ["value"] = new JsonObject { ["type"] = "string", ["value"] = "text/html" } }), ["body"] = new JsonObject { ["type"] = "string", ["value"] = "" } };
        _ = hub.Client.SendAsync(cdp ? "Fetch.fulfillRequest" : "network.provideResponse", Encoding.UTF8.GetBytes(answer.ToJsonString()), cdp ? m.Session : null).ContinueWith(static t => t.Exception, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ afterwards

    /// <summary>Keeps what is different since. What the agent should hear of it, once.</summary>
    public async Task<string?> KeepAsync(CancellationToken cancellationToken)
    {
        if (_others) return null;
        string? wrong = null;
        if (conversation.Current is { Closed: false } tab && !tab.Dialog.IsCompletedSuccessfully
            && await new PageActor(conversation.Hub, conversation, tab).StoredAsync(cancellationToken).ConfigureAwait(false) is var (site, items))
        {
            if (items.ToJsonString().Length > MostOfOneSite) { _stored.Remove(site); wrong = $"What {site} stores is too much to be kept with the login, so a later conversation may have to sign in there again."; }
            else if (items.Count == 0) _stored.Remove(site);
            else _stored[site] = items;
        }

        var cookies = Cdp
            ? (await SendAsync("Storage.getCookies", new() { ["browserContextId"] = conversation.Id }, cancellationToken: cancellationToken).ConfigureAwait(false)).GetProperty("cookies").EnumerateArray().Select(FromCdp)
            : (await SendAsync("storage.getCookies", new() { ["partition"] = Partition }, cancellationToken: cancellationToken).ConfigureAwait(false)).GetProperty("cookies").EnumerateArray().Select(FromBidi);
        var all = new JsonObject
        {
            ["cookies"] = new JsonArray([.. cookies.OfType<JsonObject>().OrderBy(static c => $"{c["domain"]} {c["path"]} {c["name"]}", StringComparer.Ordinal)]),
            ["storage"] = new JsonObject(_stored.Select(static s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value.DeepClone()))),
        }.ToJsonString();
        if (_known is null && all == """{"cookies":[],"storage":{}}""" || Digest(all) == _known) return Once(wrong);
        if (all.Length > MostInAll) return Once("The login is too large to be kept, so a later conversation may have to sign in again.");
        // Another conversation signed in or out meanwhile, and what it has is as good as ours: nobody can put two together.
        if ((await store.ResolveAsync(Key, cancellationToken).ConfigureAwait(false) is { Value: { Length: > 0 } there } ? Digest(there) : null) != _known)
        {
            _others = true;
            return null;
        }
        await store.SaveAsync(Key, all.AsMemory(), cancellationToken).ConfigureAwait(false);
        _known = Digest(all);
        return Once(wrong);

        string? Once(string? text) => text is not null && _told.Add(text) ? text : null;
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // ------------------------------------------------------------------ one form for both protocols

    private JsonObject Partition => new() { ["type"] = "storageKey", ["userContext"] = conversation.Id };

    private static JsonObject? FromCdp(JsonElement c)
    {
        // Those that hang on another site around theirs are seldom a login, and no browser takes those of another.
        if (c.TryGetProperty("partitionKey", out _)) return null;
        var o = Common(c, c.GetProperty("value").GetString()!);
        if (c.GetProperty("expires").GetDouble() is > 0 and var expires) o["expires"] = Math.Floor(expires);
        if (c.TryGetProperty("sameSite", out var same)) o["sameSite"] = same.GetString()!.ToLowerInvariant();
        return o;
    }

    private static JsonObject? FromBidi(JsonElement c)
    {
        if (c.GetProperty("value") is var value && value.GetProperty("type").GetString() != "string") return null;
        var o = Common(c, value.GetProperty("value").GetString()!);
        if (c.TryGetProperty("expiry", out var expiry)) o["expires"] = expiry.GetDouble();
        if (c.TryGetProperty("sameSite", out var same) && same.GetString() is "strict" or "lax" or "none") o["sameSite"] = same.GetString();
        return o;
    }

    private static JsonObject Common(JsonElement c, string value) => new()
    {
        ["name"] = c.GetProperty("name").GetString(), ["value"] = value, ["domain"] = c.GetProperty("domain").GetString(), ["path"] = c.GetProperty("path").GetString(),
        ["secure"] = c.GetProperty("secure").GetBoolean(), ["httpOnly"] = c.GetProperty("httpOnly").GetBoolean(),
    };

    private static JsonNode ForCdp(JsonObject c)
    {
        var (domain, secure) = (c["domain"]!.GetValue<string>(), c["secure"]!.GetValue<bool>());
        var o = new JsonObject { ["name"] = c["name"]!.DeepClone(), ["value"] = c["value"]!.DeepClone(), ["path"] = c["path"]!.DeepClone(), ["secure"] = secure, ["httpOnly"] = c["httpOnly"]!.DeepClone() };
        // A cookie of one host alone has no domain, or it would go to the hosts below it too.
        if (domain.StartsWith('.')) o["domain"] = domain; else o["url"] = $"{(secure ? "https" : "http")}://{domain}{c["path"]}";
        if (c["expires"] is { } expires) o["expires"] = expires.DeepClone();
        if (c["sameSite"]?.GetValue<string>() is { Length: > 0 } same) o["sameSite"] = char.ToUpperInvariant(same[0]) + same[1..];
        return o;
    }

    private static JsonObject ForBidi(JsonObject c)
    {
        var o = new JsonObject { ["name"] = c["name"]!.DeepClone(), ["value"] = new JsonObject { ["type"] = "string", ["value"] = c["value"]!.DeepClone() }, ["domain"] = c["domain"]!.DeepClone(), ["path"] = c["path"]!.DeepClone(), ["secure"] = c["secure"]!.DeepClone(), ["httpOnly"] = c["httpOnly"]!.DeepClone() };
        if (c["expires"] is { } expires) o["expiry"] = (long)expires.GetValue<double>();
        if (c["sameSite"] is { } same) o["sameSite"] = same.DeepClone();
        return o;
    }
}
