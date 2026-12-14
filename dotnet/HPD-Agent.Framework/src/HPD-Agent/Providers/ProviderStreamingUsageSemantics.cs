using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// Resolves how a provider client's streaming usage updates are accumulated.
/// </summary>
/// <remarks>
/// Core keeps no per-provider table. Every client that streams <see cref="UsageContent"/> declares its
/// semantics itself by answering <c>GetService(typeof(ProviderStreamingUsageSemanticsDeclaration))</c>.
/// Shipped provider packages attach their declaration where they construct the client, next to the
/// evidence for it (see <c>docs-notes/provider-usage-semantics-audit.md</c>). A client that streams usage
/// without a declaration is an error: guessing would either throw on the second update or double count.
/// </remarks>
public static class ProviderStreamingUsageSemantics
{
    /// <summary>Returns the declared semantics, or throws when the client declared none for this family.</summary>
    public static UsageUpdateSemantics Resolve(
        string? providerKey,
        ProviderClientFamily family,
        ProviderStreamingUsageSemanticsDeclaration? declaration)
    {
        if (declaration is null)
        {
            throw new InvalidOperationException(
                $"Provider adapter '{providerKey ?? "<unknown>"}' streamed usage but declares no streaming usage " +
                $"semantics for '{family}'. The client must answer GetService(typeof({nameof(ProviderStreamingUsageSemanticsDeclaration)})).");
        }
        if (declaration.Family != family)
        {
            throw new InvalidOperationException(
                $"The adapter usage declaration '{declaration.AdapterId}' is for '{declaration.Family}', not '{family}'.");
        }
        return declaration.Semantics;
    }
}

/// <summary>
/// Adapter-owned declaration returned from an M.E.AI client's <c>GetService</c> surface.
/// </summary>
/// <param name="Family">The client family the declaration covers.</param>
/// <param name="Semantics">How the client's streamed <see cref="UsageContent"/> updates combine.</param>
/// <param name="AdapterId">The adapter that produces the updates, e.g. the SDK client and its version.</param>
/// <param name="FixtureId">The conformance fixture that pins the observed stream shape.</param>
public sealed record ProviderStreamingUsageSemanticsDeclaration(
    ProviderClientFamily Family,
    UsageUpdateSemantics Semantics,
    string AdapterId,
    string FixtureId);

/// <summary>Attaches a streaming usage declaration to a chat client without changing its behaviour.</summary>
public static class ProviderStreamingUsageSemanticsChatClientExtensions
{
    /// <summary>
    /// Returns a client that answers <c>GetService(typeof(ProviderStreamingUsageSemanticsDeclaration))</c>
    /// with <paramref name="declaration"/> and otherwise delegates to <paramref name="client"/>.
    /// </summary>
    public static IChatClient WithStreamingUsageSemantics(
        this IChatClient client,
        ProviderStreamingUsageSemanticsDeclaration declaration)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(declaration);
        if (declaration.Family != ProviderClientFamily.Chat)
            throw new ArgumentException("A chat client can only carry a chat-family usage declaration.", nameof(declaration));
        return new StreamingUsageDeclaringChatClient(client, declaration);
    }

    private sealed class StreamingUsageDeclaringChatClient(
        IChatClient innerClient,
        ProviderStreamingUsageSemanticsDeclaration declaration) : DelegatingChatClient(innerClient)
    {
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            return serviceKey is null && serviceType == typeof(ProviderStreamingUsageSemanticsDeclaration)
                ? declaration
                : base.GetService(serviceType, serviceKey);
        }
    }
}
