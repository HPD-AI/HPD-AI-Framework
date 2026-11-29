#nullable enable

namespace HPD.Media.Sip;

public sealed partial class SipInviteSession
{
    /// <summary>
    /// Runs the application's description handler in callback scopes of the session's executor
    /// (<see cref="SipSerialExecutor.RunCallbackAsync{TState, T}(Func{TState, CancellationToken, ValueTask{T}}, TState, CancellationToken)"/>):
    /// a task a handler method starts and leaves running, such as a re-INVITE after a key expiry, is not mistaken for
    /// executor work once the method returns.
    /// </summary>
    private sealed class ScopedDescriptionHandler(SipInviteSession session, ISipSessionDescriptionHandler inner) : ISipSessionDescriptionHandler
    {
        public IReadOnlyList<string> ContentTypes => inner.ContentTypes;

        private SipSerialExecutor Executor => session.set.Executor;

        public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) =>
            Executor.RunCallbackAsync(static (state, token) => state.inner.CreateOfferAsync(state.context, token), (inner, context), cancellationToken);

        public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken) =>
            Executor.RunCallbackAsync(static (state, token) => state.inner.AnswerAsync(state.offer, state.context, token), (inner, offer, context), cancellationToken);

        public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken) =>
            Executor.RunCallbackAsync(static (state, token) => state.inner.ApplyAnswerAsync(state.answer, state.context, token), (inner, answer, context), cancellationToken);

        public void OfferFailed(SipOfferContext context, SipResponse? response) =>
            Executor.RunCallback(static state => state.inner.OfferFailed(state.context, state.response), (inner, context, response));

        public void AnswerDiscarded(SipOfferContext context) =>
            Executor.RunCallback(static state => state.inner.AnswerDiscarded(state.context), (inner, context));
    }
}
