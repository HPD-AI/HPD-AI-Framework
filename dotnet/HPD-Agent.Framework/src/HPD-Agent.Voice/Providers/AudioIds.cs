namespace HPD.Agent.Voice.Providers;

/// <summary>
/// Identifies one audio session: the conversation-scoped span in which audio flows
/// between a caller and an agent.
/// </summary>
/// <param name="Value">The opaque identifier text.</param>
public readonly record struct AudioSessionId(string Value)
{
    /// <summary>Returns the identifier text.</summary>
    public override string ToString() => Value;
}

/// <summary>
/// Identifies one output flow: a single stream of synthesized speech played back
/// for a response.
/// </summary>
/// <param name="Value">The opaque identifier text.</param>
public readonly record struct OutputFlowId(string Value)
{
    /// <summary>Returns the identifier text.</summary>
    public override string ToString() => Value;
}

/// <summary>
/// Identifies the agent response whose text is being spoken.
/// </summary>
/// <param name="Value">The opaque identifier text.</param>
public readonly record struct ResponseId(string Value)
{
    /// <summary>Returns the identifier text.</summary>
    public override string ToString() => Value;
}
