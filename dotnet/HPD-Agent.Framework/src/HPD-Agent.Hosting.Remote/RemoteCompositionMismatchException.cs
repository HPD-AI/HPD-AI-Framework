namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// The connected server's event or input catalog differs from the local composition, so events or inputs would not
/// round-trip. Thrown while connecting.
/// </summary>
public sealed class RemoteCompositionMismatchException : InvalidOperationException
{
    /// <summary>Creates the exception for one catalog.</summary>
    /// <param name="catalog">The catalog that differs: <c>events</c> or <c>inputs</c>.</param>
    /// <param name="localDigest">The local composition's digest.</param>
    /// <param name="remoteDigest">The server's digest.</param>
    public RemoteCompositionMismatchException(string catalog, string localDigest, string remoteDigest)
        : base(
            $"The server's {catalog} composition (digest '{remoteDigest}') differs from the local one (digest '{localDigest}'). " +
            "Build the client against the same modules as the server, or pass the matching composition in RemoteHostingOptions.")
    {
        Catalog = catalog;
        LocalDigest = localDigest;
        RemoteDigest = remoteDigest;
    }

    /// <summary>Gets the catalog that differs: <c>events</c> or <c>inputs</c>.</summary>
    public string Catalog { get; }

    /// <summary>Gets the local composition's digest.</summary>
    public string LocalDigest { get; }

    /// <summary>Gets the server's digest.</summary>
    public string RemoteDigest { get; }
}
