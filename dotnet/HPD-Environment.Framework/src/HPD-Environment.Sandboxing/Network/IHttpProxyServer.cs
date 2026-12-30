namespace HPD.Environment.Sandboxing.Network;

/// <summary>
/// HTTP/HTTPS proxy server interface for domain filtering.
/// </summary>
internal interface IHttpProxyServer : IAsyncDisposable
{
    /// <summary>
    /// The port the proxy is listening on.
    /// </summary>
    int Port { get; }

    /// <summary>
    /// Starts the proxy server.
    /// </summary>
    /// <param name="cancellationToken">Only for starting; the server runs until it is disposed.</param>
    /// <returns>The port the proxy is listening on</returns>
    Task<int> StartAsync(CancellationToken cancellationToken = default);
}
