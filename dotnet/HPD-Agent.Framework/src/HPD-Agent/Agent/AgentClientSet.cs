#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The provider clients of one agent for one run, or for one caller outside a run
/// (<see cref="AgentRuntime.AcquireClientsAsync"/>). Each client is resolved the first time it is asked for, the way
/// the agent's runs resolve it: the run's selection, then the agent's client object, then the agent's provider
/// configuration and defaults, with the family's middleware, the agent's client cache and its credentials.
/// </summary>
/// <remarks>
/// The set is the lease on what it resolved: disposing it releases the clients it holds. A client it returned must not
/// be used after the set is disposed.
/// </remarks>
public sealed class AgentClientSet : IAsyncDisposable
{
    private readonly object _lifetimeGate = new();
    private readonly object _resolveGate = new();
    private readonly Dictionary<ProviderClientFamily, Task<object?>> _resolved = [];
    private readonly Dictionary<ProviderClientFamily, object> _fixedClients = [];
    private readonly CancellationTokenSource _resolveCancellation = new();
    private IReadOnlyList<IAsyncDisposable>? _leases;
    private AgentClientSetSource? _source;
    private Action<AgentClientSet>? _onDisposed;
    private bool _disposeFixedClients;
    private bool _resolveClosed;
    private int _borrowCount;
    private bool _disposeRequested;
    private bool _disposed;

    internal AgentClientSet()
    {
    }

    /// <summary>The configuration each resolved family was selected from.</summary>
    public IReadOnlyDictionary<ProviderClientFamily, ProviderClientConfig> ResolvedConfigs { get; internal init; }
        = new Dictionary<ProviderClientFamily, ProviderClientConfig>();

    /// <summary>Gets safe identities for the runtime clients that actually won family selection.</summary>
    public IReadOnlyDictionary<ProviderClientFamily, ProviderClientExecutionIdentity> ExecutionIdentities { get; internal init; }
        = new Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity>();

    /// <summary>A set holding exactly <paramref name="chat"/>, which it disposes with itself.</summary>
    internal static AgentClientSet ForChat(
        IChatClient chat,
        ProviderClientConfig? chatConfig = null,
        ProviderClientExecutionIdentity? executionIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var configs = chatConfig == null
            ? new Dictionary<ProviderClientFamily, ProviderClientConfig>()
            : new Dictionary<ProviderClientFamily, ProviderClientConfig>
            {
                [ProviderClientFamily.Chat] = chatConfig
            };

        var set = new AgentClientSet
        {
            ResolvedConfigs = configs,
            ExecutionIdentities = executionIdentity is null
                ? new Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity>()
                : new Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity>
                {
                    [ProviderClientFamily.Chat] = ProviderClientExecutionIdentity.CreateSafe(
                        executionIdentity.ProviderKey,
                        executionIdentity.BackendKey,
                        ProviderClientFamily.Chat,
                        executionIdentity.ModelName,
                        executionIdentity.OperationAdapterKey,
                        executionIdentity.UsageSemanticsKey)
                }
        };
        set._fixedClients[ProviderClientFamily.Chat] = chat;
        set._disposeFixedClients = true;
        return set;
    }

    /// <summary>Gets the configuration the family was selected from, once the family has been resolved.</summary>
    public ProviderClientConfig? GetResolvedConfig(ProviderClientFamily family)
        => ResolvedConfigs.TryGetValue(family, out var config) ? config : null;

    /// <summary>Gets the safe selected-client identity for a family once the family has been resolved.</summary>
    public ProviderClientExecutionIdentity? GetExecutionIdentity(ProviderClientFamily family)
        => ExecutionIdentities.TryGetValue(family, out var identity) ? identity : null;

    /// <summary>Sets a client the set answers for <paramref name="family"/> without resolving it. Not disposed by the set.</summary>
    internal AgentClientSet WithClient(ProviderClientFamily family, object client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _fixedClients[family] = client;
        return this;
    }

    internal void SetLeases(IReadOnlyList<IAsyncDisposable> leases)
        => _leases = leases;

    /// <summary>Runs <paramref name="onDisposed"/> once the set has released its clients.</summary>
    internal void SetOnDisposed(Action<AgentClientSet> onDisposed)
        => _onDisposed = onDisposed;

    /// <summary>
    /// Releases the set's clients now, without waiting for borrowed leases: the agent that owns the clients is going
    /// away. Later calls fail with <see cref="ObjectDisposedException"/>.
    /// </summary>
    internal async ValueTask ForceDisposeAsync()
    {
        lock (_lifetimeGate)
        {
            if (_disposed)
                return;
            _disposeRequested = true;
            _disposed = true;
        }
        await DisposeCoreAsync().ConfigureAwait(false);
    }

    internal void SetSource(AgentClientSetSource source)
        => _source = source ?? throw new ArgumentNullException(nameof(source));

    /// <summary>
    /// Resolves <paramref name="family"/> once; later calls return the same client. Null when the agent has no client
    /// for the family.
    /// </summary>
    /// <remarks>
    /// The resolve runs on the set's own token, so one caller cancelling stops only its own wait. A resolve that
    /// failed or was cancelled is forgotten, so the next caller tries again.
    /// </remarks>
    internal async ValueTask<TClient?> ResolveFamilyAsync<TClient>(
        ProviderClientFamily family,
        CancellationToken cancellationToken = default)
        where TClient : class
    {
        Task<object?> task;
        lock (_lifetimeGate)
            ObjectDisposedException.ThrowIf(_disposed || _disposeRequested && _borrowCount == 0, this);
        lock (_resolveGate)
        {
            ObjectDisposedException.ThrowIf(_resolveClosed, this);
            if (!_resolved.TryGetValue(family, out task!) || task.IsFaulted || task.IsCanceled)
            {
                task = _fixedClients.TryGetValue(family, out var fixedClient)
                    ? Task.FromResult<object?>(fixedClient)
                    : _source is null
                        ? Task.FromResult<object?>(null)
                        : ResolveFromSourceAsync<TClient>(_source, family, _resolveCancellation.Token);
                _resolved[family] = task;
            }
        }
        object? resolved;
        try
        {
            resolved = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            lock (_resolveGate)
            {
                if (!_resolveClosed
                    && _resolved.TryGetValue(family, out var current)
                    && ReferenceEquals(current, task))
                    _resolved.Remove(family);
            }
            throw;
        }
        return resolved as TClient ?? (resolved is null ? null : throw new InvalidOperationException(
            $"Resolved family '{family}' does not implement '{typeof(TClient).Name}'."));
    }

    private static async Task<object?> ResolveFromSourceAsync<TClient>(
        AgentClientSetSource source,
        ProviderClientFamily family,
        CancellationToken cancellationToken)
        where TClient : class
    {
        return await source.ResolveAsync<TClient>(family, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the agent's chat client: the run's selection, then the agent's client object, then its provider
    /// configuration.
    /// </summary>
    /// <exception cref="ClientSetupException">The agent has no chat client.</exception>
    public async ValueTask<IChatClient> GetChatAsync(CancellationToken cancellationToken = default) =>
        await AcquireSelectedFamilyAsync<IChatClient>(ProviderClientFamily.Chat, cancellationToken).ConfigureAwait(false)
            ?? throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = "ProviderDefaultRequired",
                Path = "clients.chat",
                Family = ProviderClientFamily.Chat,
                Message = "The agent has no chat client."
            });

    /// <summary>Gets the agent's text-to-speech client, or null when it has none.</summary>
    public ValueTask<ITextToSpeechClient?> GetTextToSpeechAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<ITextToSpeechClient>(ProviderClientFamily.TextToSpeech, cancellationToken);

    /// <summary>Gets the agent's speech-to-text client, or null when it has none.</summary>
    public ValueTask<ISpeechToTextClient?> GetSpeechToTextAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<ISpeechToTextClient>(ProviderClientFamily.SpeechToText, cancellationToken);

    /// <summary>Gets the agent's realtime client, or null when it has none.</summary>
    public ValueTask<IRealtimeClient?> GetRealtimeAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<IRealtimeClient>(ProviderClientFamily.Realtime, cancellationToken);

    /// <summary>Gets the agent's image-generation client, or null when it has none.</summary>
    public ValueTask<IImageGenerator?> GetImageGeneratorAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<IImageGenerator>(ProviderClientFamily.ImageGeneration, cancellationToken);

    /// <summary>Gets the agent's embedding client, or null when it has none.</summary>
    public ValueTask<IEmbeddingGenerator?> GetEmbeddingGeneratorAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<IEmbeddingGenerator>(ProviderClientFamily.Embeddings, cancellationToken);

    /// <summary>Gets the agent's hosted-file client, or null when it has none.</summary>
    public ValueTask<IHostedFileClient?> GetHostedFilesAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<IHostedFileClient>(ProviderClientFamily.HostedFiles, cancellationToken);

    /// <summary>
    /// Gets the agent's decision client (<see cref="AgentClientsConfig.Decision"/>), or null when it has none.
    /// </summary>
    /// <remarks>
    /// Named for the client rather than the call, because <see cref="IDecisionClient.GetDecisionAsync"/> is the
    /// request it makes.
    /// </remarks>
    public ValueTask<IDecisionClient?> GetDecisionClientAsync(CancellationToken cancellationToken = default) =>
        AcquireSelectedFamilyAsync<IDecisionClient>(ProviderClientFamily.Decision, cancellationToken);

    /// <summary>
    /// Gets the agent's voice-activity component (<see cref="AgentClientsConfig.VoiceActivity"/>), or null when it has
    /// none. Its contract belongs to the provider package, so the caller names it.
    /// </summary>
    /// <typeparam name="TComponent">The contract the provider's factory creates.</typeparam>
    /// <remarks>
    /// A provider whose component holds per-session state gets a component of its own for this set; one that is
    /// reusable is shared through the agent's client cache.
    /// </remarks>
    public ValueTask<TComponent?> GetVoiceActivityAsync<TComponent>(CancellationToken cancellationToken = default)
        where TComponent : class =>
        AcquireSelectedFamilyAsync<TComponent>(ProviderClientFamily.VoiceActivityDetection, cancellationToken);

    /// <summary>
    /// Gets the agent's end-of-turn component (<see cref="AgentClientsConfig.EndOfTurn"/>), or null when it has none.
    /// Its contract belongs to the provider package, so the caller names it.
    /// </summary>
    /// <typeparam name="TComponent">The contract the provider's factory creates.</typeparam>
    /// <remarks>
    /// A provider whose component holds per-session state gets a component of its own for this set; one that is
    /// reusable is shared through the agent's client cache.
    /// </remarks>
    public ValueTask<TComponent?> GetEndOfTurnAsync<TComponent>(CancellationToken cancellationToken = default)
        where TComponent : class =>
        AcquireSelectedFamilyAsync<TComponent>(ProviderClientFamily.EndOfTurnDetection, cancellationToken);

    private async ValueTask<TClient?> AcquireSelectedFamilyAsync<TClient>(
        ProviderClientFamily family,
        CancellationToken cancellationToken)
        where TClient : class
    {
        var client = await ResolveFamilyAsync<TClient>(family, cancellationToken).ConfigureAwait(false);
        if (client is not null && GetExecutionIdentity(family) is null)
            throw new AgentRunConfigurationException(
                "subagent_provider_attribution_missing",
                $"clients.{family}",
                "The selected runtime client must declare a safe provider execution identity.");
        return client;
    }

    internal IAsyncDisposable AcquireBorrowedLease()
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested || _disposed, this);
            _borrowCount++;
            return new BorrowedLease(this);
        }
    }

    /// <summary>Releases every client the set resolved.</summary>
    public async ValueTask DisposeAsync()
    {
        var dispose = false;
        lock (_lifetimeGate)
        {
            if (_disposeRequested || _disposed)
                return;
            _disposeRequested = true;
            if (_borrowCount != 0)
                return;
            _disposed = true;
            dispose = true;
        }
        if (dispose)
            await DisposeCoreAsync().ConfigureAwait(false);
    }

    private async ValueTask ReleaseBorrowedLeaseAsync()
    {
        var dispose = false;
        lock (_lifetimeGate)
        {
            if (_borrowCount > 0)
                _borrowCount--;
            if (_borrowCount == 0 && _disposeRequested && !_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }
        if (dispose)
            await DisposeCoreAsync().ConfigureAwait(false);
    }

    private async ValueTask DisposeCoreAsync()
    {
        Task<object?>[] admitted;
        lock (_resolveGate)
        {
            _resolveClosed = true;
            admitted = _resolved.Values.ToArray();
        }
        _resolveCancellation.Cancel();
        try { await Task.WhenAll(admitted).ConfigureAwait(false); }
        catch { }
        _resolveCancellation.Dispose();

        if (_disposeFixedClients)
        {
            var disposed = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var client in _fixedClients.Values)
            {
                if (!disposed.Add(client))
                    continue;
                if (client is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (client is IDisposable disposable)
                    disposable.Dispose();
            }
        }

        try
        {
            if (_leases is not null)
            {
                IAsyncDisposable[] leases;
                lock (_leases)
                {
                    leases = _leases.ToArray();
                    if (_leases is List<IAsyncDisposable> list)
                        list.Clear();
                }
                for (var index = leases.Length - 1; index >= 0; index--)
                    await leases[index].DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _onDisposed, null)?.Invoke(this);
        }
    }

    private sealed class BorrowedLease(AgentClientSet owner) : IAsyncDisposable
    {
        private AgentClientSet? _owner = owner;
        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _owner, null)?.ReleaseBorrowedLeaseAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>Resolves the families of one <see cref="AgentClientSet"/>.</summary>
internal abstract class AgentClientSetSource
{
    internal abstract ValueTask<object?> ResolveAsync<TClient>(
        ProviderClientFamily family,
        CancellationToken cancellationToken)
        where TClient : class;
}
