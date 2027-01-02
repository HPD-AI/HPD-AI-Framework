using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

internal sealed partial class BrowserActor
{
    private async Task<StepAnswer> SecretAsync(PageActor actor, PageFind thing, PageThing now, string name, bool strict, CancellationToken cancellationToken)
    {
        var secrets = options.Secrets ?? throw new BrowserException(Refusal.SecretNotFound, $"There is no secret \"{name}\".") { Hint = "None was given to you." };
        var secret = secrets.Named(name);
        if (now.Kind != "text") throw Cannot(now, "given a secret", "It goes into a field for text.");
        void Check(string? address)
        {
            if (!secret.FitsAt(address)) throw new BrowserException(Refusal.SecretNotFound, $"The secret \"{name}\" is not for {(Uri.TryCreate(address, UriKind.Absolute, out var at) && at.Host.Length > 0 ? at.GetLeftPart(UriPartial.Authority) : "this page")}.")
                { Hint = $"It is for {string.Join(" and ", secret.Sites)} alone. A page elsewhere that asks for it may be a false one." };
        }

        Check(await actor.AddressAsync(thing.Place, cancellationToken).ConfigureAwait(false));
        var value = await secrets.ValueAsync(secret, cancellationToken).ConfigureAwait(false);
        // Before the page can show it anywhere.
        conversation.Blanks.Add(name, value);
        // Once more when the field is open: then the keys go to this document or nowhere.
        var answer = await WriteAsync(actor, thing, value, strict, cancellationToken, Check).ConfigureAwait(false);
        // What a field holds is not said of a secret, in whatever form.
        return answer with { Got = null };
    }
}
