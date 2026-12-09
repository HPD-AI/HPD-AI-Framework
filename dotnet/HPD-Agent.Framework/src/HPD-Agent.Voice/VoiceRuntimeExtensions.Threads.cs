using HPD.Audio.Calls;
using HPD.Audio.WebRTC;

namespace HPD.Agent.Voice;

// Calls on a thread an application owns (D21): the runtime method, and the WebRTC offer that leads to it.
public static partial class VoiceRuntimeExtensions
{
    /// <summary>
    /// Runs <paramref name="call"/> on the runtime until it ends, on a thread the application owns: the call continues
    /// that thread's history, as a text turn on it would. The handler for a call host you own when the request that
    /// started the call names the thread, as <c>POST /sessions/{s}/threads/{t}/voice</c> does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call gets a channel of its own, keyed <c>("call", callId)</c> and attached to <paramref name="thread"/>
    /// (<see cref="Channels.IAgentChannels.AttachAsync"/>), with <see cref="Channels.ChannelOptions.Persist"/> false: the
    /// channel leaves no key behind, and the thread keeps everything the call said. Every turn goes to the thread,
    /// whoever answers it, and the thread's observers (<see cref="AgentEventHierarchy.ThreadAndDescendants"/>) see the
    /// caller's transcript, the agent's text and requests, and the call's events.
    /// </para>
    /// <para>
    /// <paramref name="agentId"/> answers every turn of the call. Null chooses as for any call, once, when the call
    /// opens (decision D19): <see cref="VoiceOptions.Route"/>, which sees the call's key and the thread as its scope,
    /// else <see cref="VoiceOptions.Binding"/>'s agent, else the runtime's default agent. A thread has one open channel at a
    /// time, so a second call on a thread whose call is still live is refused.
    /// </para>
    /// </remarks>
    /// <param name="runtime">The runtime whose agents answer.</param>
    /// <param name="call">A connected call.</param>
    /// <param name="thread">The thread the call joins; its session and the thread must exist.</param>
    /// <param name="agentId">The agent that answers; null to choose as for any call.</param>
    /// <param name="cancellationToken">The call host's token, cancelled when the call ends.</param>
    /// <exception cref="InvalidOperationException">
    /// The thread does not exist; no agent was named and none is chosen; or a channel, such as another call's, is open
    /// on the thread. The call is not answered: the call host ends it.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The runtime does not know <paramref name="agentId"/>.</exception>
    public static async Task AnswerCallAsync(
        this AgentRuntime runtime,
        AudioCall call,
        ThreadKey thread,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(call);
        var target = Target(thread, agentId);
        var feature = await runtime.GetOrAddFeatureAsync(() => new VoiceFeature(), cancellationToken).ConfigureAwait(false);
        await feature.AnswerOnThreadAsync(call, target, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers a browser's offer with a call that joins <paramref name="thread"/>, as
    /// <see cref="AnswerCallAsync(AgentRuntime, AudioCall, ThreadKey, string?, CancellationToken)"/> runs it, or
    /// renegotiates a call. <c>POST /sessions/{s}/threads/{t}/voice</c> is this over HTTP.
    /// </summary>
    /// <remarks>
    /// The thread and agent are checked before the offer is answered, so a refusal reaches the browser. An offer that
    /// names its call (<see cref="WebRtcOfferRequest.PcId"/>) without a restart renegotiates that call, which stays
    /// where it is. A restart ends the call and starts a new one on <paramref name="thread"/>.
    /// </remarks>
    /// <param name="runtime">The runtime whose agents answer.</param>
    /// <param name="request">The browser's offer.</param>
    /// <param name="caller">The caller, as the application identified it from the request; null when it knows none.</param>
    /// <param name="thread">The thread the call joins.</param>
    /// <param name="agentId">The agent that answers; null to choose as for any call.</param>
    /// <param name="endpoint">
    /// The WebRTC endpoint that takes the offer: null for the runtime's own route (<c>runtime.WebRtcCalls</c>), or an
    /// endpoint on a call host you own.
    /// </param>
    /// <param name="cancellationToken">Cancels answering.</param>
    /// <returns>The answer, with the call's id.</returns>
    /// <exception cref="AudioCallException">
    /// The session, thread or agent does not exist (<see cref="AudioCallFailure.NotFound"/>); no agent was named and
    /// none is chosen (<see cref="AudioCallFailure.InvalidRequest"/>); a channel, such as another call's, is open on
    /// the thread (<see cref="AudioCallFailure.InvalidState"/>); or the endpoint refused the offer.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="endpoint"/> is null and the runtime has no WebRTC route.
    /// </exception>
    public static async Task<WebRtcOfferResponse> AnswerWebRtcOfferAsync(
        this AgentRuntime runtime,
        WebRtcOfferRequest request,
        AudioCallParty? caller,
        ThreadKey thread,
        string? agentId = null,
        WebRtcAudioCallEndpoint? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(request);
        endpoint ??= runtime.WebRtcCalls;
        var target = Target(thread, agentId);
        if (request.PcId is not null && request.RestartPc != true)
            return await endpoint.HandleOfferAsync(request, caller, cancellationToken).ConfigureAwait(false);

        var feature = await runtime.GetOrAddFeatureAsync(() => new VoiceFeature(), cancellationToken).ConfigureAwait(false);
        if (await feature.CheckAsync(target, cancellationToken).ConfigureAwait(false) is { } problem)
            throw new AudioCallException(
                problem.Problem switch
                {
                    CallThreadProblem.ThreadNotFound or CallThreadProblem.AgentNotFound => AudioCallFailure.NotFound,
                    CallThreadProblem.InUse => AudioCallFailure.InvalidState,
                    _ => AudioCallFailure.InvalidRequest
                },
                problem.Message);
        return await endpoint.HandleOfferAsync(
                request,
                caller,
                (call, token) => feature.AnswerOnThreadAsync(call, target, token),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static CallThread Target(ThreadKey thread, string? agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        if (agentId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return new CallThread(thread, agentId);
    }
}
