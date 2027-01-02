using System.Collections.Immutable;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>Settings of the browser harness. What a person is asked is no setting here: a policy decides it (<see cref="BrowserSendingPolicy"/>).</summary>
[AgentConfig(Section = "browser")]
public sealed partial record BrowserHarnessConfig
{
    /// <summary>
    /// What the agent may do, by class: <c>page</c> (use pages) and <c>capture</c> (pictures of them) from the start. Others are opened by naming them too: <c>scripts</c> runs code of the agent's in
    /// pages, which nobody can check and which can send data away; <c>files</c> lets it give pages files from its folders and save what they give. <c>browser</c> and <c>internals</c> reach beyond the agent's own tabs and cannot be opened.
    /// </summary>
    public partial ImmutableArray<string> Allow { get; init; } = ["page", "capture"];

    /// <summary>Whether the agent also has BrowserObserve, for what an answer leaves out.</summary>
    public partial bool OfferObserve { get; init; } = true;

    /// <summary>Whether the agent also has BrowserCapture. A model that is known to take no pictures is not offered it, and gets none.</summary>
    public partial bool OfferCapture { get; init; } = true;

    /// <summary>
    /// The name of a login that is kept between conversations: cookies and what sites store in the browser, in the host's <see cref="HPD.Agent.Secrets.ISecretStore"/>. Who has them is signed in, so give each
    /// person their own name. Without one each conversation signs in again. Not kept are larger stores of a site (IndexedDB) and cookies that hang on another site.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial string? Login { get; init; }

    /// <summary>
    /// Passwords and codes that the agent can fill in by their names, each only on its sites. The values come from the runtime's secrets, and are taken out of every text the agent or a person is given.
    /// They still stand on the page: an agent that is also allowed scripts or raw commands could read them there, and a picture shows what the page shows.
    /// </summary>
    public partial ImmutableArray<BrowserSecret> Secrets { get; init; } = [];

    /// <summary>
    /// Where what is downloaded is saved, as a path in the agent's folders. It needs <c>files</c> in <see cref="Allow"/>, and an agent that may write there. Nothing is written over.
    /// </summary>
    public partial string Downloads { get; init; } = "downloads";

    /// <summary>
    /// Whether the agent can give its page to a person, for a captcha or a second factor. Only for a host that answers <see cref="BrowserHandOverRequestEvent"/> and shows the page: without one the agent would wait for nobody.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool OfferHandOver { get; init; }

    /// <summary>How many pictures stay in what the model is sent: from this many up to twice as many less one, then the oldest are left out in one step.</summary>
    public partial int KeepScreenshots { get; init; } = 10;

    /// <summary>What is open, or why the settings say nothing that holds. One that names nothing known never means that all is allowed.</summary>
    internal (Func<AccessClass, bool> Allowed, BrowserError? Error) Opened()
    {
        static (Func<AccessClass, bool>, BrowserError?) Wrong(string what, string hint) => (static _ => false, new("invalid_settings", what, hint));
        if (KeepScreenshots <= 0) return Wrong($"browser.keepScreenshots is {KeepScreenshots}.", "It must be positive.");
        if (!Secrets.IsDefaultOrEmpty)
        {
            if (Secrets.Select(static s => s.Wrong()).FirstOrDefault(static w => w is not null) is { } wrong) return Wrong(wrong, "See browser.secrets.");
            if (Secrets.GroupBy(static s => s.Name, StringComparer.Ordinal).FirstOrDefault(static g => g.Count() > 1) is { } twice) return Wrong($"There are two secrets '{twice.Key}'.", "See browser.secrets.");
        }
        HashSet<AccessClass> open = [];
        foreach (var name in Allow.IsDefault ? [] : Allow)
        {
            var known = Enum.GetValues<AccessClass>().Where(static c => c is not (AccessClass.Browser or AccessClass.Internals)).ToArray();
            if (known.Where(c => c.Token() == name).Select(static c => (AccessClass?)c).FirstOrDefault() is not { } one) return Wrong($"browser.allow names '{name}', which cannot be opened.", $"These can: {string.Join(", ", known.Select(static c => c.Token()))}.");
            open.Add(one);
        }
        return (open.Contains, null);
    }

    /// <summary>The harness's settings in an agent's definition; null when it does not have the harness.</summary>
    internal static BrowserHarnessConfig? In(AgentConfig? config) =>
        config?.ToolHarnesses.FirstOrDefault(static r => r.Name == Identity) is not { } reference ? null : reference.Config is { } json ? Settings.FromJson<BrowserHarnessConfig>(json, "browser") : new();

    private static readonly string Identity = $"{typeof(BrowserToolHarness).Assembly.GetName().Name}:{typeof(BrowserToolHarness).Namespace}:{nameof(BrowserToolHarness)}";
}
