using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// What the server can run agents with, read once while connecting (<see cref="RemoteCompositionSnapshot"/>). The
/// composition is fixed when the server's runtime is built, so every read answers from the snapshot.
/// </summary>
internal sealed class RemoteAgentCompositionService(RemoteContext context) : IAgentCompositionService
{
    public IReadOnlyList<ProviderDescriptorDto> ListProviders() => context.Composition.Providers;

    public IReadOnlyList<ToolHarnessDescriptorDto> ListHarnesses() => context.Composition.Harnesses;

    public IReadOnlyList<MiddlewareDescriptorDto> ListMiddleware() => context.Composition.Middleware;

    public EventCatalogDto GetEvents() => context.Composition.Events;

    public InputCatalogDto GetInputs() => context.Composition.Inputs;

    /// <summary>
    /// Not available remotely: where the server finds a secret is the server's own business and no route exposes it.
    /// </summary>
    /// <exception cref="NotSupportedException">Always. The message starts with <c>Unsupported</c>.</exception>
    public ValueTask<string?> GetSecretSourceAsync(string secretName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Unsupported: a remote host does not expose where its secrets are found. Ask the server's own composition service.");
}
