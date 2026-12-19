using HPD.Calls;
using HPD.Media.LiveKit;

namespace HPD.Calls.LiveKit;

/// <summary>How LiveKit server API failures of SIP operations map to call failures.</summary>
internal static class LiveKitSipFailures
{
    /// <summary>
    /// The failure of a transfer LiveKit SIP could not complete. The server derives the code from the SIP status of the
    /// REFER's outcome (LiveKit SIP <c>pkg/errors</c>): busy is <c>resource_exhausted</c>, no answer (or the ringing timeout)
    /// <c>deadline_exceeded</c>, 404 <c>not_found</c>, 403 <c>permission_denied</c>; a refused token is <c>unauthenticated</c>.
    /// </summary>
    public static CallFailure ForTransfer(LiveKitServerException exception) => exception.Code switch
    {
        LiveKitServerErrorCode.ResourceExhausted => CallFailure.RemoteBusy,
        LiveKitServerErrorCode.DeadlineExceeded => CallFailure.NoAnswer,
        LiveKitServerErrorCode.NotFound => CallFailure.NotFound,
        LiveKitServerErrorCode.PermissionDenied or LiveKitServerErrorCode.FailedPrecondition or LiveKitServerErrorCode.Unimplemented or LiveKitServerErrorCode.Aborted =>
            CallFailure.Declined,
        LiveKitServerErrorCode.Unauthenticated => CallFailure.AuthenticationFailed,
        LiveKitServerErrorCode.InvalidArgument or LiveKitServerErrorCode.Malformed or LiveKitServerErrorCode.OutOfRange => CallFailure.InvalidRequest,
        LiveKitServerErrorCode.Canceled => CallFailure.InvalidState,
        _ => CallFailure.Unreachable
    };

    /// <summary>
    /// The failure of a call LiveKit refused to place (<c>CreateSIPParticipant</c>): an unknown trunk or a refused token is
    /// a configuration error of the route (<see cref="CallFailure.InvalidRequest"/>,
    /// <see cref="CallFailure.AuthenticationFailed"/>), an invalid number <see cref="CallFailure.InvalidRequest"/>,
    /// and everything else (SIP not connected, limits, the server unreachable) <see cref="CallFailure.Unreachable"/>.
    /// </summary>
    public static CallFailure ForDial(LiveKitServerException exception) => exception.Code switch
    {
        LiveKitServerErrorCode.NotFound or LiveKitServerErrorCode.InvalidArgument or LiveKitServerErrorCode.Malformed or LiveKitServerErrorCode.OutOfRange =>
            CallFailure.InvalidRequest,
        LiveKitServerErrorCode.Unauthenticated or LiveKitServerErrorCode.PermissionDenied => CallFailure.AuthenticationFailed,
        _ => CallFailure.Unreachable
    };

    /// <summary>Gets whether a dial failure is the route's configuration (the trunk id, the API key's grants), logged as an error.</summary>
    public static bool IsConfigurationError(LiveKitServerException exception) =>
        exception.Code is LiveKitServerErrorCode.NotFound or LiveKitServerErrorCode.Unauthenticated or LiveKitServerErrorCode.PermissionDenied;
}
