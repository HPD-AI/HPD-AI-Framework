namespace HPD.Agent.ToolHarness.Browser.Vocabulary;

/// <summary>What a browser is spoken to with.</summary>
internal enum BrowserProtocol
{
    /// <summary>Chrome DevTools Protocol: Chrome, Edge and other Chromium browsers.</summary>
    Cdp,
    /// <summary>WebDriver BiDi: Firefox.</summary>
    Bidi,
}

/// <summary>To whom a CDP command goes. BiDi has one session, and names the tab or frame in the parameters.</summary>
internal enum StepTarget { Tab, Frame, Browser }

/// <summary>One step of an action, as the vocabulary writes it.</summary>
internal abstract record Step
{
    /// <summary>Taken only when this is so; always when null.</summary>
    public StepCondition? If { get; init; }

    /// <summary>Taken once for each of these. Neighbours with the same one go round together: down, up, down, up.</summary>
    public StepRepeat? Repeat { get; init; }
}

/// <summary>A command of the protocol. <paramref name="Params"/> is filled in by <see cref="StepTemplate"/>.</summary>
internal sealed record SendStep(string Method, string Params, StepTarget To) : Step;

/// <summary>A function of our script in the page.</summary>
internal sealed record PageStep(PageFunction Function) : Step;

/// <summary>Something the harness does itself.</summary>
internal sealed record HarnessStep(HarnessWork Work) : Step;

/// <summary>Another action, as part of this one.</summary>
internal sealed record ActionStep(BrowserAction Action) : Step;

/// <summary>One way to do an action.</summary>
internal sealed record ActionRoute
{
    /// <summary>The elements it is for. Null: all that no other route is for.</summary>
    public string? Css { get; init; }

    /// <summary>It is done by this action, and has no steps.</summary>
    public BrowserAction? Uses { get; init; }

    public Step[] Cdp { get; init; } = [];
    public Step[] Bidi { get; init; } = [];

    public Step[] Steps(BrowserProtocol protocol) => protocol == BrowserProtocol.Cdp ? Cdp : Bidi;
}

internal sealed record ActionRule
{
    public required AccessClass Access { get; init; }
    public required ElementCheck[] Checks { get; init; }
    public required Proof Proof { get; init; }
    /// <summary>The state a proof of a state is about.</summary>
    public State? ProofState { get; init; }
    /// <summary>What is waited for afterwards.</summary>
    public WaitKind? Then { get; init; }
    public required ActionRoute[] Routes { get; init; }
}

/// <summary>An event of the protocol. With a field, only when that field has this value.</summary>
internal sealed record NativeEvent(string Method, bool FromBrowser, string? Field = null, string? Value = null);

/// <summary>Any of <paramref name="Events"/> ends the wait; any of <paramref name="Or"/> ends it too, and is told.</summary>
internal sealed record WaitRule(BrowserEvent[] Events, BrowserEvent[] Or, PageFunction? Function, TimeSpan Timeout, TimeSpan Quiet);

/// <summary>A key as CDP wants it (key, code, virtual key, the text it makes) and as BiDi does (one character).</summary>
internal sealed record NativeKey(string Key, string Code, int VirtualKey, char Bidi, string? Text);
