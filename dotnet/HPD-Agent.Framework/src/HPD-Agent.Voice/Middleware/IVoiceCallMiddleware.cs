using HPD.Agent.Middleware;

namespace HPD.Agent.Voice;

/// <summary>
/// Hooks for the start and end of each call. Register an implementation like any shared middleware, with
/// <see cref="AgentRuntimeBuilder.WithMiddleware"/>; voice finds the shared middleware that implement it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="OnCallStartedAsync"/> runs for each call before the caller is heard; on a channel this call opened,
/// after <c>OnChannelOpenedAsync</c>. Caller speech that ends meanwhile waits, up to
/// <see cref="VoiceOptions.CallStartedTimeout"/>.</item>
/// <item><see cref="OnCallEndedAsync"/> runs after the call is gone, once for each call whose start hooks ran.</item>
/// <item>Middleware run in the order they were added for a start and in reverse for an end.</item>
/// <item>A hook that throws is given to <c>OnErrorAsync</c> with <see cref="ErrorSource.Channel"/>; the call goes on.</item>
/// </list>
/// </remarks>
public interface IVoiceCallMiddleware : IAgentMiddleware
{
    /// <summary>Runs when a call starts, before the caller is heard.</summary>
    Task OnCallStartedAsync(CallStartedContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Runs after a call ended. Slow post-call work belongs in a job it starts.</summary>
    Task OnCallEndedAsync(CallEndedContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
