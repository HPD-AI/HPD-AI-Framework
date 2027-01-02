namespace HPD.Agent.ToolHarness.Browser;

/// <summary>What <c>BrowserCapture</c> answers, beside the picture.</summary>
public sealed record BrowserCaptureResult
{
    public required bool Ok { get; init; }
    public BrowserError? Error { get; init; }
    public PageState? Page { get; init; }
    /// <summary>The picture's name and size. When nothing looks different from an earlier one, that one, and no picture comes.</summary>
    public Picture? Got { get; init; }
    public IReadOnlyList<Note>? Notes { get; init; }
}
