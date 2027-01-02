using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

internal sealed partial class PageActor
{
    /// <summary>How long a script of the agent's may take.</summary>
    private static readonly TimeSpan ScriptTime = TimeSpan.FromSeconds(5);

    private const string FindIt = "a => a === '' ? document : globalThis.hpd.byRef(a)";

    /// <summary>
    /// Runs code in the page's own world, so that it can use what the page has, and gives its value as JSON. It is a value as it is ("document.title") or a body with await and return.
    /// </summary>
    /// <param name="it">What the code gets as <c>it</c>; null: nothing.</param>
    /// <returns>Undefined when it gave nothing, or when the page asked something before it was done.</returns>
    public async Task<JsonElement> ScriptAsync(string code, PagePlace place, PageFind? it, CancellationToken cancellationToken)
    {
        var handle = await HandleAsync(place, it?.Ref, cancellationToken).ConfigureAwait(false);
        Sent = true;
        // What is no value says so before any of it has run.
        try { return await RunScriptAsync($"({code.Trim().TrimEnd(';')}\n)", handle, place, it is not null, cancellationToken).ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal == Refusal.ScriptFailed && e.Message.Contains("SyntaxError", StringComparison.Ordinal)) { return await RunScriptAsync($"{{ {code}\n }}", handle, place, it is not null, cancellationToken).ConfigureAwait(false); }
    }

    private async Task<JsonElement> RunScriptAsync(string body, JsonNode handle, PagePlace place, bool named, CancellationToken cancellationToken)
    {
        var cdp = Protocol == BrowserProtocol.Cdp;
        // A document has a next one: then nobody answers, and what the script did stands.
        var function = $"async function ({(cdp ? "" : "self, ")}named) {{ const it = named ? {(cdp ? "this" : "self")} : undefined, value = await (async it => {body})(it); return value === undefined ? undefined : JSON.stringify(value) ?? null; }}";
        JsonObject Value(bool of) => cdp ? new() { ["value"] = of } : new() { ["type"] = "boolean", ["value"] = of };
        var with = cdp
            ? new JsonObject { ["functionDeclaration"] = function, ["objectId"] = handle.DeepClone(), ["arguments"] = new JsonArray(Value(named)), ["awaitPromise"] = true, ["returnByValue"] = true, ["userGesture"] = true }
            : new JsonObject { ["functionDeclaration"] = function, ["target"] = new JsonObject { ["context"] = place.Frame }, ["arguments"] = new JsonArray(handle.DeepClone(), Value(named)), ["awaitPromise"] = true, ["resultOwnership"] = "none", ["userActivation"] = true };
        var (asks, replaced) = (Tab.Dialog, Hub.Replaced(place.Frame));
        var answer = Hub.Client.SendAsync(cdp ? "Runtime.callFunctionOn" : "script.callFunction", Encoding.UTF8.GetBytes(with.ToJsonString()), cdp ? SessionOf(place) : null, cancellationToken: cancellationToken);
        if (await Task.WhenAny(answer, asks, replaced, Task.Delay(ScriptTime, cancellationToken)).ConfigureAwait(false) is var first && first != answer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = answer.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return first == asks || first == replaced ? default : throw new BrowserException(Refusal.ScriptFailed, $"The script was not done after {ScriptTime.TotalSeconds:0} s. It may still run.");
        }

        JsonElement said;
        try { said = await answer.ConfigureAwait(false); }
        catch (BrowserException e) when (e.Refusal == Refusal.BrowserError && replaced.IsCompleted) { return default; }
        if (said.TryGetProperty("exceptionDetails", out var wrong))
            throw new BrowserException(Refusal.ScriptFailed, (cdp && wrong.TryGetProperty("exception", out var thrown) && Text(thrown, "description") is { } what ? what.Split("\n    at ")[0] : Text(wrong, "text")) ?? "The script failed.");
        var result = said.GetProperty("result");
        return result.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String ? JsonDocument.Parse(value.GetString()!).RootElement.Clone() : default;
    }

    private string? SessionOf(PagePlace place) => Tab.Frames.FirstOrDefault(f => f.Value == place.Frame).Key ?? place.Session ?? Tab.Session;

    /// <summary>The browser's own handle of a thing, in the world of the page; of the document when there is no ref.</summary>
    public async Task<JsonNode> HandleAsync(PagePlace place, string? name, CancellationToken cancellationToken)
    {
        // So that our world is there.
        await WhereAsync(cancellationToken).ConfigureAwait(false);
        var cdp = Protocol == BrowserProtocol.Cdp;
        var values = new StepValues { ["frame"] = place.Frame, ["function"] = "() => null", ["arguments"] = JsonSerializer.SerializeToElement(new JsonArray(cdp ? new JsonObject { ["value"] = name ?? "" } : new JsonObject { ["type"] = "string", ["value"] = name ?? "" }), BrowserJson.Default.JsonArray) };
        if (cdp) values["session"] = SessionOf(place);
        // This makes our world known to the next one.
        await RunAsync(SessionWork.CallPage, values, cancellationToken).ConfigureAwait(false);
        values["function"] = FindIt;
        await RunAsync(SessionWork.FindElement, values, cancellationToken).ConfigureAwait(false);
        var found = values.Last.GetProperty("result");
        if (!cdp) return Text(found, "sharedId") is { } shared ? new JsonObject { ["sharedId"] = shared } : throw Gone(name!);
        if (Text(found, "objectId") is not { } ours) throw Gone(name!);
        var node = (await Hub.Client.SendAsync("DOM.describeNode", Encoding.UTF8.GetBytes(new JsonObject { ["objectId"] = ours }.ToJsonString()), SessionOf(place), cancellationToken: cancellationToken).ConfigureAwait(false)).GetProperty("node").GetProperty("backendNodeId").GetInt32();
        var theirs = await Hub.Client.SendAsync("DOM.resolveNode", Encoding.UTF8.GetBytes(new JsonObject { ["backendNodeId"] = node }.ToJsonString()), SessionOf(place), cancellationToken: cancellationToken).ConfigureAwait(false);
        return theirs.GetProperty("object").GetProperty("objectId").GetString()!;
    }
}
