namespace HPD.Media.LiveKit;

/// <summary>The server refused a request made through the signal connection (LiveKit <c>RequestResponse</c>).</summary>
public sealed class LiveKitRequestException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="LiveKitRequestException"/> class.</summary>
    /// <param name="error">Why the server refused.</param>
    /// <param name="message">A description with the server's explanation.</param>
    public LiveKitRequestException(LiveKitRequestError error, string message)
        : base(message)
    {
        Error = error;
    }

    /// <summary>Gets why the server refused.</summary>
    public LiveKitRequestError Error { get; }
}
