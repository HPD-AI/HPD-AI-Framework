using System.Buffers;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>A page as an agent is shown it.</summary>
/// <param name="Status">What the server answered with, or 0 when there was no server. A page can look empty and be a refusal.</param>
/// <param name="Lines">Roles, names, states and refs; text with links in it is one line. What was left out is counted where it was.</param>
/// <param name="Cut">It was too long to be shown whole.</param>
/// <param name="Characters">How long it is when nothing is left out.</param>
/// <param name="Behind">A dialog of the page is open, and only that is shown.</param>
/// <param name="Drawn">How much of what is in sight is a drawing that has no text, in percent.</param>
internal sealed record PageView(string Url, string Title, int Status, bool Loading, IReadOnlyList<string> Lines, bool Cut, int Characters, bool Behind, int Drawn,
    double Screen, double Screens)
{
    public string Text => string.Join('\n', Lines);
}

/// <summary>Reads what a tab shows, its frames in the places where they are, with the script of <c>page.js</c>.</summary>
internal sealed class PageReader(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
{
    private static readonly string Install = Script();

    // The script stays in its world for as long as the document lives, so it is sent once for each.
    private const string Call = "a => globalThis.hpd ? JSON.stringify(globalThis.hpd.snapshot(JSON.parse(a))) : null";
    private const string Frame = "a => globalThis.hpd.byRef(JSON.parse(a))";

    private static string Script()
    {
        using var resource = typeof(PageReader).Assembly.GetManifestResourceStream("HPD.Agent.ToolHarness.Browser.page.js")!;
        var script = string.Join('\n', new StreamReader(resource, Encoding.UTF8).ReadToEnd().Split('\n').SkipWhile(static l => l.StartsWith("//", StringComparison.Ordinal))).TrimEnd();
        return $"a => {{ globalThis.hpd ??= ({script})({PageTables.Json}); return JSON.stringify(globalThis.hpd.snapshot(JSON.parse(a))); }}";
    }

    /// <param name="max">How many characters it may have.</param>
    public Task<PageView> ReadAsync(int max = PageTables.MaxCharacters, CancellationToken cancellationToken = default) => ReadAsync(Tab.Id, null, max, 0, true, cancellationToken);

    /// <summary>A page that is replaced while it is read is read again: no two halves of two pages.</summary>
    private const int Tries = 3;

    private async Task<PageView> ReadAsync(string frame, string? session, int max, int depth, bool sight, CancellationToken cancellationToken)
    {
        for (var i = 1; ; i++)
            try { return await ReadOnceAsync(frame, session, max, depth, sight, cancellationToken).ConfigureAwait(false); }
            catch (PageReplacedException) when (i < Tries) { }
    }

    private sealed class PageReplacedException() : BrowserException(Refusal.StaleElement, "The page was replaced while it was read.");

    /// <param name="session">CDP: where the commands of the frame around it go. A frame without a process of its own is reached there too.</param>
    private async Task<PageView> ReadOnceAsync(string frame, string? session, int max, int depth, bool sight, CancellationToken cancellationToken)
    {
        var values = new StepValues { ["frame"] = frame };
        if (Protocol == BrowserProtocol.Cdp)
        {
            session = Tab.Frames.FirstOrDefault(f => f.Value == frame).Key ?? session;
            if (session is not null) values["session"] = session;
        }

        var asked = $$"""{"max":{{max}},"from":{{conversation.NextRef}},"unseen":{{(sight ? "false" : "true")}}}""";
        var answer = await CallAsync(SessionWork.CallPage, Call, asked, values, cancellationToken).ConfigureAwait(false);
        if (answer.ValueKind != JsonValueKind.String) answer = await CallAsync(SessionWork.CallPage, Install, asked, values, cancellationToken).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(answer.GetString()!);
        var page = parsed.RootElement;
        conversation.NextRef = Math.Max(conversation.NextRef, page.GetProperty("next").GetInt32());

        var lines = page.GetProperty("text").EnumerateArray().Select(static l => l.GetString()!).ToList();
        var left = max - lines.Sum(static l => l.Length + 1);
        // From the last one up, so that the places of the others stay right.
        foreach (var inner in page.GetProperty("frames").EnumerateArray().Reverse())
        {
            var (at, said) = (inner.GetProperty("line").GetInt32(), (string?)null);
            var indent = new string(' ', lines[at].Length - lines[at].TrimStart().Length + 2);
            if (depth >= PageTables.FrameDepth) said = "(frames in frames go on here)";
            else if (left < 200) said = "(not shown: the page is long enough without it)";
            else
                try
                {
                    var view = await ReadAsync(await FrameAsync(inner.GetProperty("ref").GetString()!, values, cancellationToken).ConfigureAwait(false), session, Math.Max(200, left / 2), depth + 1, sight && inner.GetProperty("sight").GetBoolean(), cancellationToken).ConfigureAwait(false);
                    lines.InsertRange(at + 1, view.Lines.Select(l => indent + l));
                    left -= view.Lines.Sum(l => l.Length + indent.Length + 1);
                }
                catch (BrowserException e) when (e.Refusal is not Refusal.BrowserLost) { said = $"(could not be read: {e.Message})"; }
            if (said is not null) lines.Insert(at + 1, indent + said);
        }

        int Number(string name) => page.GetProperty(name).GetInt32();
        bool Is(string name) => page.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        double height = Math.Max(1, Number("height"));
        return new(page.GetProperty("url").GetString()!, page.GetProperty("title").GetString()!, Number("status"), page.GetProperty("state").GetString() == "loading", lines, Is("cut"),
            Number("characters"), Is("behind"), Number("drawn"), Math.Round(Number("y") / height + 1, 1), Math.Round(Number("pageHeight") / height, 1));
    }

    /// <summary>The frame that an element with this ref holds.</summary>
    private async Task<string> FrameAsync(string element, StepValues values, CancellationToken cancellationToken)
    {
        var answer = Protocol == BrowserProtocol.Cdp ? Frame : $"a => ({Frame})(a).contentWindow";
        await CallAsync(SessionWork.FrameOf, answer, $"\"{element}\"", values, cancellationToken).ConfigureAwait(false);
        var found = Protocol == BrowserProtocol.Cdp
            ? values.Last.GetProperty("node").TryGetProperty("frameId", out var id) ? id.GetString() : null
            : values.Last.GetProperty("result").TryGetProperty("value", out var window) && window.TryGetProperty("context", out var context) ? context.GetString() : null;
        return found ?? throw new BrowserException(Refusal.StaleElement, "the frame is not there any more");
    }

    private async Task<JsonElement> CallAsync(SessionWork work, string function, string argument, StepValues values, CancellationToken cancellationToken)
    {
        values["function"] = function;
        values["arguments"] = Arguments(argument);
        await RunAsync(work, values, cancellationToken).ConfigureAwait(false);
        return values.Last.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value) ? value : default;
    }

    private JsonElement Arguments(string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            if (Protocol == BrowserProtocol.Bidi) writer.WriteString("type"u8, "string"u8);
            writer.WriteString("value"u8, text);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }
        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return JsonElement.ParseValue(ref reader);
    }

    public override bool Holds(StepCondition condition, StepValues values) => condition == StepCondition.WorldMissing || base.Holds(condition, values);

    public override async Task SendAsync(SendStep step, ReadOnlyMemory<byte> parameters, StepValues values, CancellationToken cancellationToken)
    {
        var replaced = hub.Replaced((string)values["frame"]!);
        var answer = base.SendAsync(step, parameters, values, cancellationToken);
        // An answer that was on its way still counts.
        if (await Task.WhenAny(answer, replaced).ConfigureAwait(false) == replaced && await Task.WhenAny(answer, Task.Delay(200, cancellationToken)).ConfigureAwait(false) != answer)
        {
            _ = answer.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new PageReplacedException();
        }

        try { await answer.ConfigureAwait(false); }
        catch (BrowserException) when (replaced.IsCompleted && hub.Client.End is null) { throw new PageReplacedException(); }
        // A browser gives the same world again for the same name and document, so asking each time costs little and is never stale.
        if (step.Method == "Page.createIsolatedWorld") values["world"] = values.Last.GetProperty("executionContextId").GetInt32();
        if (values.Last.TryGetProperty("exceptionDetails", out var thrown))
            throw new BrowserException(Refusal.ScriptFailed, "Our script failed in the page: " + (thrown.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() : thrown.GetProperty("text").GetString()));
        if (step.Method == "Runtime.callFunctionOn" && values.Last.GetProperty("result").TryGetProperty("objectId", out var made)) values["object"] = made.GetString();
    }
}
