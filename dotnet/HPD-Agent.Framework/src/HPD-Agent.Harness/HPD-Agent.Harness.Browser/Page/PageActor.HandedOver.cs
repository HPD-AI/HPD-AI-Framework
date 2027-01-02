using System.Text;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What a person's own hand does: nothing is checked, as they see the page.</summary>
internal sealed partial class PageActor
{
    public Task PointerAsync(BrowserPointer what, double x, double y, string button, int count, CancellationToken cancellationToken)
    {
        var number = button switch { "left" => 0, "middle" => 1, _ => 2 };
        if (Protocol == BrowserProtocol.Cdp)
            return GoesAsync("Input.dispatchMouseEvent", new()
            {
                ["type"] = what switch { BrowserPointer.Move => "mouseMoved", BrowserPointer.Down => "mousePressed", _ => "mouseReleased" }, ["x"] = x, ["y"] = y,
                // While a button is down, a move says so, or nothing is dragged.
                ["button"] = what == BrowserPointer.Move ? Tab.Pressed ?? "none" : button, ["buttons"] = (what == BrowserPointer.Move ? Tab.Pressed : what == BrowserPointer.Down ? button : null) switch { "left" => 1, "right" => 2, "middle" => 4, _ => 0 },
                ["clickCount"] = what == BrowserPointer.Move ? 0 : count,
            });
        var actions = new JsonArray(new JsonObject { ["type"] = "pointerMove", ["x"] = (int)x, ["y"] = (int)y });
        if (what != BrowserPointer.Move) actions.Add(new JsonObject { ["type"] = what == BrowserPointer.Down ? "pointerDown" : "pointerUp", ["button"] = number });
        return GoesAsync("input.performActions", new() { ["context"] = Tab.Id, ["actions"] = new JsonArray(new JsonObject { ["type"] = "pointer", ["id"] = "mouse", ["actions"] = actions }) });

        async Task GoesAsync(string method, JsonObject with)
        {
            if (what != BrowserPointer.Move) Tab.Pressed = what == BrowserPointer.Down ? button : null;
            // A press that opens a window of the browser's is not answered before that is.
            var answer = Hub.Client.SendAsync(method, Encoding.UTF8.GetBytes(with.ToJsonString()), Protocol == BrowserProtocol.Cdp ? Tab.Session : null, cancellationToken: cancellationToken);
            if (await Task.WhenAny(answer, Tab.Dialog).ConfigureAwait(false) == answer) await answer.ConfigureAwait(false);
            else _ = answer.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public async Task<bool> TheirsAsync(CancellationToken cancellationToken) =>
        await KeyboardAsync(cancellationToken).ConfigureAwait(false) is { } has && (await SayAsync(has.Place, "theirs", [], cancellationToken).ConfigureAwait(false)).GetProperty("theirs").GetBoolean();

    public async Task LettersAsync(string text, CancellationToken cancellationToken)
    {
        foreach (var (line, i) in text.ReplaceLineEndings("\n").Split('\n').Select(static (l, i) => (l, i)))
        {
            if (i > 0) await ChordAsync(Whole, KeyChord.Parse("enter"), false, cancellationToken).ConfigureAwait(false);
            if (line.Length == 0) continue;
            var values = Input(Whole);
            values["text"] = line;
            await RunInputAsync(BrowserAction.Type, values, KeyModifiers.None, cancellationToken).ConfigureAwait(false);
        }
    }
}
