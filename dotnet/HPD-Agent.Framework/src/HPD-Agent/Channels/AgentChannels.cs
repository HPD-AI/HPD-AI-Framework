using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Channels;

/// <summary>
/// The runtime's channels (<see cref="AgentRuntime.Channels"/>): opens a channel from a platform key, and finds the
/// channels that are open.
/// </summary>
public interface IAgentChannels
{
    /// <summary>
    /// Returns the open channel for <paramref name="key"/>, or opens it. A key the
    /// <see cref="AgentRuntime.ChannelStore"/> already holds, or aliases, opens on its stored scope. A new key takes its
    /// session from <see cref="ChannelOptions.Session"/>, or a new session, and is stored.
    /// </summary>
    /// <remarks>
    /// Concurrent opens of one key open one channel and create at most one session. A channel already open on the same
    /// scope, such as one opened through an alias, is returned as is. An open channel keeps the options it was opened
    /// with until it closes: <paramref name="options"/> applies only when this call opens the channel.
    /// When the key is stored by this call, the shared middleware's <c>OnChannelOpenedAsync</c> starts, once; this
    /// returns without waiting for it, and the channel's input waits for it (see <see cref="AgentChannel.SendAsync"/>).
    /// </remarks>
    /// <exception cref="ChannelScopeInUseException"><see cref="ChannelOptions.Session"/> returned a session another key holds.</exception>
    /// <exception cref="InvalidOperationException"><see cref="ChannelOptions.Session"/> returned a session that does not exist.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is shutting down.</exception>
    ValueTask<AgentChannel> GetOrOpenAsync(
        ChannelKey key,
        ChannelOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attaches a channel to a thread an application already owns, and returns it. Input always goes to that thread;
    /// <see cref="ChannelOptions.Binding"/> or <see cref="ChannelOptions.Route"/> chooses only the agent. The key is
    /// stored with the thread as its scope. A channel already open for the key on that thread is returned as is.
    /// </summary>
    /// <remarks>
    /// An open channel keeps the options it was opened with until it closes. When the key is stored by this call, the
    /// shared middleware's <c>OnChannelOpenedAsync</c> starts, as for <see cref="GetOrOpenAsync"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The thread does not exist, or the key is stored with another scope.</exception>
    /// <exception cref="ChannelScopeInUseException">Another key holds the thread.</exception>
    /// <exception cref="ObjectDisposedException">The runtime is shutting down.</exception>
    ValueTask<AgentChannel> AttachAsync(
        ChannelKey key,
        ThreadKey thread,
        ChannelOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>Finds the open channel that <paramref name="key"/> opened; false when none is open for it.</summary>
    bool TryGet(ChannelKey key, [MaybeNullWhen(false)] out AgentChannel channel);

    /// <summary>The channels open now. A closed channel leaves the list.</summary>
    IReadOnlyList<AgentChannel> Open { get; }
}

/// <summary>The runtime's open channels and the binding handlers its features registered.</summary>
internal sealed class AgentChannels : IAgentChannels
{
    private readonly AgentRuntime _runtime;
    private readonly object _gate = new();
    private readonly Dictionary<ChannelKey, KeyLock> _keyLocks = [];
    private readonly Dictionary<ChannelScope, AgentChannel> _byScope = [];
    private readonly Dictionary<ChannelKey, AgentChannel> _byKey = [];
    private IReadOnlyList<IChannelBindingHandler> _bindingHandlers = [];
    // Core's prompter is asked last, so a package can describe a core request type its own way.
    private IReadOnlyList<IChannelRequestPrompter> _requestPrompters = [new CoreRequestPrompter()];
    private bool _closing;
    // The OnChannelOpenedAsync hooks still running; runtime shutdown waits for them.
    private readonly HashSet<Task> _openedHooks = [];

    internal AgentChannels(AgentRuntime runtime) => _runtime = runtime;

    /// <inheritdoc />
    public IReadOnlyList<AgentChannel> Open
    {
        get
        {
            lock (_gate)
                return _byScope.Values.ToArray();
        }
    }

    /// <inheritdoc />
    public bool TryGet(ChannelKey key, [MaybeNullWhen(false)] out AgentChannel channel)
    {
        lock (_gate)
            return _byKey.TryGetValue(key, out channel) && !channel.IsClosing;
    }

    /// <inheritdoc />
    public async ValueTask<AgentChannel> GetOrOpenAsync(
        ChannelKey key,
        ChannelOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfInvalid(key);
        ArgumentNullException.ThrowIfNull(options);
        using var held = await LockKeyAsync(key, cancellationToken).ConfigureAwait(false);
        if (TryGet(key, out var open))
            return open;
        if (await _runtime.ChannelStore.GetAsync(key, cancellationToken).ConfigureAwait(false) is { } stored)
            return Register(key, stored, options, created: false);
        var scope = await StoreNewSessionAsync(key, options, cancellationToken).ConfigureAwait(false);
        return Register(key, scope, options, created: true);
    }

    /// <inheritdoc />
    public async ValueTask<AgentChannel> AttachAsync(
        ChannelKey key,
        ThreadKey thread,
        ChannelOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfInvalid(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        ArgumentNullException.ThrowIfNull(options);
        var scope = new ChannelScope.Thread(thread);
        using var held = await LockKeyAsync(key, cancellationToken).ConfigureAwait(false);
        if (TryGet(key, out var open))
            return open.Scope == scope ? open : throw ScopeMismatch(key, open.Scope);
        if (await _runtime.SessionStore.GetThreadAsync(thread, cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidOperationException(
                $"Channel '{key}' cannot attach to thread '{thread.ThreadId}' of session '{thread.SessionId}': the " +
                "thread does not exist. Create it with AgentRuntime.CreateThreadAsync first.");
        var stored = await _runtime.ChannelStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            await _runtime.ChannelStore.SetAsync(key, scope, cancellationToken).ConfigureAwait(false);
        else if (stored != scope)
            throw ScopeMismatch(key, stored);
        return Register(key, scope, options, created: stored is null);
    }

    /// <summary>Adds a handler for a package's binding kind. Handlers are asked in the order they were added.</summary>
    internal void AddBindingHandler(IChannelBindingHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
            _bindingHandlers = [.. _bindingHandlers, handler];
    }

    /// <summary>Adds a prompter for requests of the types it knows. Later prompters are asked first.</summary>
    internal void AddRequestPrompter(IChannelRequestPrompter prompter)
    {
        ArgumentNullException.ThrowIfNull(prompter);
        lock (_gate)
            _requestPrompters = [prompter, .. _requestPrompters];
    }

    /// <summary>The prompt of the first prompter that knows <paramref name="request"/>; null when none does.</summary>
    internal ChannelRequestPrompt? CreatePrompt(IAgentRequestEvent request)
    {
        foreach (var prompter in Volatile.Read(ref _requestPrompters))
        {
            if (prompter.CreatePrompt(request) is { } prompt)
                return prompt;
        }
        return null;
    }

    /// <summary>The first registered handler that runs <paramref name="binding"/>.</summary>
    /// <exception cref="InvalidOperationException">No handler runs it.</exception>
    internal IChannelBindingHandler GetBindingHandler(ChannelBinding binding)
    {
        foreach (var handler in Volatile.Read(ref _bindingHandlers))
        {
            if (handler.CanHandle(binding))
                return handler;
        }
        throw new InvalidOperationException(
            $"No channel binding handler runs bindings of type '{binding.GetType().FullName}'. The package that " +
            "defines the binding registers its handler when its runtime feature is added to the runtime, so add the " +
            "feature on the AgentRuntimeBuilder before building: for a WorkflowBinding, register a workflow with " +
            "AddWorkflow or a workflow store with WithWorkflowStore. A package's own feature registers its handler " +
            "with AgentRuntimeFeatureContext.AddChannelBinding.");
    }

    /// <summary>
    /// Takes <paramref name="channel"/> out of the open channels. When <paramref name="removeKey"/> is set, it first
    /// removes the stored key the channel's key stands for, with its aliases and checkpoint, also when the channel was
    /// opened through an alias. Holds the channel key's lock, so an open of the same key waits for it.
    /// </summary>
    internal async ValueTask CloseAsync(AgentChannel channel, bool removeKey)
    {
        using var held = await LockKeyAsync(channel.Key, CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (removeKey &&
                await _runtime.ChannelStore.GetKeyAsync(channel.Key, CancellationToken.None).ConfigureAwait(false) is { } stored)
                await _runtime.ChannelStore.RemoveAsync(stored, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_byScope.TryGetValue(channel.Scope, out var open) && ReferenceEquals(open, channel))
                    _byScope.Remove(channel.Scope);
                foreach (var key in _byKey.Where(pair => ReferenceEquals(pair.Value, channel)).Select(pair => pair.Key).ToList())
                    _byKey.Remove(key);
            }
        }
    }

    /// <summary>
    /// Refuses new channels and closes every open one at once, for runtime shutdown: their turns run for
    /// <paramref name="cancelTurnsAfter"/>, then those still running are cancelled. OnChannelOpenedAsync hooks still
    /// running get the same time to end; the runtime's stopping token cancels those that do not.
    /// </summary>
    internal async ValueTask CloseAllAsync(string reason, TimeSpan cancelTurnsAfter)
    {
        AgentChannel[] open;
        Task[] hooks;
        lock (_gate)
        {
            _closing = true;
            open = _byScope.Values.ToArray();
            hooks = _openedHooks.ToArray();
        }
        var hooksEnded = WaitForHooksAsync(hooks, cancelTurnsAfter);
        var failures = (await Task.WhenAll(open.Select(async channel =>
            {
                try
                {
                    await channel.CloseAsync(reason, cancelTurnsAfter).ConfigureAwait(false);
                    return null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            })).ConfigureAwait(false))
            .OfType<Exception>()
            .ToList();
        await hooksEnded.ConfigureAwait(false);
        if (failures.Count > 0)
            throw new AggregateException(
                "Closing the runtime's channels failed; each inner exception is one channel's failure.",
                failures);
    }

    // The hooks never fault: each is the continuation that releases its channel's input.
    private static async Task WaitForHooksAsync(Task[] hooks, TimeSpan limit)
    {
        if (hooks.Length == 0)
            return;
        try
        {
            await Task.WhenAll(hooks).WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The runtime's stopping token, cancelled next, cancels them.
        }
    }

    private async ValueTask<ChannelScope> StoreNewSessionAsync(
        ChannelKey key,
        ChannelOptions options,
        CancellationToken cancellationToken)
    {
        string sessionId;
        if (options.Session is { } chooseSession && await chooseSession(key).ConfigureAwait(false) is { } chosen)
        {
            if (string.IsNullOrWhiteSpace(chosen) ||
                await _runtime.SessionStore.LoadSessionAsync(chosen, cancellationToken).ConfigureAwait(false) is null)
                throw new InvalidOperationException(
                    $"ChannelOptions.Session returned session '{chosen}' for channel '{key}', and that session does " +
                    "not exist. Return an existing session's ID, or null to start a new session.");
            sessionId = chosen;
        }
        else
        {
            sessionId = (await _runtime.CreateSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                .SessionId;
        }

        var scope = new ChannelScope.Session(sessionId);
        await _runtime.ChannelStore.SetAsync(key, scope, cancellationToken).ConfigureAwait(false);
        return scope;
    }

    // Makes the channel findable. When this open stored the key (created), the channel holds input before anyone can
    // find it, and the shared middleware's OnChannelOpenedAsync starts. A runtime without shared middleware has no hook.
    private AgentChannel Register(ChannelKey key, ChannelScope scope, ChannelOptions options, bool created)
    {
        AgentChannel channel;
        TaskCompletionSource? opened = null;
        lock (_gate)
        {
            if (_closing)
                throw new ObjectDisposedException(
                    nameof(AgentRuntime),
                    $"Channel '{key}' cannot open: the runtime is shutting down.");
            // A channel that is closing still sits in the maps until its close ends; an open gets a new one.
            if (!_byScope.TryGetValue(scope, out channel!) || channel.IsClosing)
            {
                _byScope[scope] = channel = new AgentChannel(this, _runtime, key, scope, options);
                if (created && _runtime.SharedMiddlewares.Count > 0)
                {
                    opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    channel.HoldInputUntil(opened.Task);
                }
            }
            _byKey[key] = channel;
        }
        if (opened is not null)
            StartOpened(channel, opened);
        return channel;
    }

    // Runs the hook in the background, so the open returns and the hook can use the channel. Input is released when
    // the hook returns or the runtime's time limit passes, whichever is first; the hook keeps running after the limit,
    // and a limit that releases input is logged.
    private void StartOpened(AgentChannel channel, TaskCompletionSource opened)
    {
        var limit = _runtime.ChannelOpenedTimeout;
        if (limit == TimeSpan.Zero)
            opened.TrySetResult();
        var timeout = limit == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(limit);
        var expired = timeout?.Token.Register(() =>
        {
            if (opened.TrySetResult())
                _runtime.LoggerFactory?.CreateLogger<AgentChannels>().LogWarning(
                    "OnChannelOpenedAsync for channel '{ChannelKey}' is still running after {ChannelOpenedTimeout}; the " +
                    "channel's input proceeds while it keeps running, so its greeting can land after the first reply. " +
                    "Raise the limit with AgentRuntimeBuilder.WithChannelOpenedTimeout.",
                    channel.Key.ToString(),
                    limit);
        });
        // Under the gate, so the hook is listed before it can remove itself; one that already ended is not listed.
        lock (_gate)
        {
            Task? hook = null;
            hook = Task.Run(() => _runtime.RunChannelOpenedAsync(channel)).ContinueWith(
                _ =>
                {
                    opened.TrySetResult();
                    expired?.Dispose();
                    timeout?.Dispose();
                    lock (_gate)
                    {
                        if (hook is not null)
                            _openedHooks.Remove(hook);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (!hook.IsCompleted)
                _openedHooks.Add(hook);
        }
    }

    private static InvalidOperationException ScopeMismatch(ChannelKey key, ChannelScope stored) =>
        new($"Channel key '{key}' already belongs to {Describe(stored)}. Remove the key from the channel store " +
            "(AgentRuntime.ChannelStore.RemoveAsync) to attach it elsewhere, or use another key.");

    private static string Describe(ChannelScope scope) => scope switch
    {
        ChannelScope.Session session => $"session '{session.SessionId}'",
        ChannelScope.Thread thread => $"thread '{thread.Key.ThreadId}' of session '{thread.Key.SessionId}'",
        _ => "another scope"
    };

    private static void ThrowIfInvalid(ChannelKey key)
    {
        if (key.Kind is null || key.Value is null)
            throw new ArgumentException("A channel key needs a kind and a value; create it with new ChannelKey(kind, value).", nameof(key));
    }

    private async ValueTask<KeyLockHeld> LockKeyAsync(ChannelKey key, CancellationToken cancellationToken)
    {
        KeyLock entry;
        lock (_gate)
        {
            if (!_keyLocks.TryGetValue(key, out entry!))
                _keyLocks[key] = entry = new KeyLock();
            entry.Users++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, entry);
            throw;
        }
        return new KeyLockHeld(this, key, entry);
    }

    private void Leave(ChannelKey key, KeyLock entry)
    {
        lock (_gate)
        {
            if (--entry.Users == 0)
                _keyLocks.Remove(key);
        }
    }

    private sealed class KeyLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users;
    }

    private readonly struct KeyLockHeld(AgentChannels owner, ChannelKey key, KeyLock entry) : IDisposable
    {
        public void Dispose()
        {
            entry.Semaphore.Release();
            owner.Leave(key, entry);
        }
    }
}
