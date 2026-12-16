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
    public async ValueTask<AgentClientsConfigOverrides> ResolveChildClientsAsync(
        string agentId,
        AgentClientsConfigOverrides requested,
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
        var definitionClients = new AgentClientsConfig();
        var effective = inheritance;
        var lending = new List<ProviderClientFamily>();
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var mode = SubAgentRuntime.InheritanceFor(family, inheritance);
            var own = child.Clients.GetFamilyConfig(family);
            var hasOwn = own is not null &&
                (own.Provider is not null || ProviderClientConfigs.HasRuntimeOverride(own));
            // A caller whose client is an object has no provider settings to resolve; the object itself is lent.
            if (mode != ClientFamilyInheritanceMode.UseOwn &&
                (mode == ClientFamilyInheritanceMode.InheritResolved || !hasOwn) &&
                CallerUsesClientObject(family) &&
                !ProviderClientConfigs.Chooses(requested.GetFamilyConfig(family)))
            {
                lending.Add(family);
                effective = UseOwn(effective, family);
            }

            if (own is null || mode == ClientFamilyInheritanceMode.InheritResolved)
                continue;
            definitionClients = definitionClients.WithFamilyConfig(family, own);
            // A client object given to the definition is a client of its own, though it names no provider.
            if (own.Provider is null && hasOwn)
                effective = UseOwn(effective, family);
        }

        definition.Clients = definitionClients;
        var clients = SubAgentRuntime.ResolveChildClients(
            definition, new SubAgentRunConfig { Clients = requested, ClientInheritance = effective }, this);
        foreach (var family in lending)
            clients = await LendClientObjectAsync(family, clients, cancellationToken).ConfigureAwait(false);
        return clients;
    }

    private bool CallerUsesClientObject(ProviderClientFamily family)
    {
        if (family is not (ProviderClientFamily.Chat or ProviderClientFamily.Realtime or
            ProviderClientFamily.ImageGeneration or ProviderClientFamily.Embeddings or
            ProviderClientFamily.TextToSpeech or ProviderClientFamily.SpeechToText or ProviderClientFamily.HostedFiles or
            ProviderClientFamily.Decision or ProviderClientFamily.ModelCatalog))
            return false;
        if (RunConfig.Clients.GetFamilyConfig(family) is { } forRun && ProviderClientConfigs.Chooses(forRun))
            return ProviderClientConfigs.HasRuntimeOverride(forRun);
        return ParentConfig?.Clients.GetFamilyConfig(family) is { } parentFamily &&
            ProviderClientConfigs.HasRuntimeOverride(parentFamily);
    }

    private async ValueTask<AgentClientsConfigOverrides> LendClientObjectAsync(
        ProviderClientFamily family,
        AgentClientsConfigOverrides clients,
        CancellationToken cancellationToken)
    {
#pragma warning disable MEAI001
        if (family == ProviderClientFamily.Chat)
        {
            if (GetParentChatClient() is { } chat)
            {
                // The lent object keeps the identity the caller's turn runs it under.
                var chatIdentity = GetEffectiveChatClientHandle()?.ExecutionIdentity;
                Set<ChatClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IChatClient>?>.Of(ClientOverride<IChatClient>.Borrow(
                    chat, chatIdentity?.ProviderKey, chatIdentity?.BackendKey, chatIdentity?.OperationAdapterKey)) });
            }
            return clients;
        }
        if (ClientSet is not { } set)
            return clients;
        switch (family)
        {
            case ProviderClientFamily.Realtime:
                if (await set.ResolveFamilyAsync<IRealtimeClient>(family, cancellationToken).ConfigureAwait(false) is { } realtime)
                    Set<RealtimeClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IRealtimeClient>?>.Of(Borrow(realtime, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.ImageGeneration:
                if (await set.ResolveFamilyAsync<IImageGenerator>(family, cancellationToken).ConfigureAwait(false) is { } images)
                    Set<ImageGenerationClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IImageGenerator>?>.Of(Borrow(images, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.Embeddings:
                if (await set.ResolveFamilyAsync<IEmbeddingGenerator>(family, cancellationToken).ConfigureAwait(false) is { } embeddings)
                    Set<EmbeddingsClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IEmbeddingGenerator>?>.Of(Borrow(embeddings, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.TextToSpeech:
                if (await set.ResolveFamilyAsync<ITextToSpeechClient>(family, cancellationToken).ConfigureAwait(false) is { } speech)
                    Set<TextToSpeechClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<ITextToSpeechClient>?>.Of(Borrow(speech, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.SpeechToText:
                if (await set.ResolveFamilyAsync<ISpeechToTextClient>(family, cancellationToken).ConfigureAwait(false) is { } transcription)
                    Set<SpeechToTextClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<ISpeechToTextClient>?>.Of(Borrow(transcription, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.HostedFiles:
                if (await set.ResolveFamilyAsync<IHostedFileClient>(family, cancellationToken).ConfigureAwait(false) is { } files)
                    Set<HostedFilesClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IHostedFileClient>?>.Of(Borrow(files, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.Decision:
                if (await set.ResolveFamilyAsync<IDecisionClient>(family, cancellationToken).ConfigureAwait(false) is { } decisions)
                    Set<DecisionClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IDecisionClient>?>.Of(Borrow(decisions, set.GetExecutionIdentity(family))) });
                break;
            case ProviderClientFamily.ModelCatalog:
                if (await set.ResolveFamilyAsync<IModelCatalogClient>(family, cancellationToken).ConfigureAwait(false) is { } catalog)
                    Set<ModelCatalogClientConfigOverrides>(config => config with { Override = OverrideValue<ClientOverride<IModelCatalogClient>?>.Of(Borrow(catalog, set.GetExecutionIdentity(family))) });
                break;
        }
#pragma warning restore MEAI001
        return clients;

        // The lent object keeps the identity the caller resolved it under.
        static ClientOverride<TClient> Borrow<TClient>(TClient client, ProviderClientExecutionIdentity? identity)
            where TClient : class =>
            ClientOverride<TClient>.Borrow(
                client, identity?.ProviderKey, identity?.BackendKey, identity?.OperationAdapterKey);

        void Set<TOverrides>(Func<TOverrides, TOverrides> lend) where TOverrides : class, IProviderClientConfigOverrides, new()
        {
            var config = clients.GetFamilyConfig(family) as TOverrides ?? new TOverrides();
            clients = clients.WithFamilyConfig(family, lend(config));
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
