using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

internal sealed partial class PageActor
{
    /// <summary>A page can think a little before it asks for a file.</summary>
    private static readonly TimeSpan Chooses = TimeSpan.FromSeconds(3);

    /// <param name="paths">The browser's.</param>
    public async Task GiveFilesAsync(PageFind field, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var handle = await HandleAsync(field.Place, field.Ref, cancellationToken).ConfigureAwait(false);
        await GiveAsync(new() { ["element"] = Protocol == BrowserProtocol.Cdp ? handle.GetValue<string>() : handle["sharedId"]!.GetValue<string>() }, field.Place.Frame, SessionOf(field.Place), paths, cancellationToken).ConfigureAwait(false);
    }

    private Task GiveAsync(StepValues values, string frame, string? session, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        values["frame"] = frame;
        // A browser of Windows takes its own paths only.
        values["files"] = JsonSerializer.SerializeToElement(new JsonArray([.. paths.Select(static p => (JsonNode)(p.Length > 2 && p[1] == ':' && p[2] == '\\' ? p.Replace('/', '\\') : p))]), BrowserJson.Default.JsonArray);
        if (Protocol == BrowserProtocol.Cdp) values["session"] = session;
        Sent = true;
        return RunAsync(BrowserAction.Upload, values, cancellationToken);
    }

    /// <summary>Gives files to what asks for them when something is pressed. The browser's own window for choosing them does not open.</summary>
    public async Task<(T Pressed, PageMark Mark)> ChooseFilesAsync<T>(PageFind opener, IReadOnlyList<string> paths, Func<Task<T>> press, CancellationToken cancellationToken)
    {
        var asked = new TaskCompletionSource<(JsonElement Said, string? Session)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = Protocol == BrowserProtocol.Cdp ? new[] { Tab.Session, SessionOf(opener.Place) }.OfType<string>().Distinct().ToArray() : [];
        Tab.Chooser = asked;
        try
        {
            foreach (var session in sessions) await Hub.Client.SendAsync("Page.setInterceptFileChooserDialog", """{"enabled":true}"""u8.ToArray(), session, cancellationToken: cancellationToken).ConfigureAwait(false);
            var pressed = await press().ConfigureAwait(false);
            if (await Task.WhenAny(asked.Task, Task.Delay(Chooses, cancellationToken)).ConfigureAwait(false) != asked.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new BrowserException(Refusal.NotEditable, $"{opener.Ref} was pressed and asks for no file.") { Hint = "Look at what the page shows now: the field may be there, or another button." };
            }
            var (said, from) = await asked.Task.ConfigureAwait(false);
            StepValues values = Protocol == BrowserProtocol.Cdp ? new() { ["node"] = said.GetProperty("backendNodeId").GetInt64() }
                : new() { ["element"] = said.TryGetProperty("element", out var element) ? Text(element, "sharedId") : throw new BrowserException(Refusal.ActionUnsupported, "This browser does not say which field asks for the file.") { Hint = "Give the file to the field itself." } };
            var mark = await MarkAsync(opener.Place, cancellationToken).ConfigureAwait(false);
            await GiveAsync(values, Text(said, "frameId") ?? Text(said, "context") ?? Tab.Id, from, paths, cancellationToken).ConfigureAwait(false);
            return (pressed, mark);
        }
        finally
        {
            Tab.Chooser = null;
            foreach (var session in sessions)
                try { await Hub.Client.SendAsync("Page.setInterceptFileChooserDialog", """{"enabled":false}"""u8.ToArray(), session, cancellationToken: CancellationToken.None).ConfigureAwait(false); }
                catch (BrowserException) { /* the tab is gone */ }
        }
    }
}
