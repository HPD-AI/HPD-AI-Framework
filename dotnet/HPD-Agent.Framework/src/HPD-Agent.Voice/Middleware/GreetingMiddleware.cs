namespace HPD.Agent.Voice;

/// <summary>
/// Says the answering agent's <see cref="VoiceConfig.Greeting"/> when a call starts, before the caller is heard, with no
/// model call. <see cref="VoiceRuntimeExtensions.AddVoice"/> adds it; remove it with
/// <c>AgentRuntimeBuilder.RemoveMiddleware&lt;GreetingMiddleware&gt;()</c>, or replace it with
/// <c>ReplaceMiddleware&lt;GreetingMiddleware&gt;(...)</c> for a greeting with logic.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Each call is greeted, including a later call from the same caller on a persisted channel.</item>
/// <item>A call that joins a thread already holding messages (<see cref="CallStartedContext.ContinuesConversation"/>) is not
/// greeted: the caller is continuing that conversation.</item>
/// <item>A call that starts within <see cref="VoiceConfig.GreetingRedialWindow"/> of the caller's last call ending is not
/// greeted again (a dropped call redialled). The time comes from this process's memory, so after a restart the first call
/// is greeted.</item>
/// <item>The greeting is written to the conversation as an assistant message (<see cref="CallStartedContext.SayAsync"/>),
/// so the model does not greet again. It is spoken like a reply: a caller who talks over it cuts it short, and history
/// keeps what they heard.</item>
/// <item>Agent level only: there is no run when a call starts.</item>
/// </list>
/// </remarks>
public sealed class GreetingMiddleware : IVoiceCallMiddleware
{
    /// <inheritdoc />
    public async Task OnCallStartedAsync(CallStartedContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ContinuesConversation || !ShouldGreet(context.Voice, context.SinceLastCall))
            return;
        await context.SayAsync(context.Voice.Greeting!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether a call is greeted: a greeting is set and the caller did not just hang up.</summary>
    internal static bool ShouldGreet(VoiceConfig voice, TimeSpan? sinceLastCall) =>
        !string.IsNullOrWhiteSpace(voice.Greeting) &&
        (sinceLastCall is not { } since || since >= voice.GreetingRedialWindow);
}
