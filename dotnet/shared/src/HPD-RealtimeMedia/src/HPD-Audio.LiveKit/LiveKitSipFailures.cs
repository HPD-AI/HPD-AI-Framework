using HPD.Audio.Calls;
using HPD.Media.LiveKit;

namespace HPD.Audio.LiveKit;

/// <summary>How LiveKit server API failures of SIP operations map to call failures.</summary>
internal static class LiveKitSipFailures
{
    /// <summary>
    /// The failure of a transfer LiveKit SIP could not complete. The server derives the code from the SIP status of the
    /// REFER's outcome (LiveKit SIP <c>pkg/errors</c>): busy is <c>resource_exhausted</c>, no answer (or the ringing timeout)
    /// <c>deadline_exceeded</c>, 404 <c>not_found</c>, 403 <c>permission_denied</c>; a refused token is <c>unauthenticated</c>.
    /// </summary>
    public static AudioCallFailure ForTransfer(LiveKitServerException exception) => exception.Code switch
    {
        LiveKitServerErrorCode.ResourceExhausted => AudioCallFailure.RemoteBusy,
        LiveKitServerErrorCode.DeadlineExceeded => AudioCallFailure.NoAnswer,
        LiveKitServerErrorCode.NotFound => AudioCallFailure.NotFound,
        LiveKitServerErrorCode.PermissionDenied or LiveKitServerErrorCode.FailedPrecondition or LiveKitServerErrorCode.Unimplemented or LiveKitServerErrorCode.Aborted =>
            AudioCallFailure.Declined,
        LiveKitServerErrorCode.Unauthenticated => AudioCallFailure.AuthenticationFailed,
        LiveKitServerErrorCode.InvalidArgument or LiveKitServerErrorCode.Malformed or LiveKitServerErrorCode.OutOfRange => AudioCallFailure.InvalidRequest,
        LiveKitServerErrorCode.Canceled => AudioCallFailure.InvalidState,
        _ => AudioCallFailure.Unreachable
    };

    /// <summary>
    /// The failure of a call LiveKit refused to place (<c>CreateSIPParticipant</c>): an unknown trunk or a refused token is
    /// a configuration error of the route (<see cref="AudioCallFailure.InvalidRequest"/>,
    /// <see cref="AudioCallFailure.AuthenticationFailed"/>), an invalid number <see cref="AudioCallFailure.InvalidRequest"/>,
    /// and everything else (SIP not connected, limits, the server unreachable) <see cref="AudioCallFailure.Unreachable"/>.
    /// </summary>
    public static AudioCallFailure ForDial(LiveKitServerException exception) => exception.Code switch
    {
        LiveKitServerErrorCode.NotFound or LiveKitServerErrorCode.InvalidArgument or LiveKitServerErrorCode.Malformed or LiveKitServerErrorCode.OutOfRange =>
            AudioCallFailure.InvalidRequest,
        LiveKitServerErrorCode.Unauthenticated or LiveKitServerErrorCode.PermissionDenied => AudioCallFailure.AuthenticationFailed,
        _ => AudioCallFailure.Unreachable
    };

    /// <summary>Gets whether a dial failure is the route's configuration (the trunk id, the API key's grants), logged as an error.</summary>
    public static bool IsConfigurationError(LiveKitServerException exception) =>
        exception.Code is LiveKitServerErrorCode.NotFound or LiveKitServerErrorCode.Unauthenticated or LiveKitServerErrorCode.PermissionDenied;
}
