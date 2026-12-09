namespace HPD.Agent.Channels;

/// <summary>Who answered a request, as channels report it on <see cref="ChannelOutput.RequestClosed"/>.</summary>
internal static class ChannelResponder
{
    /// <summary>
    /// The ID of whoever answered with <paramref name="response"/>: the responder the response names, else the
    /// <see cref="RespondInputEvent.ResponderId"/> stored with it. Null when it is not known.
    /// </summary>
    internal static string? Of(AgentEvent response) =>
        response is HPD.Events.IResponseEvent { ResponderId: { Length: > 0 } named }
            ? named
            : response.Labels?.GetValueOrDefault(RespondInputEvent.ResponderLabel);
}
