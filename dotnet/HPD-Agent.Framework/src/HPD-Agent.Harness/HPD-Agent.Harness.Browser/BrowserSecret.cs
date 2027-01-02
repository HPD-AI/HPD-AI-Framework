using System.Collections.Immutable;
using HPD.Agent.Secrets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>A secret that an agent can put into a field by its name, without ever seeing its value.</summary>
/// <param name="Name">What the agent calls it, e.g. <c>shop</c>.</param>
/// <param name="Key">Its key for the runtime's <see cref="ISecretResolver"/>, e.g. <c>shop:Password</c>.</param>
/// <param name="Sites">
/// Where it may go: <c>shop.example</c> is that host alone and over https, <c>*.shop.example</c> what is below it, and a whole beginning such as <c>http://localhost:5000</c> just that.
/// </param>
/// <param name="Code">The secret is the key of an authenticator, and the code it gives now is put in.</param>
[SettingsJson]
public sealed record BrowserSecret(string Name, string Key, IReadOnlyList<string> Sites, bool Code = false)
{
    /// <summary>Whether it may go to a page with this address.</summary>
    internal bool FitsAt(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var at) && at.Scheme is "http" or "https" && at.UserInfo.Length == 0 && Sites.Any(site =>
            site.Contains("://", StringComparison.Ordinal) ? Uri.TryCreate(site, UriKind.Absolute, out var whole) && whole.GetLeftPart(UriPartial.Authority).Equals(at.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            : at.Scheme == "https" && (site.StartsWith("*.", StringComparison.Ordinal) ? at.Authority.EndsWith(site[1..], StringComparison.OrdinalIgnoreCase) : at.Authority.Equals(site, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Why it cannot be meant so; null when it can.</summary>
    internal string? Wrong() => string.IsNullOrWhiteSpace(Name) ? "A secret has no name."
        : string.IsNullOrWhiteSpace(Key) ? $"The secret '{Name}' has no key."
        : Sites is not { Count: > 0 } ? $"The secret '{Name}' names no site."
        : Sites.FirstOrDefault(static s => string.IsNullOrWhiteSpace(s) || s.StartsWith("*.", StringComparison.Ordinal) && !s[2..].Contains('.', StringComparison.Ordinal) || s.LastIndexOf('*') > 0 || s == "*"
            || s.Contains("://", StringComparison.Ordinal) && !(Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") || !s.Contains("://", StringComparison.Ordinal) && s.Contains('/', StringComparison.Ordinal)) is { } site
            ? $"The secret '{Name}' names '{site}', which is no site." : null;
}

/// <summary>The secrets an agent was given, with who knows their values.</summary>
internal sealed class BrowserSecrets(ImmutableArray<BrowserSecret> all, ISecretResolver? resolver, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public IEnumerable<string> At(string? address) => all.Where(s => s.FitsAt(address)).Select(static s => s.Name);

    /// <exception cref="BrowserException">There is none of this name.</exception>
    public BrowserSecret Named(string name) => all.FirstOrDefault(s => s.Name == name)
        ?? throw new BrowserException(Refusal.SecretNotFound, $"There is no secret \"{name}\".") { Hint = all.Length == 0 ? "None was given to you." : $"There are {string.Join(", ", all.Select(static s => $"\"{s.Name}\" for {string.Join(" and ", s.Sites)}"))}." };

    public async Task<string> ValueAsync(BrowserSecret secret, CancellationToken cancellationToken)
    {
        var found = resolver is null ? null : await resolver.ResolveAsync(secret.Key, cancellationToken).ConfigureAwait(false);
        if (found is not { Value: { Length: > 0 } value }) throw new BrowserException(Refusal.SecretNotFound, $"The secret \"{secret.Name}\" has no value here.") { Hint = "Only who runs this agent can change that." };
        if (!secret.Code) return value;
        try
        {
            var code = new OneTimeCode(value);
            // One that ends while it is typed is of no use.
            if (code.Left(_clock.GetUtcNow()) is var left && left < TimeSpan.FromSeconds(3)) await Task.Delay(left + TimeSpan.FromMilliseconds(100), _clock, cancellationToken).ConfigureAwait(false);
            return code.At(_clock.GetUtcNow());
        }
        // Without its words: they can have the key in them.
        catch (FormatException) { throw new BrowserException(Refusal.SecretNotFound, $"The secret \"{secret.Name}\" is no key of an authenticator.") { Hint = "Only who runs this agent can change that." }; }
    }
}
