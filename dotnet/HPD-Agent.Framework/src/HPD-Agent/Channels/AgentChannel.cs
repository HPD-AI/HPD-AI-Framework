using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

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

    private readonly AgentChannels _owner;
    private readonly AgentRuntime _runtime;
    private readonly ChannelOptions _options;
    private readonly IReadOnlyDictionary<string, string> _labels;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _runsGate = new();
    private readonly Dictionary<Task<AgentInputResult>, ChannelRun> _runs = [];
    private readonly object _capabilitiesGate = new();
    private readonly Dictionary<Type, object> _capabilities = [];
    private Closing? _closing;

    /// <summary>True once the channel has started to close; an open of its scope then gets a new channel.</summary>
    internal bool IsClosing => Volatile.Read(ref _closing) is not null;
    // The fault that ended the channel; its readers throw it.
    private Exception? _fault;
    private Task _opened = Task.CompletedTask;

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

    /// <summary>
    /// Completes when the channel has closed, after the turns <see cref="CloseAsync"/> waits for have ended. Faults with
    /// the fault that ended the channel: one in a package binding's handler, or in reading its output.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <summary>The runs this channel started that have not ended yet.</summary>
    internal IReadOnlyList<Task<AgentInputResult>> Runs
    {
        get
        {
            lock (_runsGate)
                return _runs.Keys.ToArray();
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
    /// answering agent's default. On a channel whose key was just stored, input first waits for the shared
    /// middleware's <c>OnChannelOpenedAsync</c>, up to <c>AgentRuntimeBuilder.WithChannelOpenedTimeout</c>.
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
            throw new ArgumentException(
                "A channel input needs Text or Contents. Set ChannelInput.Text, or put the attachments in " +
                "ChannelInput.Contents.",
                nameof(input));
        // A new channel's input waits for the shared middleware's OnChannelOpenedAsync, up to the runtime's limit.
        await WaitUntilOpenedAsync(cancellationToken).ConfigureAwait(false);
        var resolution = await ResolveAsync(input, cancellationToken).ConfigureAwait(false);
        var send = new ChannelSendContext(this, input, new AgentRunOptions
        {
            WhenBusy = input.WhenBusy ?? _options.WhenBusy,
            Labels = _labels,
            Channel = new AgentRunChannel(Key, input.Sender)
        }, resolution.Thread.ThreadId);
        return resolution.Binding switch
        {
            ChannelBinding.None => new AgentAdmission.NoExecution(),
            ChannelBinding.Agent agent => await SendToAgentAsync(agent.AgentId, resolution.Thread, send, cancellationToken)
                .ConfigureAwait(false),
            var binding => await SendToHandlerAsync(binding, send, cancellationToken).ConfigureAwait(false)
        };
    }

    /// <summary>
    /// Chooses who would answer <paramref name="input"/>, and on which thread, without sending it. It runs
    /// <see cref="ChannelOptions.Route"/> when set, else takes <see cref="ChannelOptions.Binding"/>, else the runtime's
    /// default agent on the session's first thread. Nothing is stored, so the choice is made again on every call.
    /// </summary>
    /// <remarks>
    /// In session scope the thread is the agent binding's thread or the handler's
    /// <see cref="IChannelBindingHandler.GetThreadId"/> for a package binding; a binding that names no thread, and
    /// <see cref="ChannelBinding.None"/>, use the session's first thread. In thread scope it is always the attached
    /// thread, and package bindings are refused.
    /// </remarks>
    /// <param name="input">The input to route; null for output sent without one, such as a greeting.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    /// <exception cref="InvalidOperationException">
    /// No binding was chosen and the runtime has no default agent; <see cref="ChannelOptions.Route"/> returned null; or
    /// no handler runs the package binding chosen.
    /// </exception>
    /// <exception cref="NotSupportedException">A package binding was chosen for a channel attached to a thread.</exception>
    /// <exception cref="AmbiguousThreadException">
    /// The binding names no thread and the session's first thread was deleted.
    /// </exception>
    public async ValueTask<ChannelResolution> ResolveAsync(ChannelInput? input, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        cancellationToken.ThrowIfCancellationRequested();
        var binding = await ChooseBindingAsync(input).ConfigureAwait(false);
        var threadId = ThreadOf(binding)
            ?? await SessionFirstThread.ResolveAsync(_runtime.SessionStore, Scope.SessionId, cancellationToken)
                .ConfigureAwait(false);
        return new ChannelResolution(binding, new ThreadKey(Scope.SessionId, threadId));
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
    /// Writes <paramref name="input"/> to the conversation as a user message, without an answer: no model is called and no
    /// package binding runs. Use it for something the sender said that nobody is to answer, such as the last words of a
    /// call that was hung up. It goes to the thread <see cref="ResolveAsync"/> chooses for the input, with the sender as
    /// its author, and waits behind any running turn. Returns when the message is committed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent's input hooks see it as an <see cref="AppendUserMessageInputEvent"/>, and one that cancels the input drops
    /// the message. With a <see cref="ChannelInput.MessageId"/> the thread already has, nothing is written and the first
    /// message stays; without one the message gets a new ID. <see cref="ChannelInput.WhenBusy"/> is not used.
    /// </para>
    /// <para>Do not await it inside a run of this channel: it would wait for that run to end.</para>
    /// </remarks>
    /// <param name="input">What was said, and by whom.</param>
    /// <param name="cancellationToken">
    /// Stops waiting. Once the message waits for the thread it is not withdrawn: it is still written when the thread is
    /// free, also after the channel has closed, unless the runtime is disposed first.
    /// </param>
    /// <exception cref="ArgumentException">The input has no content.</exception>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public async ValueTask AppendUserMessageAsync(ChannelInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Sender);
        var message = input.ToUserMessage();
        AppendUserMessageInputHandler.Check(message, nameof(input));
        await WaitUntilOpenedAsync(cancellationToken).ConfigureAwait(false);
        var resolution = await ResolveAsync(input, cancellationToken).ConfigureAwait(false);
        if (Scope is ChannelScope.Session)
            await EnsureThreadAsync(resolution.Thread, cancellationToken).ConfigureAwait(false);
        await _runtime.AppendUserMessageAsync(
                resolution.Thread,
                message,
                input.ClientInputId,
                new AgentRunOptions { Labels = _labels, Channel = new AgentRunChannel(Key, input.Sender) },
                resolution.Binding is ChannelBinding.Agent agent ? agent.AgentId : null,
                cancellationToken)
            .ConfigureAwait(false);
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

    /// <summary>Holds <see cref="SendAsync"/> until <paramref name="opened"/> completes; set before the channel can be found.</summary>
    internal void HoldInputUntil(Task opened) => Volatile.Write(ref _opened, opened);

    // Waits for the hold; closing the channel releases it, and the wait throws that the channel is closed.
    private async ValueTask WaitUntilOpenedAsync(CancellationToken cancellationToken)
    {
        var opened = Volatile.Read(ref _opened);
        if (opened.IsCompleted)
            return;
        ThrowIfClosed();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _reads.Token);
        try
        {
            await opened.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowIfClosed();
            throw;
        }
    }

    /// <summary>
    /// Waits for the hold <see cref="HoldInputUntil"/> set to be released; a closed channel releases it at once.
    /// </summary>
    internal async Task WaitForOpenedAsync(CancellationToken cancellationToken)
    {
        var opened = Volatile.Read(ref _opened);
        if (opened.IsCompleted || _reads.IsCancellationRequested)
            return;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _reads.Token);
        try
        {
            await opened.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The channel closed.
        }
    }

    /// <summary>The capability of type <typeparamref name="T"/>, or null when the channel has none.</summary>
    internal T? GetCapability<T>() where T : class
    {
        lock (_capabilitiesGate)
            return _capabilities.TryGetValue(typeof(T), out var capability) ? (T)capability : null;
    }

    /// <summary>
    /// Closes the channel: it leaves <see cref="IAgentChannels.Open"/>, refuses further use, and every
    /// <see cref="ReadOutputAsync"/> ends. With <see cref="ChannelOptions.Persist"/> false the key is removed from the
    /// channel store with its aliases and checkpoint, so the next open starts a new session. It returns, and
    /// <see cref="Completion"/> completes, once the turns it cancels have ended. Closing again waits for the first close.
    /// </summary>
    /// <remarks>
    /// <paramref name="cancelTurnsAfter"/> applies to the turns this channel started that have not ended, running or
    /// waiting for their thread. Turns started otherwise, such as with <c>AgentRuntime.RunAsync</c>, are left alone. A
    /// cancelled turn's output up to then is written to history.
    /// </remarks>
    /// <param name="reason">
    /// Why the channel closes, such as <c>call ended</c>. It is recorded on the turns it cancels and given when the closed
    /// channel is used.
    /// </param>
    /// <param name="cancelTurnsAfter">
    /// Null leaves the turns running, with their pending requests, as a bot does. <see cref="TimeSpan.Zero"/> cancels
    /// them now. Any other value lets them run that long, then cancels those still running.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cancelTurnsAfter"/> is negative.</exception>
    public async ValueTask CloseAsync(string reason, TimeSpan? cancelTurnsAfter = null)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (cancelTurnsAfter < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(cancelTurnsAfter),
                cancelTurnsAfter,
                "Pass null to leave the channel's turns running, TimeSpan.Zero to cancel them now, or a positive time to " +
                "let them run before they are cancelled.");
        var closing = new Closing(reason);
        if (Interlocked.CompareExchange(ref _closing, closing, null) is { } first)
        {
            await first.Done.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            EndReads();
            await _owner.CloseAsync(this, removeKey: !_options.Persist).ConfigureAwait(false);
            if (cancelTurnsAfter is { } drain)
                await EndRunsAsync(drain, reason).ConfigureAwait(false);
            _completion.TrySetResult();
        }
        catch (Exception exception)
        {
            _completion.TrySetException(exception);
            throw;
        }
        finally
        {
            closing.Done.SetResult();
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

    // The binding's thread, or null for the session's first thread.
    private string? ThreadOf(ChannelBinding binding)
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
            ChannelBinding.Agent agent => string.IsNullOrWhiteSpace(agent.ThreadId) ? null : agent.ThreadId,
            ChannelBinding.None => null,
            _ => _owner.GetBindingHandler(binding).GetThreadId(binding)
        };
    }

    private ValueTask<AgentAdmission> SendToAgentAsync(
        string agentId,
        ThreadKey thread,
        ChannelSendContext send,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            throw new InvalidOperationException(
                $"The agent binding of channel '{Key}' names no agent. Set ChannelBinding.Agent's AgentId to an agent " +
                "registered with AgentRuntimeBuilder.AddAgent or saved in the agent store.");
        return RunAsync(
            send,
            new UserMessagesInputEvent
            {
                Messages = [send.Input.ToUserMessage()],
                SessionId = thread.SessionId,
                ThreadId = thread.ThreadId,
                AgentId = agentId,
                ClientInputId = send.Input.ClientInputId
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="input"/> as the channel's run of <paramref name="send"/>: with its run options, on a
    /// thread of the channel's session created when missing, tracked until it ends. Returns its admission.
    /// </summary>
    internal async ValueTask<AgentAdmission> RunAsync(
        ChannelSendContext send,
        AgentInputEvent input,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.ThreadId))
            throw new ArgumentException(
                $"An input of channel '{Key}' names the thread it runs on. Set ThreadId.", nameof(input));
        if (!string.Equals(input.SessionId, Scope.SessionId, StringComparison.Ordinal))
            throw new ArgumentException(
                $"An input of channel '{Key}' runs in the channel's session '{Scope.SessionId}', not " +
                $"'{input.SessionId}'. Set SessionId to ChannelSendContext.SessionId.",
                nameof(input));
        var thread = new ThreadKey(Scope.SessionId, input.ThreadId);
        if (Scope is ChannelScope.Thread attached && thread != attached.Key)
            throw new ArgumentException(
                $"Channel '{Key}' is attached to thread '{attached.Key.ThreadId}', so its inputs run there, not on " +
                $"'{thread.ThreadId}'. Set ThreadId to '{attached.Key.ThreadId}'.",
                nameof(input));
        if (Scope is ChannelScope.Session)
            await EnsureThreadAsync(thread, cancellationToken).ConfigureAwait(false);

        // The caller's token withdraws the input only until it is admitted; the admitted turn outlives the send.
        var admission = new CancellationTokenSource();
        var run = _runtime.RunAsync(input, send.RunOptions, admission.Token);
        Track(run, thread, admission);
        try
        {
            using (cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), admission))
                return await run.Started.ConfigureAwait(false);
        }
        catch (Exception refusal)
        {
            // The runtime refused or withdrew the input; the handler that asked for it did not fail.
            send.Refusal = refusal;
            throw;
        }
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

    // Tracks a run until it ends. A run that faults is logged: a failed turn reaches readers as TurnFailed, and the
    // channel stays open.
    private void Track(AgentRun run, ThreadKey thread, CancellationTokenSource cancel)
    {
        lock (_runsGate)
        {
            // Under the lock, so a close never sees the run without its end; a run already ended removes itself here.
            var tracked = new ChannelRun(run.Started, thread, cancel);
            _runs.Add(run.Completion, tracked);
            tracked.Ended = run.Completion.ContinueWith(
                static (ended, state) =>
                {
                    var channel = (AgentChannel)state!;
                    lock (channel._runsGate)
                        channel._runs.Remove(ended);
                    if (ended.Exception is { } fault)
                        channel._runtime.LoggerFactory?.CreateLogger<AgentChannel>().LogWarning(
                            fault.InnerExceptions.Count == 1 ? fault.InnerException : fault,
                            "A run of channel '{ChannelKey}' faulted.",
                            channel.Key.ToString());
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    // Lets the channel's runs run for drain, then cancels those still running and waits for them to end.
    private async ValueTask EndRunsAsync(TimeSpan drain, string reason)
    {
        ChannelRun[] runs;
        lock (_runsGate)
            runs = _runs.Values.ToArray();
        if (runs.Length == 0)
            return;
        var ended = Task.WhenAll(runs.Select(static run => run.Ended!));
        if (drain > TimeSpan.Zero)
        {
            try
            {
                await ended.WaitAsync(drain).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                // Cancel those still running.
            }
        }
        foreach (var run in runs.Where(static run => !run.Ended!.IsCompleted))
            await run.CancelAsync(_runtime.SessionStore, reason).ConfigureAwait(false);
        await ended.ConfigureAwait(false);
    }

    // A package binding's handler runs the input. A fault in it ends the channel, and the caller gets it too; an
    // input the runtime refused leaves the channel open, as it does for an agent binding.
    private async ValueTask<AgentAdmission> SendToHandlerAsync(
        ChannelBinding binding,
        ChannelSendContext context,
        CancellationToken cancellationToken)
    {
        var handler = _owner.GetBindingHandler(binding);
        try
        {
            return await handler.SendAsync(binding, context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception refusal) when (ReferenceEquals(refusal, context.Refusal))
        {
            throw;
        }
        catch (Exception fault)
        {
            await FaultAsync(fault).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Ends the channel with <paramref name="fault"/>: it leaves <see cref="IAgentChannels.Open"/>, every reader throws
    /// the fault, and <see cref="Completion"/> faults with it. Running turns keep running. A closed channel stays closed.
    /// </summary>
    private async ValueTask FaultAsync(Exception fault)
    {
        var closing = new Closing($"it faulted ({fault.GetType().Name}: {fault.Message})");
        if (Interlocked.CompareExchange(ref _closing, closing, null) is not null)
            return;
        Volatile.Write(ref _fault, fault);
        try
        {
            EndReads();
            await _owner.CloseAsync(this, removeKey: !_options.Persist).ConfigureAwait(false);
            _completion.TrySetException(fault);
        }
        catch (Exception closeFault)
        {
            // The channel still faulted; the failed close is reported with it.
            _completion.TrySetException([fault, closeFault]);
        }
        finally
        {
            closing.Done.SetResult();
        }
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
        if (Volatile.Read(ref _closing) is { } closing)
            throw new ObjectDisposedException(
                nameof(AgentChannel),
                $"Channel '{Key}' is closed: {closing.Reason}. Open it again with AgentRuntime.Channels.GetOrOpenAsync, " +
                "or AttachAsync for a thread, to use its conversation.");
    }

    // The close or fault that ended the channel. Done completes when closing has finished.
    private sealed class Closing(string reason)
    {
        public string Reason { get; } = reason;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // A run the channel started: its admission, its thread, and the token that cancels it.
    private sealed class ChannelRun(Task<AgentAdmission> started, ThreadKey thread, CancellationTokenSource cancel)
    {
        // Completes when the run has ended, whatever its outcome, and has left the channel's runs.
        public Task? Ended { get; set; }

        // Cancels the run's turn with reason recorded when it has started; the token withdraws it while it waits.
        public async ValueTask CancelAsync(ISessionStore store, string reason)
        {
            var executionId = started.IsCompletedSuccessfully
                ? started.Result switch
                {
                    AgentAdmission.Started run => run.ThreadExecutionId,
                    AgentAdmission.Interrupted run => run.ThreadExecutionId,
                    _ => null
                }
                : null;
            if (executionId is not null)
                await ThreadExecutionControllerRegistry.For(store)
                    .CancelAsync(thread, executionId, reason, CancellationToken.None)
                    .ConfigureAwait(false);
            cancel.Cancel();
        }
    }
}
