namespace HPD.Media.LiveKit;

/// <summary>Why joining a LiveKit room failed.</summary>
public enum LiveKitJoinFailure
{
    /// <summary>The token was missing, malformed, expired, signed with an unknown key, or lacks the room join grant (HTTP 401 or 403).</summary>
    Unauthorized = 0,

    /// <summary>The room does not exist and the token may not create it (HTTP 404).</summary>
    RoomNotFound = 1,

    /// <summary>A server or room limit was reached, such as the participant limit or the node's capacity (HTTP 429 or 503).</summary>
    ServerLimit = 2,

    /// <summary>
    /// The server refused the join: it rejected the request (HTTP 400 or a server error), answered the signal connection
    /// with a leave request, sent something other than a join response first, or broke the signal protocol.
    /// </summary>
    Refused = 3,

    /// <summary>The server could not be reached, or did not answer in time.</summary>
    Unreachable = 4
}

/// <summary>Joining a LiveKit room failed; <see cref="Failure"/> says why.</summary>
public sealed class LiveKitJoinException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="LiveKitJoinException"/> class.</summary>
    /// <param name="failure">Why the join failed.</param>
    /// <param name="message">A description, with the server's own explanation when it gave one.</param>
    /// <param name="statusCode">The HTTP status of the failed upgrade or of the validate request, or null.</param>
    /// <param name="innerException">The underlying error, or null.</param>
    public LiveKitJoinException(LiveKitJoinFailure failure, string message, int? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    /// <summary>Gets why the join failed.</summary>
    public LiveKitJoinFailure Failure { get; }

    /// <summary>Gets the HTTP status the server answered with, or null when it gave none.</summary>
    public int? StatusCode { get; }

    /// <summary>Gets the action of the leave request the server answered the signal connection with, or null.</summary>
    internal LiveKitLeaveAction? LeaveAction { get; set; }

    /// <summary>Gets the reason of the leave request the server answered the signal connection with.</summary>
    internal LiveKitDisconnectReason LeaveReason { get; set; }
}
