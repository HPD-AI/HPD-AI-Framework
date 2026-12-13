using HPD.Agent.Client;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Remote;
using HPD.Agent.TUI.Sample.Providers;
using HPD.Agent.TUI.Threads;

namespace HPD.Agent.TUI.Sample.Shell;

/// <summary>
/// What a mode runs the chat app over: one <see cref="HPDAgentHostingServices"/> bundle, and what /model offers. This is
/// the only place the sample decides whether the services are in-process or remote; <see cref="ChatApp"/> and the
/// commands see only the bundle.
/// </summary>
internal sealed class ChatBackend : IAsyncDisposable
{
    private readonly Func<ValueTask>? _dispose;

    private ChatBackend(
        HPDAgentHostingServices services,
        string agentId,
        string mode,
        IModelSource? models,
        ProviderSetup? providers,
        Func<ValueTask>? dispose,
        string? agentModel = null)
    {
        AgentModel = agentModel;
        Services = services;
        AgentId = agentId;
        Mode = mode;
        Models = models;
        Providers = providers;
        _dispose = dispose;
    }

    public HPDAgentHostingServices Services { get; }

    /// <summary>The agent that answers a draft thread.</summary>
    public string AgentId { get; }

    /// <summary>The model the agent itself is configured with, when the server reports it.</summary>
    public string? AgentModel { get; }

    /// <summary>Shown in the welcome line.</summary>
    public string Mode { get; }

    /// <summary>The source of /model's providers and models; null when the mode has none.</summary>
    public IModelSource? Models { get; }

    /// <summary>The local providers behind /providers; null when the providers are not this machine's (connect).</summary>
    public ProviderSetup? Providers { get; }

    /// <summary>The services of a runtime in this process. The backend disposes the host.</summary>
    public static ChatBackend InProcess(HPDAgentHost host, ProviderSetup providers, string agentId, string mode)
        => new(HPDAgentHostingServices.Create(host), agentId, mode, providers.Catalog, providers, host.DisposeAsync);

    /// <summary>
    /// The services of a server over HTTP. Fails (<see cref="ConnectException"/>) when the server cannot be reached or
    /// its composition does not match this app's. <paramref name="agentId"/> null uses the server's default agent.
    /// </summary>
    public static async Task<ChatBackend> ConnectAsync(
        Uri url,
        IReadOnlyDictionary<string, string> headers,
        string? agentId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        // The app owns the client so it can dispose it (a caller's client stays the caller's); the bundle itself has no lifetime.
        var http = httpClient ?? new HttpClient();
        var owned = httpClient is null;
        var options = new RemoteHostingOptions { HttpClient = http, ProviderComposition = ProviderSetup.Composition };
        foreach (var (name, value) in headers)
            options.Headers[name] = value;

        try
        {
            var services = await HPDAgentHostingServices.ConnectAsync(url, options, cancellationToken);
            var agents = await services.Agents.ListAgentsAsync(cancellationToken);
            var agent = agentId is null
                ? agents.FirstOrDefault(static agent => agent.IsDefault) ?? agents.FirstOrDefault()
                : agents.FirstOrDefault(agent => agent.Id == agentId);
            if (agent is null)
                throw new ConnectException(agentId is null
                    ? $"{url} has no agents."
                    : $"{url} has no agent '{agentId}' (it has: {string.Join(", ", agents.Select(static agent => agent.Id))}).");
            return new ChatBackend(services, agent.Id, "connect", new CompositionModelSource(services.Composition), null, () => { if (owned) http.Dispose(); return ValueTask.CompletedTask; }, agent.Config.Clients?.Chat?.ModelName);
        }
        catch (ConnectException)
        {
            if (owned) http.Dispose();
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or RemoteCompositionMismatchException
                                              or HpdAgentApiException
                                          || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (owned) http.Dispose();
            throw new ConnectException($"Could not connect to {url}: {exception.Message}");
        }
        catch
        {
            if (owned) http.Dispose();
            throw;
        }
    }

    public ChatSettings Settings(ThreadTarget target, SelectedModel model)
        => new(Services, AgentId, target, Mode, model, Models, Providers);

    public async ValueTask DisposeAsync()
    {
        if (_dispose is { } dispose)
            await dispose();
    }
}

/// <summary>A connect failure the user can read as is.</summary>
internal sealed class ConnectException(string message) : Exception(message);
