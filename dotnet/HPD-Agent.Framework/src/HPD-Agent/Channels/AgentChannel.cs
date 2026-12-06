using Microsoft.Extensions.AI;

namespace HPD.Agent.Channels;

/// <summary>
/// One open conversation from outside the application, such as a platform thread or a call: it sends each input to
/// whoever answers it. Open one with <see cref="AgentRuntime.Channels"/>; the runtime owns it.
/// </summary>
/// <remarks>
/// <para>
/// A channel stores nothing in its session or threads. Its only stored data is its key's scope in
/// <see cref="AgentRuntime.ChannelStore"/>. Who answers is chosen on every send from
/// <see cref="ChannelOptions.Route"/> or <see cref="ChannelOptions.Binding"/>, and every run it starts carries the
/// <see cref="ChannelLabels"/>.
/// </para>
/// <para>
/// A channel keeps the options it was opened with until it closes. To change them, close it and open it again.
/// </para>
/// </remarks>
public sealed partial class AgentChannel : IAsyncDisposable
{
    private const string MainThreadId = "main";

    private readonly AgentChannels _owner;
    private readonly AgentRuntime _runtime;
    private readonly ChannelOptions _options;
    private readonly IReadOnlyDictionary<string, string> _labels;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _runsGate = new();
    private readonly HashSet<Task<AgentInputResult>> _runs = [];
    private readonly object _capabilitiesGate = new();
    private readonly Dictionary<Type, object> _capabilities = [];
    private TaskCompletionSource? _closing;

    internal AgentChannel(
        AgentChannels owner,
        AgentRuntime runtime,
        ChannelKey key,
        ChannelScope scope,
        ChannelOptions options)
    {
        _owner = owner;
        _runtime = runtime;
        _options = options;
        Key = key;
        Scope = scope;
        _labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ChannelLabels.Kind] = key.Kind,
            [ChannelLabels.Key] = key.ToString()
        };
        Context = new OwnContext(this);
    }

    /// <summary>The key the channel was opened with.</summary>
    public ChannelKey Key { get; }

    /// <summary>Where the channel's conversation lives: its session, or the thread it is attached to.</summary>
    public ChannelScope Scope { get; }

    /// <summary>
    /// The channel as tools and middleware see it, for code outside a run. Its <see cref="IChannelContext.Sender"/>
    /// is null.
    /// </summary>
    public IChannelContext Context { get; }

    /// <summary>Completes when the channel closes.</summary>
    public Task Completion => _completion.Task;

    /// <summary>The runs this channel started that have not ended yet.</summary>
    internal IReadOnlyList<Task<AgentInputResult>> Runs
    {
        get
        {
            lock (_runsGate)
                return _runs.ToArray();
        }
    }

    /// <summary>
    /// Sends one input to whoever answers it, and returns as soon as the input is admitted. The binding is chosen
    /// from <see cref="ChannelOptions.Route"/> or <see cref="ChannelOptions.Binding"/> (see <see cref="ResolveAsync"/>).
    /// An agent binding runs the input as a turn of that agent on the binding's thread of the channel's session,
    /// creating the thread when it is missing; <see cref="ChannelBinding.None"/> runs nothing and returns
    /// <see cref="AgentAdmission.NoExecution"/>; a package binding is run by its registered handler.
    /// </summary>
    /// <remarks>
    /// The sender is stored on the user message as its author ID and author name. What the input does when its
    /// thread is busy is <see cref="ChannelInput.WhenBusy"/>, else <see cref="ChannelOptions.WhenBusy"/>, else the
    /// answering agent's default.
    /// </remarks>
    /// <param name="input">The input.</param>
    /// <param name="cancellationToken">
    /// Withdraws the input while it waits to be admitted. Once admitted, the turn runs on whatever happens to the token.
    /// </param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public async ValueTask<AgentAdmission> SendAsync(ChannelInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Sender);
        if (input.Text is null && input.Contents.Count == 0)
            throw new ArgumentException("A channel input needs Text or Contents.", nameof(input));
        var resolution = await ResolveAsync(input, cancellationToken).ConfigureAwait(false);
        var whenBusy = input.WhenBusy ?? _options.WhenBusy;
        var runOptions = new AgentRunOptions
        {
            WhenBusy = whenBusy,
            Labels = _labels,
            Channel = new AgentRunChannel(Key, input.Sender)
        };
        return resolution.Binding switch
        {
            ChannelBinding.None => new AgentAdmission.NoExecution(),
            ChannelBinding.Agent agent => await SendToAgentAsync(agent.AgentId, resolution.Thread, input, runOptions, cancellationToken)
                .ConfigureAwait(false),
            var binding => await _owner.GetBindingHandler(binding)
                .SendAsync(binding, new ChannelSendContext(Scope.SessionId, input, whenBusy, runOptions), cancellationToken)
                .ConfigureAwait(false)
        };
    }

    /// <summary>
    /// Chooses who would answer <paramref name="input"/>, and on which thread, without sending it. It runs
    /// <see cref="ChannelOptions.Route"/> when set, else takes <see cref="ChannelOptions.Binding"/>, else the runtime's
    /// default agent on thread <c>main</c>. Nothing is stored, so the choice is made again on every call.
    /// </summary>
    /// <remarks>
    /// In session scope the thread is the agent binding's thread, <c>main</c> for <see cref="ChannelBinding.None"/>,
    /// and the handler's <see cref="IChannelBindingHandler.GetThreadId"/> for a package binding. In thread scope it is
    /// always the attached thread, and package bindings are refused.
    /// </remarks>
    /// <param name="input">The input to route; null for output sent without one, such as a greeting.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    /// <exception cref="InvalidOperationException">
    /// No binding was chosen and the runtime has no default agent; <see cref="ChannelOptions.Route"/> returned null; or
    /// no handler runs the package binding chosen.
    /// </exception>
    /// <exception cref="NotSupportedException">A package binding was chosen for a channel attached to a thread.</exception>
    public async ValueTask<ChannelResolution> ResolveAsync(ChannelInput? input, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        cancellationToken.ThrowIfCancellationRequested();
        var binding = await ChooseBindingAsync(input).ConfigureAwait(false);
        return new ChannelResolution(binding, new ThreadKey(Scope.SessionId, ThreadOf(binding)));
    }

    /// <summary>
    /// Writes <paramref name="text"/> to the channel's conversation as an assistant message, without a model call,
    /// such as a greeting. It goes to the thread <see cref="ResolveAsync"/> chooses with no input, written by the
    /// binding's agent (the default agent for other bindings), and waits behind any running turn. Readers get it as
    /// ordinary text. Returns when the message is committed.
    /// </summary>
    /// <remarks>Inside a run of this channel, use <c>context.Channel.SayAsync</c> instead: this waits for that run to end.</remarks>
    /// <param name="text">The text to write.</param>
    /// <param name="cancellationToken">Cancels waiting for the thread and writing.</param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public async ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var (thread, agentId) = await OutputTargetAsync(cancellationToken).ConfigureAwait(false);
        await _runtime.SayAsync(thread, text, OutputOptions(), agentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the text of an assistant message already written to the channel's conversation, such as the part of a
    /// spoken reply the caller actually heard. The model sees the new text on the next turn, and readers get
    /// <c>TextReplaced</c>. It waits behind any running turn and returns when the replacement is committed.
    /// </summary>
    /// <param name="messageId">The assistant message to replace, on the thread <see cref="ResolveAsync"/> chooses with no input.</param>
    /// <param name="text">The message's new text.</param>
    /// <param name="reason">Why it was replaced, such as <c>heard</c>; recorded on the event.</param>
    /// <param name="cancellationToken">Cancels waiting for the thread and writing.</param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    /// <exception cref="ThreadMessageNotFoundException">The conversation thread has no message <paramref name="messageId"/>.</exception>
    public async ValueTask ReplaceMessageAsync(
        string messageId,
        string text,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(text);
        var (thread, agentId) = await OutputTargetAsync(cancellationToken).ConfigureAwait(false);
        await _runtime.ReplaceMessageAsync(
                thread,
                messageId,
                new ChatMessage(ChatRole.Assistant, text),
                reason,
                OutputOptions(),
                agentId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a capability the channel's adapter provides, such as call control, for tools and middleware of the
    /// channel's runs: <see cref="IChannelContext.GetCapability{T}"/> returns it until the returned handle is disposed.
    /// </summary>
    /// <typeparam name="T">The type tools and middleware ask for.</typeparam>
    /// <param name="capability">The capability.</param>
    /// <returns>A handle that removes the capability when disposed.</returns>
    /// <exception cref="InvalidOperationException">The channel already has a capability of type <typeparamref name="T"/>.</exception>
    public IDisposable AddCapability<T>(T capability) where T : class
    {
        ArgumentNullException.ThrowIfNull(capability);
        lock (_capabilitiesGate)
        {
            if (!_capabilities.TryAdd(typeof(T), capability))
                throw new InvalidOperationException(
                    $"Channel '{Key}' already has a capability of type '{typeof(T).Name}'. Dispose the handle " +
                    "AddCapability returned for it before adding another.");
        }
        return new CapabilityHandle(this, typeof(T), capability);
    }

    /// <summary>The capability of type <typeparamref name="T"/>, or null when the channel has none.</summary>
    internal T? GetCapability<T>() where T : class
    {
        lock (_capabilitiesGate)
            return _capabilities.TryGetValue(typeof(T), out var capability) ? (T)capability : null;
    }

    /// <summary>
    /// Closes the channel: it leaves <see cref="IAgentChannels.Open"/>, refuses further sends, and
    /// <see cref="Completion"/> completes. Every <see cref="ReadOutputAsync"/> ends. Turns already running keep running. With
    /// <see cref="ChannelOptions.Persist"/> false the key is removed from the channel store, so the next open starts a
    /// new session. Closing again does nothing.
    /// </summary>
    /// <param name="reason">Why the channel closes, such as <c>call ended</c>.</param>
    public async ValueTask CloseAsync(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _closing, closing, null) is { } first)
        {
            await first.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            EndReads();
            await _owner.CloseAsync(this, removeKey: !_options.Persist).ConfigureAwait(false);
        }
        finally
        {
            closing.SetResult();
            _completion.TrySetResult();
        }
    }

    /// <summary>Closes the channel, as <see cref="CloseAsync"/> does.</summary>
    public ValueTask DisposeAsync() => CloseAsync("disposed");

    private async ValueTask<ChannelBinding> ChooseBindingAsync(ChannelInput? input)
    {
        if (_options.Route is { } route)
            return await route(new ChannelRouteContext(Key, Scope, input)).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"ChannelOptions.Route of channel '{Key}' returned null. Return a binding, or ChannelBinding.None " +
                    "for an input nobody answers.");
        if (_options.Binding is { } binding)
            return binding;
        return new ChannelBinding.Agent(_runtime.DefaultAgentId ?? throw new InvalidOperationException(
            $"Channel '{Key}' has no binding and the runtime has no default agent. Set ChannelOptions.Binding or " +
            "ChannelOptions.Route, or register a default agent with AgentRuntimeBuilder.AddAgent(id, config, isDefault: true)."));
    }

    private string ThreadOf(ChannelBinding binding)
    {
        if (Scope is ChannelScope.Thread attached)
        {
            return binding is ChannelBinding.Agent or ChannelBinding.None
                ? attached.Key.ThreadId
                : throw new NotSupportedException(
                    $"Channel '{Key}' is attached to thread '{attached.Key.ThreadId}', and package bindings such as " +
                    $"workflows are not supported for a channel attached to a thread (got '{binding.GetType().Name}'). " +
                    "Answer it with ChannelBinding.Agent, or open the channel in session scope with GetOrOpenAsync.");
        }

        return binding switch
        {
            ChannelBinding.Agent agent => string.IsNullOrWhiteSpace(agent.ThreadId)
                ? throw new InvalidOperationException(
                    $"The agent binding of channel '{Key}' names no thread. Leave ThreadId out to answer on 'main'.")
                : agent.ThreadId,
            ChannelBinding.None => MainThreadId,
            _ => _owner.GetBindingHandler(binding).GetThreadId(binding)
        };
    }

    private async ValueTask<AgentAdmission> SendToAgentAsync(
        string agentId,
        ThreadKey thread,
        ChannelInput input,
        AgentRunOptions runOptions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            throw new InvalidOperationException(
                $"The agent binding of channel '{Key}' names no agent. Name the agent that answers.");
        if (Scope is ChannelScope.Session)
            await EnsureThreadAsync(thread, cancellationToken).ConfigureAwait(false);

        List<AIContent> contents = [];
        if (input.Text is not null)
            contents.Add(new TextContent(input.Text));
        contents.AddRange(input.Contents);
        var message = new ChatMessage(ChatRole.User, contents)
        {
            AuthorName = input.Sender.DisplayName,
            MessageId = input.MessageId
        }.WithAuthorId(input.Sender.Id);

        // The caller's token withdraws the input only until it is admitted; the admitted turn outlives the send.
        var admission = new CancellationTokenSource();
        var run = _runtime.RunAsync(
            new UserMessagesInputEvent
            {
                Messages = [message],
                SessionId = thread.SessionId,
                ThreadId = thread.ThreadId,
                AgentId = agentId,
                ClientInputId = input.ClientInputId
            },
            runOptions,
            admission.Token);
        Track(run.Completion);
        using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), admission))
            return await run.Started.ConfigureAwait(false);
    }

    // Output sent without an input: the conversation thread and, for an agent binding, the agent that writes it.
    private async ValueTask<(ThreadKey Thread, string? AgentId)> OutputTargetAsync(CancellationToken cancellationToken)
    {
        var resolution = await ResolveAsync(null, cancellationToken).ConfigureAwait(false);
        var agentId = resolution.Binding is ChannelBinding.Agent agent ? agent.AgentId : null;
        if (Scope is ChannelScope.Session)
            await EnsureThreadAsync(resolution.Thread, cancellationToken).ConfigureAwait(false);
        return (resolution.Thread, agentId);
    }

    private AgentRunOptions OutputOptions() => new() { Labels = _labels, Channel = new AgentRunChannel(Key, null) };

    private async ValueTask EnsureThreadAsync(ThreadKey thread, CancellationToken cancellationToken)
    {
        if (await _runtime.SessionStore.GetThreadAsync(thread, cancellationToken).ConfigureAwait(false) is not null)
            return;
        try
        {
            await _runtime.CreateThreadAsync(thread.SessionId, thread.ThreadId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ThreadExistsException)
        {
            // Another send created it first.
        }
    }

    private void Track(Task<AgentInputResult> run)
    {
        lock (_runsGate)
            _runs.Add(run);
        _ = run.ContinueWith(
            static (ended, state) =>
            {
                var channel = (AgentChannel)state!;
                lock (channel._runsGate)
                    channel._runs.Remove(ended);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void RemoveCapability(Type type, object capability)
    {
        lock (_capabilitiesGate)
        {
            if (_capabilities.TryGetValue(type, out var current) && ReferenceEquals(current, capability))
                _capabilities.Remove(type);
        }
    }

    private sealed class CapabilityHandle(AgentChannel channel, Type type, object capability) : IDisposable
    {
        public void Dispose() => channel.RemoveCapability(type, capability);
    }

    // The channel's own view, outside any run: no sender.
    private sealed class OwnContext(AgentChannel channel) : IChannelContext
    {
        public ChannelKey Key => channel.Key;

        public ChannelScope Scope => channel.Scope;

        public ChannelParticipant? Sender => null;

        public T? GetCapability<T>() where T : class => channel.GetCapability<T>();

        public ValueTask SayAsync(string text, CancellationToken cancellationToken = default) =>
            channel.SayAsync(text, cancellationToken);
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closing) is not null)
            throw new ObjectDisposedException(
                nameof(AgentChannel),
                $"Channel '{Key}' is closed. Open it again with AgentRuntime.Channels.GetOrOpenAsync, or AttachAsync " +
                "for a thread, to send to its conversation.");
    }
}
