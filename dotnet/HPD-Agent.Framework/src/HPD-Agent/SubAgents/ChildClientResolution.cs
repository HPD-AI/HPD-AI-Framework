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
    public async ValueTask<AgentClientsConfig> ResolveChildClientsAsync(
        string agentId,
        AgentClientsConfig requested,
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

        var definition = new AgentConfig();
        definition.Clients.Transport = child.Clients.Transport;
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
            definition.Clients.SetFamilyConfig(family, own);
            // A client object given to the definition is a client of its own, though it names no provider.
            if (own.Provider is null && hasOwn)
                effective = UseOwn(effective, family);
        }

        var clients = SubAgentRuntime.ResolveChildClients(
            definition, new SubAgentRunConfig { Clients = requested, ClientInheritance = effective }, this);
        foreach (var family in lending)
            LendClientObject(family, clients);
        return clients;
    }

    private static bool Chooses(ProviderClientConfig? config) =>
        config is not null && (config.Provider is not null || SubAgentClientSelections.HasRuntimeOverride(config));

    private bool CallerUsesClientObject(ProviderClientFamily family)
    {
        if (family is not (ProviderClientFamily.Chat or ProviderClientFamily.Realtime or
            ProviderClientFamily.ImageGeneration or ProviderClientFamily.Embeddings or
            ProviderClientFamily.TextToSpeech or ProviderClientFamily.SpeechToText or ProviderClientFamily.HostedFiles))
            return false;
        var callers = RunConfig.Clients.GetFamilyConfig(family) is { } forRun && Chooses(forRun)
            ? forRun
            : ParentConfig?.Clients.GetFamilyConfig(family);
        return callers is not null && SubAgentClientSelections.HasRuntimeOverride(callers);
    }

    private void LendClientObject(ProviderClientFamily family, AgentClientsConfig clients)
    {
#pragma warning disable MEAI001
        switch (family)
        {
            case ProviderClientFamily.Chat when GetParentChatClient() is { } chat:
                // The lent object keeps the identity the caller's turn runs it under.
                var identity = GetEffectiveChatClientHandle()?.ExecutionIdentity;
                Set<ChatClientConfig>(config => config.Override = ClientOverride<IChatClient>.Borrow(
                    chat, identity?.ProviderKey, identity?.BackendKey, identity?.OperationAdapterKey));
                break;
            case ProviderClientFamily.Realtime when ClientSet?.Realtime is { } realtime:
                Set<RealtimeClientConfig>(config => config.Override = ClientOverride<IRealtimeClient>.Borrow(realtime));
                break;
            case ProviderClientFamily.ImageGeneration when ClientSet?.ImageGenerator is { } images:
                Set<ImageGenerationClientConfig>(
                    config => config.Override = ClientOverride<IImageGenerator>.Borrow(images));
                break;
            case ProviderClientFamily.Embeddings when ClientSet?.EmbeddingGenerator is { } embeddings:
                Set<EmbeddingsClientConfig>(
                    config => config.Override = ClientOverride<IEmbeddingGenerator>.Borrow(embeddings));
                break;
            case ProviderClientFamily.TextToSpeech when ClientSet?.TextToSpeech is { } speech:
                Set<TextToSpeechClientConfig>(
                    config => config.Override = ClientOverride<ITextToSpeechClient>.Borrow(speech));
                break;
            case ProviderClientFamily.SpeechToText when ClientSet?.SpeechToText is { } transcription:
                Set<SpeechToTextClientConfig>(
                    config => config.Override = ClientOverride<ISpeechToTextClient>.Borrow(transcription));
                break;
            case ProviderClientFamily.HostedFiles when ClientSet?.HostedFiles is { } files:
                Set<HostedFilesClientConfig>(
                    config => config.Override = ClientOverride<IHostedFileClient>.Borrow(files));
                break;
        }
#pragma warning restore MEAI001

        void Set<TConfig>(Action<TConfig> lend) where TConfig : ProviderClientConfig, new()
        {
            var config = clients.GetFamilyConfig(family) as TConfig ?? new TConfig();
            lend(config);
            clients.SetFamilyConfig(family, config);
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
            _ => inheritance
        };
}
