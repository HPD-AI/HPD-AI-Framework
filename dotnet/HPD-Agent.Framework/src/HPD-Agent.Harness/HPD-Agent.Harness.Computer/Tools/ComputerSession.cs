using HPD.Agent.ToolHarness.Computer.Remote;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What the computer tools keep for one sandbox session: the helper's connection, the refs handed to the model, and the
/// gate that keeps one call's input from interleaving with another's. One per sandbox session, held by
/// <see cref="ComputerDesktops"/> for as long as the helper runs.
/// </summary>
public sealed class ComputerSession
{
    internal ComputerSession(RemoteDesktop desktop) => Desktop = desktop;

    /// <summary>The desktop's accessibility, input and capture, through the helper.</summary>
    public RemoteDesktop Desktop { get; }

    /// <summary>The short refs (<c>w1</c>, <c>e12</c>) the model sees, mapped to the identities behind them.</summary>
    internal RefTable Refs { get; } = new();

    /// <summary>Held for the whole of one call that sends input: a batch of steps runs without another call's input in between.</summary>
    internal SemaphoreSlim Input { get; } = new(1, 1);
}
