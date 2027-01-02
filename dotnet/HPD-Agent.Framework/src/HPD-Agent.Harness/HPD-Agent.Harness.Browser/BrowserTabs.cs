using System.Text.RegularExpressions;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// What the browser harness keeps for one agent. What agents share of a browser is the browser's (<see cref="Connection.BrowserHub"/>), so stopping an agent stops nothing there.
/// </summary>
/// <remarks><see cref="BrowserToolHarness"/> declares it as its agent resource, so registering the harness is all it takes.</remarks>
[ToolHarnessAgentResource(typeof(BrowserTabs))]
internal sealed partial class BrowserTabs : IAgentMiddleware
{
    /// <summary>Text on a page can use up the numbers it names, and no more than this many.</summary>
    private const int MostSeen = 1_000_000;

    /// <summary>
    /// The first number for a new element. A thread can show refs of a browser that is gone, and one of them must be refused and never be another element here. They are in what it
    /// shows now, or were: that is saved with the session.
    /// </summary>
    public int From { get; private set; } = 1;

    private HashSet<string> _whole = [];

    /// <summary>Whether a model is known to take no pictures.</summary>
    internal static bool Blind(IReadOnlyList<string>? inputs) => inputs is not null && !inputs.Contains("image", StringComparer.OrdinalIgnoreCase);

    /// <summary>The first number for a new picture, for the same reason as <see cref="From"/>.</summary>
    public int FromPicture { get; private set; } = 1;

    /// <summary>Whether the thread still shows this answer whole. One that was shortened has lost what it showed of a page.</summary>
    public bool Stands(string call) => _whole.Contains(call);

    public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Options?.Tools is { } tools && BrowserHarnessConfig.In(context) is { } settings)
        {
            var model = await context.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, cancellationToken: cancellationToken).ConfigureAwait(false);
            var allowed = settings.Opened().Allowed;
            var sees = allowed(Vocabulary.AccessClass.Capture) && !Blind(model?.Capabilities?.InputModalities);
            var browsers = context.Environment?.Services.Where(static s => s.Type.IsAssignableTo(typeof(IBrowser))).Select(static s => s.Name).ToArray() ?? [];
            var offered = new OfferedInput(allowed(Vocabulary.AccessClass.Scripts), settings.OfferHandOver, allowed(Vocabulary.AccessClass.Files) && context.Environment?.Files is not null, sees,
                settings.Secrets.IsDefaultOrEmpty ? [] : [.. settings.Secrets.Select(static s => s.Name)], browsers.Length > 1 ? browsers : []);
            for (var i = tools.Count - 1; i >= 0; i--)
            {
                if (tools[i] is not HPDAIFunctionFactory.HPDAIFunction tool || !tool.AdditionalProperties.TryGetValue("ToolHarnessName", out var owner) || owner is not nameof(BrowserToolHarness)) continue;
                if (tool.Name == "BrowserObserve" && !settings.OfferObserve || tool.Name == "BrowserCapture" && !(settings.OfferCapture && sees)) tools.RemoveAt(i);
                // What would only be refused is not shown: a model that sees it tries it.
                else tools[i] = offered.Of(tool);
            }
        }

        var saved = context.GetMiddlewareState<BrowserRefState>()?.Last ?? 0;
        var last = Math.Max(saved, LastIn(context.Messages));
        From = last + 1;
        var (savedPicture, lastPicture) = (context.GetMiddlewareState<BrowserRefState>()?.LastPicture ?? 0, LastIn(context.Messages, Picture()));
        FromPicture = Math.Max(savedPicture, lastPicture) + 1;
        // Ours ends as JSON does; what was cut ends somewhere.
        _whole = [.. context.Messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().Where(static r => Said(r.Result).TrimEnd() is [.., '}' or ']']).Select(static r => r.CallId)];
        if (last > saved || lastPicture > savedPicture) context.UpdateMiddlewareState<BrowserRefState>(_ => new() { Last = last, LastPicture = FromPicture - 1 });
    }

    /// <summary>A result with a picture is parts, and the first is the text.</summary>
    private static string Said(object? result) => result is IEnumerable<AIContent> parts ? parts.OfType<TextContent>().FirstOrDefault()?.Text ?? "" : result?.ToString() ?? "";

    /// <summary>Puts the picture that an answer brings beside its text.</summary>
    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Exception is null && context.ResultMetadata.TryGet<IReadOnlyList<AIContent>>(BrowserToolHarness.Parts, out var parts)) context.Result = parts;
        return Task.CompletedTask;
    }

    /// <summary>The highest number of a ref in what these messages say.</summary>
    internal static int LastIn(IEnumerable<ChatMessage> messages) => LastIn(messages, Ref());

    private static int LastIn(IEnumerable<ChatMessage> messages, Regex named)
    {
        var last = 0;
        foreach (var content in messages.SelectMany(static m => m.Contents)) Read(content);
        return last;

        void Read(object? value)
        {
            switch (value)
            {
                case TextContent text: Scan(text.Text); break;
                case FunctionResultContent result: Read(result.Result); break;
                case FunctionCallContent { Arguments: { } arguments }: foreach (var a in arguments.Values) Read(a); break;
                case AIContent or null: break;        // pictures have none
                case IEnumerable<AIContent> many: foreach (var one in many) Read(one); break;
                default: Scan(value.ToString() ?? ""); break;
            }
        }

        void Scan(string text)
        {
            foreach (var match in named.EnumerateMatches(text))
                if (int.TryParse(text.AsSpan(match.Index, match.Length).TrimStart("bcap-"), out var number) && number <= MostSeen) last = Math.Max(last, number);
        }
    }

    [GeneratedRegex(@"\bcap-\d{1,7}\b")] private static partial Regex Picture();
    [GeneratedRegex(@"(?<![\p{L}\d_])b\d{1,7}(?!\w)|(?<=\\[nrt])b\d{1,7}(?!\w)")] private static partial Regex Ref();
}

/// <summary>The highest ref number a session was shown.</summary>
[MiddlewareState(Persistent = true, Scope = StateScope.Session)]
internal sealed record BrowserRefState
{
    public int Last { get; init; }

    /// <summary>The same of its pictures.</summary>
    public int LastPicture { get; init; }
}
