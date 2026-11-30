namespace HPD.Media.LiveKit;

/// <summary>The error codes of the LiveKit server API (Twirp error codes, <c>twitchtv/twirp</c> <c>errors.go</c>).</summary>
public enum LiveKitServerErrorCode
{
    /// <summary>An error the server did not classify, or a code this client does not know (<c>unknown</c>).</summary>
    Unknown,

    /// <summary>The request was canceled (<c>canceled</c>).</summary>
    Canceled,

    /// <summary>A request field is invalid (<c>invalid_argument</c>).</summary>
    InvalidArgument,

    /// <summary>The request body could not be decoded (<c>malformed</c>).</summary>
    Malformed,

    /// <summary>The operation did not finish in time (<c>deadline_exceeded</c>), on the server or for this client.</summary>
    DeadlineExceeded,

    /// <summary>The room, participant, track or SIP trunk does not exist (<c>not_found</c>).</summary>
    NotFound,

    /// <summary>The server does not serve the method (<c>bad_route</c>): the URL is not a LiveKit server, or the server is too old.</summary>
    BadRoute,

    /// <summary>The object already exists (<c>already_exists</c>).</summary>
    AlreadyExists,

    /// <summary>The token's grants do not allow the method (<c>permission_denied</c>).</summary>
    PermissionDenied,

    /// <summary>The server refused the token: unknown API key, wrong secret, expired, or lacking a grant (<c>unauthenticated</c>).</summary>
    Unauthenticated,

    /// <summary>A limit was reached, such as a busy SIP destination (<c>resource_exhausted</c>).</summary>
    ResourceExhausted,

    /// <summary>The system is not in a state the operation needs (<c>failed_precondition</c>).</summary>
    FailedPrecondition,

    /// <summary>The operation was aborted (<c>aborted</c>).</summary>
    Aborted,

    /// <summary>A value is out of range (<c>out_of_range</c>).</summary>
    OutOfRange,

    /// <summary>The server does not implement the operation (<c>unimplemented</c>).</summary>
    Unimplemented,

    /// <summary>The server failed (<c>internal</c>), such as SIP without the server's Redis.</summary>
    Internal,

    /// <summary>The server, or this client's connection to it, is unavailable (<c>unavailable</c>); retried for idempotent methods.</summary>
    Unavailable,

    /// <summary>Data was lost (<c>dataloss</c>).</summary>
    DataLoss
}

/// <summary>
/// A LiveKit server API call failed: the server answered with a Twirp error, or could not be reached in time.
/// <see cref="Code"/> says why; the common cases also have their own properties (<see cref="IsNotFound"/>,
/// <see cref="IsAlreadyExists"/>, <see cref="IsPermissionDenied"/>, <see cref="IsUnauthenticated"/>, <see cref="IsUnavailable"/>).
/// </summary>
public sealed class LiveKitServerException : Exception
{
    private static readonly IReadOnlyDictionary<string, string> NoMetadata = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="LiveKitServerException"/> class.</summary>
    /// <param name="method">The method that failed, such as <c>RoomService/CreateRoom</c>.</param>
    /// <param name="code">Why it failed.</param>
    /// <param name="serverMessage">The server's message (Twirp <c>msg</c>), or this client's description of a transport failure.</param>
    /// <param name="statusCode">The HTTP status of the answer, or null when none arrived.</param>
    /// <param name="metadata">The Twirp error metadata (<c>meta</c>), or null.</param>
    /// <param name="innerException">The transport failure, or null.</param>
    public LiveKitServerException(
        string method,
        LiveKitServerErrorCode code,
        string serverMessage,
        int? statusCode = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        Exception? innerException = null)
        : base($"LiveKit {method} failed ({CodeName(code)}{(statusCode is { } status ? ", HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "")}): {serverMessage}", innerException)
    {
        Method = method;
        Code = code;
        ServerMessage = serverMessage;
        StatusCode = statusCode;
        Metadata = metadata ?? NoMetadata;
    }

    /// <summary>Gets the method that failed, such as <c>RoomService/CreateRoom</c> or <c>SIP/CreateSIPParticipant</c>.</summary>
    public string Method { get; }

    /// <summary>Gets why the call failed.</summary>
    public LiveKitServerErrorCode Code { get; }

    /// <summary>Gets the server's message, or this client's description of a transport failure.</summary>
    public string ServerMessage { get; }

    /// <summary>Gets the HTTP status of the answer, or null when no answer arrived (a transport failure or a timeout).</summary>
    public int? StatusCode { get; }

    /// <summary>Gets the Twirp error metadata (<c>meta</c>); empty when the server sent none.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>Gets a value indicating whether the room, participant, track or SIP trunk does not exist.</summary>
    public bool IsNotFound => Code == LiveKitServerErrorCode.NotFound;

    /// <summary>Gets a value indicating whether the object already exists.</summary>
    public bool IsAlreadyExists => Code == LiveKitServerErrorCode.AlreadyExists;

    /// <summary>Gets a value indicating whether the token's grants do not allow the method.</summary>
    public bool IsPermissionDenied => Code == LiveKitServerErrorCode.PermissionDenied;

    /// <summary>Gets a value indicating whether the server refused the token (API key or secret wrong, or a grant missing).</summary>
    public bool IsUnauthenticated => Code == LiveKitServerErrorCode.Unauthenticated;

    /// <summary>Gets a value indicating whether the server, or the connection to it, was unavailable.</summary>
    public bool IsUnavailable => Code == LiveKitServerErrorCode.Unavailable;

    /// <summary>The Twirp name of a code (<c>not_found</c>).</summary>
    public static string CodeName(LiveKitServerErrorCode code) => code switch
    {
        LiveKitServerErrorCode.Canceled => "canceled",
        LiveKitServerErrorCode.InvalidArgument => "invalid_argument",
        LiveKitServerErrorCode.Malformed => "malformed",
        LiveKitServerErrorCode.DeadlineExceeded => "deadline_exceeded",
        LiveKitServerErrorCode.NotFound => "not_found",
        LiveKitServerErrorCode.BadRoute => "bad_route",
        LiveKitServerErrorCode.AlreadyExists => "already_exists",
        LiveKitServerErrorCode.PermissionDenied => "permission_denied",
        LiveKitServerErrorCode.Unauthenticated => "unauthenticated",
        LiveKitServerErrorCode.ResourceExhausted => "resource_exhausted",
        LiveKitServerErrorCode.FailedPrecondition => "failed_precondition",
        LiveKitServerErrorCode.Aborted => "aborted",
        LiveKitServerErrorCode.OutOfRange => "out_of_range",
        LiveKitServerErrorCode.Unimplemented => "unimplemented",
        LiveKitServerErrorCode.Internal => "internal",
        LiveKitServerErrorCode.Unavailable => "unavailable",
        LiveKitServerErrorCode.DataLoss => "dataloss",
        _ => "unknown"
    };

    /// <summary>Parses a Twirp code name; an unknown name is <see cref="LiveKitServerErrorCode.Unknown"/>.</summary>
    internal static LiveKitServerErrorCode ParseCode(string? name) => name switch
    {
        "canceled" => LiveKitServerErrorCode.Canceled,
        "invalid_argument" => LiveKitServerErrorCode.InvalidArgument,
        "malformed" => LiveKitServerErrorCode.Malformed,
        "deadline_exceeded" => LiveKitServerErrorCode.DeadlineExceeded,
        "not_found" => LiveKitServerErrorCode.NotFound,
        "bad_route" => LiveKitServerErrorCode.BadRoute,
        "already_exists" => LiveKitServerErrorCode.AlreadyExists,
        "permission_denied" => LiveKitServerErrorCode.PermissionDenied,
        "unauthenticated" => LiveKitServerErrorCode.Unauthenticated,
        "resource_exhausted" => LiveKitServerErrorCode.ResourceExhausted,
        "failed_precondition" => LiveKitServerErrorCode.FailedPrecondition,
        "aborted" => LiveKitServerErrorCode.Aborted,
        "out_of_range" => LiveKitServerErrorCode.OutOfRange,
        "unimplemented" => LiveKitServerErrorCode.Unimplemented,
        "internal" => LiveKitServerErrorCode.Internal,
        "unavailable" => LiveKitServerErrorCode.Unavailable,
        "dataloss" => LiveKitServerErrorCode.DataLoss,
        _ => LiveKitServerErrorCode.Unknown
    };

    /// <summary>
    /// The code of an answer that is not a Twirp error body (the server's authentication middleware answers 401 with plain
    /// text; proxies answer 502-504), from its HTTP status as Twirp maps codes to statuses.
    /// </summary>
    internal static LiveKitServerErrorCode FromHttpStatus(int status) => status switch
    {
        400 => LiveKitServerErrorCode.InvalidArgument,
        401 => LiveKitServerErrorCode.Unauthenticated,
        403 => LiveKitServerErrorCode.PermissionDenied,
        404 => LiveKitServerErrorCode.BadRoute,
        408 => LiveKitServerErrorCode.DeadlineExceeded,
        409 => LiveKitServerErrorCode.AlreadyExists,
        412 => LiveKitServerErrorCode.FailedPrecondition,
        429 => LiveKitServerErrorCode.ResourceExhausted,
        499 => LiveKitServerErrorCode.Canceled,
        501 => LiveKitServerErrorCode.Unimplemented,
        502 or 503 => LiveKitServerErrorCode.Unavailable,
        504 => LiveKitServerErrorCode.DeadlineExceeded,
        >= 500 => LiveKitServerErrorCode.Internal,
        _ => LiveKitServerErrorCode.Unknown
    };
}
