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

    /// <summary>Whether the thread still shows this answer whole. One that was shortened has lost what it showed of a page.</summary>
    public bool Stands(string call) => _whole.Contains(call);

    public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var saved = context.GetMiddlewareState<BrowserRefState>()?.Last ?? 0;
        var last = Math.Max(saved, LastIn(context.Messages));
        From = last + 1;
        // Ours ends as JSON does; what was cut ends somewhere.
        _whole = [.. context.Messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().Where(static r => r.Result?.ToString()?.TrimEnd().EndsWith('}') == true).Select(static r => r.CallId)];
        if (last > saved) context.UpdateMiddlewareState<BrowserRefState>(_ => new() { Last = last });
        return Task.CompletedTask;
    }

    /// <summary>The highest number of a ref in what these messages say.</summary>
    internal static int LastIn(IEnumerable<ChatMessage> messages)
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
            foreach (var match in Ref().EnumerateMatches(text))
                if (int.TryParse(text.AsSpan(match.Index + 1, match.Length - 1), out var number) && number <= MostSeen) last = Math.Max(last, number);
        }
    }

    [GeneratedRegex(@"(?<![\p{L}\d_])b\d{1,7}(?!\w)|(?<=\\[nrt])b\d{1,7}(?!\w)")] private static partial Regex Ref();
}

/// <summary>The highest ref number a session was shown.</summary>
[MiddlewareState(Persistent = true, Scope = StateScope.Session)]
internal sealed record BrowserRefState
{
    public int Last { get; init; }
}
