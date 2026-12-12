using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Connects the hosting services to a remote HPD Agent server.</summary>
public static class HPDAgentHostingServicesRemoteExtensions
{
    extension(HPDAgentHostingServices)
    {
        /// <summary>
        /// Connects to an HPD Agent server over HTTP and returns the same hosting-service bundle the in-process
        /// <see cref="HPDAgentHostingServices.Create"/> returns, so the agent glue runs unchanged against either.
        /// </summary>
        /// <param name="baseAddress">The API root, including any route prefix the server maps it under.</param>
        /// <param name="options">Headers, HTTP client, retry and composition settings; null uses the defaults.</param>
        /// <param name="cancellationToken">Cancels connecting.</param>
        /// <remarks>
        /// Connecting reads the server's composition (<c>/composition/*</c>) and compares its event and input digests
        /// with the local composition. A failed result is decoded exactly as the in-process service returns it. The
        /// bundle has no lifetime of its own: pass <see cref="RemoteHostingOptions.HttpClient"/> to own the connection.
        /// </remarks>
        /// <exception cref="RemoteCompositionMismatchException">The server's compositions differ from the local ones.</exception>
        public static async Task<HPDAgentHostingServices> ConnectAsync(
            Uri baseAddress,
            RemoteHostingOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var context = await RemoteContext.ConnectAsync(baseAddress, options ?? new RemoteHostingOptions(), cancellationToken)
                .ConfigureAwait(false);
            return new HPDAgentHostingServices(
                new RemoteAgentSessionService(context),
                new RemoteAgentThreadService(context),
                new RemoteAgentThreadExecutionService(context),
                new RemoteAgentContentService(context),
                new RemoteAgentDefinitionService(context),
                new RemoteAgentMiddlewareResponseService(context),
                new RemoteAgentStreamingService(context),
                new RemoteAgentCapabilityService(context),
                new RemoteAgentCompositionService(context),
                new RemoteProviderAccountManagementService(context));
        }
    }
}
