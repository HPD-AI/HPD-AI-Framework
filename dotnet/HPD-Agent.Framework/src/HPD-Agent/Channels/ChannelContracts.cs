using Microsoft.Extensions.AI;

namespace HPD.Agent.Channels;

/// <summary>
/// A conversation's identity on its platform, such as <c>("slack", "T123/C123/1712.55")</c> or
/// <c>("call", "lk:support:user-9")</c>. It is the platform's own key, never an HPD thread ID.
/// </summary>
/// <param name="Kind">The platform or route, such as <c>slack</c> or <c>call</c>.</param>
/// <param name="Value">The conversation's key on that platform.</param>
public readonly record struct ChannelKey
{
    /// <summary>Creates a channel key.</summary>
    /// <exception cref="ArgumentException"><paramref name="kind"/> or <paramref name="value"/> is empty.</exception>
    public ChannelKey(string kind, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Kind = kind;
        Value = value;
    }

    /// <summary>The platform or route, such as <c>slack</c> or <c>call</c>.</summary>
    public string Kind { get; }

    /// <summary>The conversation's key on that platform.</summary>
    public string Value { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Kind}:{Value}";
}

/// <summary>Where a channel's conversation lives.</summary>
public abstract record ChannelScope
{
    private ChannelScope() { }

    /// <summary>
    /// The default: the session is the channel's conversation. Output and requests come from every thread of the
    /// session; input goes to the binding's thread.
    /// </summary>
    /// <param name="SessionId">The channel's session.</param>
    public sealed record Session(string SessionId) : ChannelScope
    {
        /// <inheritdoc />
        public override string SessionId { get; } = SessionId;
    }

    /// <summary>
    /// A channel attached to a thread an application owns. Output and requests come from the thread and its
    /// descendants; input always goes to the thread.
    /// </summary>
    /// <param name="Key">The attached thread.</param>
    public sealed record Thread(ThreadKey Key) : ChannelScope
    {
        /// <inheritdoc />
        public override string SessionId => Key.SessionId;
    }

    /// <summary>The session the scope's conversation lives in.</summary>
    public abstract string SessionId { get; }
}

/// <summary>
/// Who answers one input. Core has <see cref="Agent"/> and <see cref="None"/>; packages add kinds with an
/// <see cref="IChannelBindingHandler"/>. A binding is code, chosen on each send, and never stored.
/// </summary>
public abstract record ChannelBinding
{
    /// <summary>Lets packages define binding kinds.</summary>
    protected ChannelBinding() { }

    /// <summary>An agent answers on a thread of the channel's session, created if missing.</summary>
    /// <param name="AgentId">The agent that answers.</param>
    /// <param name="ThreadId">
    /// The conversation thread in session scope; null, the session's first thread. In thread scope the attached thread
    /// is used.
    /// </param>
    public sealed record Agent(string AgentId, string? ThreadId = null) : ChannelBinding;

    /// <summary>Nobody answers: the input is not run, for example while a call waits or plays a menu.</summary>
    public sealed record None : ChannelBinding;
}

/// <summary>Runs one input for a binding kind a package defines, such as a workflow.</summary>
/// <remarks>Registered through <see cref="AgentRuntimeFeatureContext.AddChannelBinding"/>.</remarks>
public interface IChannelBindingHandler
{
    /// <summary>Whether this handler runs <paramref name="binding"/>.</summary>
    bool CanHandle(ChannelBinding binding);

    /// <summary>
    /// The thread of the channel's session that <paramref name="binding"/> answers on: where its replies are written,
    /// and where output sent without an input goes. Null answers on the session's first thread.
    /// </summary>
    string? GetThreadId(ChannelBinding binding);

    /// <summary>Runs the input as the channel's run and reports how it was admitted.</summary>
    ValueTask<AgentAdmission> SendAsync(
        ChannelBinding binding,
        ChannelSendContext context,
        CancellationToken cancellationToken);
}

/// <summary>What a binding handler needs to run one input as the channel's run.</summary>
public sealed class ChannelSendContext
{
    private readonly AgentChannel _channel;

    internal ChannelSendContext(AgentChannel channel, ChannelInput input, AgentRunOptions runOptions, string threadId)
    {
        _channel = channel;
        Input = input;
        RunOptions = runOptions;
        ThreadId = threadId;
    }

    /// <summary>The channel's session; threads and runs the handler creates go in it.</summary>
    public string SessionId => _channel.Scope.SessionId;

    /// <summary>
    /// The thread the input answers on: the binding's thread, the session's first thread when it names none, or the
    /// attached thread in thread scope.
    /// </summary>
    public string ThreadId { get; }

    /// <summary>The input to run.</summary>
    public ChannelInput Input { get; }

    /// <summary>What the run does when its thread is busy; null uses the answering agent's default.</summary>
    public AgentBusyBehavior? WhenBusy => RunOptions.WhenBusy;

    /// <summary>
    /// The options of the channel's run: <see cref="WhenBusy"/>, the channel's labels, and the channel the run answers.
    /// <see cref="RunAsync"/> applies them.
    /// </summary>
    public AgentRunOptions RunOptions { get; }

    /// <summary>
    /// Runs <paramref name="input"/> as the channel's run, as an agent binding's input is run: with
    /// <see cref="RunOptions"/>, on a thread of the channel's session created when it is missing, and tracked by the
    /// channel, so <see cref="AgentChannel.CloseAsync"/> can cancel it. Returns as soon as the input is admitted; the
    /// admitted run outlives the send.
    /// </summary>
    /// <remarks>
    /// An input the runtime refuses, such as one whose <see cref="ChannelInput.MessageId"/> the thread already holds,
    /// throws to the channel's caller and leaves the channel open; any other exception of the handler ends the channel.
    /// </remarks>
    /// <param name="input">The input; its <see cref="AgentInputEvent.SessionId"/> is <see cref="SessionId"/>.</param>
    /// <param name="cancellationToken">Withdraws the input while it waits to be admitted.</param>
    /// <exception cref="ArgumentException">
    /// The input names no thread, another session, or, for a channel attached to a thread, another thread.
    /// </exception>
    public ValueTask<AgentAdmission> RunAsync(AgentInputEvent input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return _channel.RunAsync(this, input, cancellationToken);
    }

    /// <summary>The exception a run of this send was refused with, which the channel throws without ending.</summary>
    internal Exception? Refusal { get; set; }
}

/// <summary>What a <see cref="ChannelOptions.Route"/> function decides from.</summary>
/// <param name="Key">The channel's key.</param>
/// <param name="Scope">The channel's scope.</param>
/// <param name="Input">The input being sent; null when output is sent without one, such as a greeting.</param>
public sealed record ChannelRouteContext(ChannelKey Key, ChannelScope Scope, ChannelInput? Input);

/// <summary>Who would answer, and on which thread, without sending anything.</summary>
/// <param name="Binding">The binding chosen.</param>
/// <param name="Thread">The conversation thread the binding answers on.</param>
public sealed record ChannelResolution(ChannelBinding Binding, ThreadKey Thread);

/// <summary>
/// How a channel opens and who answers its inputs. <see cref="Session"/> applies only on a key's first open, when the
/// key is stored; <see cref="Binding"/>, <see cref="Route"/> and <see cref="WhenBusy"/> apply on every send;
/// <see cref="Persist"/> applies when the channel closes.
/// </summary>
/// <remarks>
/// <para>
/// Options are never stored. An open channel keeps the options it was opened with until it closes; the next open of
/// its key uses the options passed to that open. The shared middleware's <c>OnChannelOpenedAsync</c> runs once per
/// key, when the open that stores the key creates its record.
/// </para>
/// <para>
/// To move existing conversations: who answers is not stored, so a changed <see cref="Binding"/> or
/// <see cref="Route"/> answers an existing conversation from the next open of its key, and a <see cref="Route"/>
/// whose lookup changes re-routes an open channel at once. A key's session is stored, so a changed
/// <see cref="Session"/> does not move it. To give a key a new session, or run <c>OnChannelOpenedAsync</c> for it
/// again, close its channel and remove the key with <see cref="IChannelStore.RemoveAsync"/> on
/// <see cref="AgentRuntime.ChannelStore"/>, which also removes its aliases and checkpoint. The next open chooses its
/// session again; the old session is kept.
/// </para>
/// </remarks>
public sealed record ChannelOptions
{
    /// <summary>
    /// Who answers each input, read on every send. Null, with no <see cref="Route"/>: the runtime's default agent on
    /// thread <c>main</c>. A changed binding answers an existing conversation from the next open of its key.
    /// </summary>
    public ChannelBinding? Binding { get; init; }

    /// <summary>
    /// Chooses who answers on every send, and for output sent without an input, instead of <see cref="Binding"/>:
    /// routing by lookup. It runs that often, so cache a slow lookup; a lookup that changes re-routes an open channel
    /// at once. Return <see cref="ChannelBinding.None"/>, never null, for an input nobody answers.
    /// </summary>
    public Func<ChannelRouteContext, ValueTask<ChannelBinding>>? Route { get; init; }

    /// <summary>
    /// The session for a key's first open only, when the key is stored, such as the session of a caller's earlier
    /// calls. Null, or a function that returns null: a new session. Later opens, also after a restart, reuse the stored
    /// session; to choose again, remove the key (see the remarks). <c>AttachAsync</c> does not use it: it stores the
    /// thread it is given.
    /// </summary>
    public Func<ChannelKey, ValueTask<string?>>? Session { get; init; }

    /// <summary>
    /// What an input does when its thread is busy, read on every send; <see cref="ChannelInput.WhenBusy"/> overrides it
    /// for one input. Null uses the answering agent's default.
    /// </summary>
    public AgentBusyBehavior? WhenBusy { get; init; }

    /// <summary>
    /// What closing the channel, or a fault that ends it, does to the key's entry. True (the default) keeps it, so the
    /// conversation continues later in the same session. False removes the key with its aliases and checkpoint, so the
    /// next open starts a new session and runs <c>OnChannelOpenedAsync</c> again.
    /// </summary>
    public bool Persist { get; init; } = true;
}

/// <summary>Who sent an input.</summary>
/// <param name="Id">The sender's platform ID, stored on the user message as its author ID.</param>
/// <param name="DisplayName">The sender's display name, stored on the user message as its author name.</param>
/// <param name="Claims">Facts the adapter vouches for, such as <c>verified</c>. Not stored: known only while the channel is open.</param>
public sealed record ChannelParticipant(
    string Id,
    string? DisplayName = null,
    IReadOnlyDictionary<string, string>? Claims = null);

/// <summary>One input sent to a channel.</summary>
public sealed record ChannelInput
{
    /// <summary>Who sent it.</summary>
    public required ChannelParticipant Sender { get; init; }

    /// <summary>The message text.</summary>
    public string? Text { get; init; }

    /// <summary>Attachments and other content, already downloaded by the adapter.</summary>
    public IReadOnlyList<AIContent> Contents { get; init; } = [];

    /// <summary>A key that makes resending the same input safe; a repeat is admitted as a duplicate.</summary>
    public string? ClientInputId { get; init; }

    /// <summary>The user message's ID, for an adapter that shows the message before it is admitted.</summary>
    public string? MessageId { get; init; }

    /// <summary>What this input does when its thread is busy, instead of <see cref="ChannelOptions.WhenBusy"/>.</summary>
    public AgentBusyBehavior? WhenBusy { get; init; }

    /// <summary>
    /// The user message the input becomes in the conversation's history: <see cref="Text"/>, then
    /// <see cref="Contents"/>, with <see cref="MessageId"/>, and the sender as its author ID and author name. A new
    /// message on each call.
    /// </summary>
    public ChatMessage ToUserMessage()
    {
        List<AIContent> contents = [];
        if (Text is not null)
            contents.Add(new TextContent(Text));
        contents.AddRange(Contents);
        return new ChatMessage(ChatRole.User, contents)
        {
            AuthorName = Sender.DisplayName,
            MessageId = MessageId
        }.WithAuthorId(Sender.Id);
    }
}

/// <summary>A channel reader's saved position and the adapter's own small state.</summary>
/// <param name="Cursor">The position after the last output the adapter handled.</param>
/// <param name="AdapterState">One opaque string the adapter keeps, such as the platform message it is editing.</param>
public sealed record ChannelCheckpoint(ThreadSetCursor Cursor, string? AdapterState = null);
