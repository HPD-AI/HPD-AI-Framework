using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>A command of the browser's own protocol as an agent writes it: checked against the protocol, kept to the conversation's tab, and with its refs filled in.</summary>
internal static partial class RawCommands
{
    private const int MostShown = 8000;

    /// <exception cref="BrowserException">It is no such command, it is not allowed, or it names what is not the conversation's.</exception>
    public static async Task<JsonElement> PrepareAsync(BrowserConversation conversation, PageActor actor, RawStep step, Func<AccessClass, bool> allowed, CancellationToken cancellationToken)
    {
        var catalog = CommandCatalog.For(actor.Protocol);
        var given = step.Params is { ValueKind: JsonValueKind.Object } p ? JsonObject.Create(p)! : [];
        try { given = (JsonObject)(await FillAsync(given, actor, cancellationToken).ConfigureAwait(false))!; }
        catch (ArgumentException) { throw new BrowserException(Refusal.InvalidStep, "params names something twice."); }
        // BiDi names the tab in the command, and one that names none would act on every conversation.
        if (actor.Protocol == BrowserProtocol.Bidi && catalog.Find(step.Method) is { } command) Scope(given, command, conversation);
        var parameters = JsonSerializer.SerializeToElement(given, BrowserJson.Default.JsonObject);
        if (catalog.Check(step.Method, parameters, allowed) is [var wrong, ..]) throw new BrowserException(wrong.Refusal, wrong.Message) { Hint = wrong.Nearest.Length > 0 ? $"The nearest are {string.Join(", ", wrong.Nearest)}." : null };
        if (given["url"] is JsonValue address && address.GetValueKind() == JsonValueKind.String) BrowserSteps.CheckUrl(address.GetValue<string>());
        return parameters;
    }

    private static void Scope(JsonObject given, RawCommand command, BrowserConversation conversation)
    {
        var tab = conversation.Current!.Id;
        bool Ours(JsonNode? id) => id?.GetValueKind() == JsonValueKind.String && conversation.Tabs.Any(t => t.Id == id.GetValue<string>() || t.Name == id.GetValue<string>());
        switch (command.Scope)
        {
            case "given": throw new BrowserException(Refusal.PolicyDenied, $"{command.Method} names a thing by an id that is not given to you.");
            case "user_context": given["userContext"] = conversation.Id; break;
            case "contexts" when given["context"] is null && given["contexts"] is null && given["root"] is null:
                given[command.Method == "browsingContext.getTree" ? "root" : command.Method is "browsingContext.setViewport" or "script.getRealms" ? "context" : "contexts"] =
                    command.Method is "browsingContext.getTree" or "browsingContext.setViewport" or "script.getRealms" ? tab : new JsonArray(tab);
                break;
        }
        if (given["userContexts"] is not null) throw new BrowserException(Refusal.TabNotYours, "userContexts would reach other conversations. Name tabs with contexts.");
        foreach (var name in new[] { "context", "root" })
            if (given[name] is { } one) { if (!Ours(one)) throw new BrowserException(Refusal.TabNotYours, $"{name} names no tab of yours."); given[name] = Id(one); }
        if (given["contexts"] is JsonArray many)
        {
            if (!many.All(Ours)) throw new BrowserException(Refusal.TabNotYours, "contexts names a tab that is not yours.");
            given["contexts"] = new JsonArray([.. many.Select(c => (JsonNode)Id(c!))]);
        }
        string Id(JsonNode name) => conversation.Tabs.First(t => t.Id == name.GetValue<string>() || t.Name == name.GetValue<string>()).Id;
    }

    /// <summary>Puts the middle of a thing, or the browser's handle of it, where its ref stands.</summary>
    private static async Task<JsonNode?> FillAsync(JsonNode? node, PageActor actor, CancellationToken cancellationToken)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var name in o.Select(static p => p.Key).ToArray()) o[name] = (await FillAsync(o[name]?.DeepClone(), actor, cancellationToken).ConfigureAwait(false));
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) a[i] = await FillAsync(a[i]?.DeepClone(), actor, cancellationToken).ConfigureAwait(false);
                return a;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String && Place().Match(v.GetValue<string>()) is { Success: true } m:
                var thing = await actor.WhichAsync(new() { Ref = m.Groups[1].Value }, cancellationToken).ConfigureAwait(false);
                if (m.Groups[2].Value == "node") throw new BrowserException(Refusal.ActionUnsupported, "The browser's handle of a thing cannot be given yet.");
                var at = await actor.ReadyAsync(thing, true, true, cancellationToken).ConfigureAwait(false);
                return JsonValue.Create(Math.Round(m.Groups[2].Value == "x" ? at.TopX : at.TopY, 1));
            default: return node;
        }
    }

    /// <summary>The browser's answer, as much of it as is shown.</summary>
    public static JsonElement? Shown(JsonElement answer, List<Note> notes)
    {
        if (answer.ValueKind is JsonValueKind.Undefined) { notes.Add(new(NoteKinds.Warning, "The page asked something before the browser answered, so there is no answer.")); return null; }
        if (answer.ValueKind == JsonValueKind.Object && !answer.EnumerateObject().Any()) return null;
        var text = answer.GetRawText();
        if (text.Length <= MostShown) return answer;
        notes.Add(new(NoteKinds.Warning, $"The browser's answer has {text.Length} characters, of which the first {MostShown} are shown."));
        return JsonSerializer.SerializeToElement(text[..MostShown], BrowserJson.Default.String);
    }

    [GeneratedRegex(@"^\$(b\d+)\.(x|y|node)$")] private static partial Regex Place();
}
