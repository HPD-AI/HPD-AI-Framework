using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

internal sealed partial class BrowserActor
{
    private async Task<StepAnswer> HandOverAsync(PageActor actor, HandOverStep step, CancellationToken cancellationToken)
    {
        if (options.HandOver is not { } ask) throw new BrowserException(Refusal.PolicyDenied, "Nobody is here who could do something on the page.") { Hint = "Say what you cannot do, and why." };
        // They have the whole browser of the conversation, and begin where the agent is.
        conversation.Current = actor.Tab;
        actor.Sent = true;
        var answer = await BrowserHandOver.RunAsync(conversation, step.Why, ask, cancellationToken).ConfigureAwait(false);
        actor.Sent = false;
        // The page may still be busy with the last thing they did.
        if (conversation.Current is { } now) await Actor(now).SettleAsync(new([new(now.Id)], now.Moves.Started, now.Moves.Documents, now.Moves.Places, now.Moves.Ended, now.Traffic.Sequence, new HashSet<string>(), System.Environment.TickCount64), cancellationToken).ConfigureAwait(false);
        System.Text.Json.JsonElement? said = answer.Text is { Length: > 0 } text ? Json(text) : null;
        if (answer.Done) return new() { Effect = Effects.Confirmed, Got = said };
        throw new StepFailed(new() { Effect = Effects.Unverifiable, Got = said, Error = new(Refusal.PolicyDenied.Token(), "The person could not do it, or did not want to.", "They may have done some of it: see what the page shows now.") });
    }
}
