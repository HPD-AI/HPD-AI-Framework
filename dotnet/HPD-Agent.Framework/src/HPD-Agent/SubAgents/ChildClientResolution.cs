using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

public sealed partial class FunctionExecutionContext
{
    /// <summary>
    /// The clients for an agent of this runtime that a tool of this invocation runs, borrowed from the calling agent
    /// the way a subagent borrows them. Set the result as that run's <see cref="AgentRunConfig.Clients"/>.
    /// </summary>
    /// <param name="agentId">The agent the tool runs.</param>
    /// <param name="requested">The clients asked for the run, which come before any borrowed ones.</param>
    /// <param name="inheritance">
    /// For each family: <see cref="ClientFamilyInheritanceMode.FallbackToParent"/>, the default, borrows when the
    /// agent has no client of its own; <see cref="ClientFamilyInheritanceMode.InheritResolved"/> borrows even when it
    /// has one; <see cref="ClientFamilyInheritanceMode.UseOwn"/> never borrows.
    /// </param>
    public async ValueTask<ClientsSettings> ResolveChildClientsAsync(
        string agentId,
        ClientsSettings requested,
        AgentClientInheritance? inheritance = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(requested);
        var runtime = GetAgentRuntime()
            ?? throw new InvalidOperationException("Borrowing clients needs an agent that runs on a runtime.");
        // The definition with its client objects, which the public view of a definition leaves out.
        var child = await runtime.Catalog.FindConfigAsync(agentId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent definition '{agentId}' was not found.");
        inheritance ??= new AgentClientInheritance();

        // The agent's transport is its own (its definition, then the runtime default), never the caller's.
        var definition = new AgentConfig();
        var effective = inheritance;
        var lending = new List<ProviderClientFamily>();
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var mode = SubAgentRuntime.InheritanceFor(family, inheritance);
            var own = child.Clients.GetFamilyConfig(family);
            var hasOwn = own is not null &&
                (own.Provider is not null || SubAgentClientSelections.HasRuntimeOverride(own));
            // A caller whose client is an object has no provider settings to resolve; the object itself is lent.
            if (mode != ClientFamilyInheritanceMode.UseOwn &&
                (mode == ClientFamilyInheritanceMode.InheritResolved || !hasOwn) &&
                CallerUsesClientObject(family) &&
                !Chooses(requested.GetFamilyConfig(family)))
            {
                lending.Add(family);
                effective = UseOwn(effective, family);
            }

            if (own is null || mode == ClientFamilyInheritanceMode.InheritResolved)
                continue;
            definition.SetClientConfig(family, own);
            // A client object given to the definition is a client of its own, though it names no provider.
            if (own.Provider is null && hasOwn)
                effective = UseOwn(effective, family);
        }

        var clients = SubAgentRuntime.ResolveChildClients(
            definition, new SubAgentRunConfig { Clients = requested, ClientInheritance = effective }, this);
        foreach (var family in lending)
            clients = await LendClientObjectAsync(family, clients, cancellationToken).ConfigureAwait(false);
        return clients;
    }

    private static bool Chooses(IProviderClientSettings? config) =>
        config is not null && (config.Provider is not null || SubAgentClientSelections.HasRuntimeOverride(config));

    private bool CallerUsesClientObject(ProviderClientFamily family)
    {
        if (family is not (ProviderClientFamily.Chat or ProviderClientFamily.Realtime or
            ProviderClientFamily.ImageGeneration or ProviderClientFamily.Embeddings or
            ProviderClientFamily.TextToSpeech or ProviderClientFamily.SpeechToText or ProviderClientFamily.HostedFiles or
            ProviderClientFamily.Decision or ProviderClientFamily.ModelCatalog))
            return false;
        var callers = RunConfig.Clients.GetFamilyConfig(family) is { } forRun && Chooses(forRun)
            ? forRun
            : ParentConfig?.Clients.GetFamilyConfig(family);
        return callers is not null && SubAgentClientSelections.HasRuntimeOverride(callers);
    }

    private async ValueTask<ClientsSettings> LendClientObjectAsync(
        ProviderClientFamily family,
        ClientsSettings clients,
        CancellationToken cancellationToken)
    {
        var lent = clients;
#pragma warning disable MEAI001
        if (family == ProviderClientFamily.Chat)
        {
            if (GetParentChatClient() is { } chat)
            {
                // The lent object keeps the identity the caller's turn runs it under.
                var chatIdentity = GetEffectiveChatClientHandle()?.ExecutionIdentity;
                Set<ChatClientSettings>(config => config with { Override = ClientOverride<IChatClient>.Borrow(
                    chat, chatIdentity?.ProviderKey, chatIdentity?.BackendKey, chatIdentity?.OperationAdapterKey) });
            }
            return lent;
        }
        if (ClientSet is not { } set)
            return lent;
        switch (family)
        {
            case ProviderClientFamily.Realtime:
                if (await set.ResolveFamilyAsync<IRealtimeClient>(family, cancellationToken).ConfigureAwait(false) is { } realtime)
                    Set<RealtimeClientSettings>(config => config with { Override = Borrow(realtime, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.ImageGeneration:
                if (await set.ResolveFamilyAsync<IImageGenerator>(family, cancellationToken).ConfigureAwait(false) is { } images)
                    Set<ImageGenerationClientSettings>(config => config with { Override = Borrow(images, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.Embeddings:
                if (await set.ResolveFamilyAsync<IEmbeddingGenerator>(family, cancellationToken).ConfigureAwait(false) is { } embeddings)
                    Set<EmbeddingsClientSettings>(config => config with { Override = Borrow(embeddings, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.TextToSpeech:
                if (await set.ResolveFamilyAsync<ITextToSpeechClient>(family, cancellationToken).ConfigureAwait(false) is { } speech)
                    Set<TextToSpeechClientSettings>(config => config with { Override = Borrow(speech, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.SpeechToText:
                if (await set.ResolveFamilyAsync<ISpeechToTextClient>(family, cancellationToken).ConfigureAwait(false) is { } transcription)
                    Set<SpeechToTextClientSettings>(config => config with { Override = Borrow(transcription, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.HostedFiles:
                if (await set.ResolveFamilyAsync<IHostedFileClient>(family, cancellationToken).ConfigureAwait(false) is { } files)
                    Set<HostedFilesClientSettings>(config => config with { Override = Borrow(files, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.Decision:
                if (await set.ResolveFamilyAsync<IDecisionClient>(family, cancellationToken).ConfigureAwait(false) is { } decisions)
                    Set<DecisionClientSettings>(config => config with { Override = Borrow(decisions, set.GetExecutionIdentity(family)) });
                break;
            case ProviderClientFamily.ModelCatalog:
                if (await set.ResolveFamilyAsync<IModelCatalogClient>(family, cancellationToken).ConfigureAwait(false) is { } catalog)
                    Set<ModelCatalogClientSettings>(config => config with { Override = Borrow(catalog, set.GetExecutionIdentity(family)) });
                break;
        }
#pragma warning restore MEAI001
        return lent;

        // The lent object keeps the identity the caller resolved it under.
        static ClientOverride<TClient> Borrow<TClient>(TClient client, ProviderClientExecutionIdentity? identity)
            where TClient : class =>
            ClientOverride<TClient>.Borrow(
                client, identity?.ProviderKey, identity?.BackendKey, identity?.OperationAdapterKey);

        void Set<TConfig>(Func<TConfig, TConfig> lend) where TConfig : class, IProviderClientSettings, new()
        {
            var config = clients.GetFamilyConfig(family) as TConfig ?? new TConfig();
            lent = lent.WithFamilyConfig(family, lend(config));
        }
    }

    private static AgentClientInheritance UseOwn(AgentClientInheritance inheritance, ProviderClientFamily family) =>
        family switch
        {
            ProviderClientFamily.Chat => inheritance with { Chat = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.Realtime => inheritance with { Realtime = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.ImageGeneration =>
                inheritance with { ImageGeneration = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.Embeddings => inheritance with { Embeddings = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.TextToSpeech => inheritance with { TextToSpeech = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.SpeechToText => inheritance with { SpeechToText = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.HostedFiles => inheritance with { HostedFiles = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.Decision => inheritance with { Decision = ClientFamilyInheritanceMode.UseOwn },
            ProviderClientFamily.ModelCatalog => inheritance with { ModelCatalog = ClientFamilyInheritanceMode.UseOwn },
            _ => inheritance
        };
}
