#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Calls;

/// <summary>What <see cref="CallVideo"/> logs, in the package's event ids.</summary>
internal static partial class CallVideoLog
{
    [LoggerMessage(EventId = 1100, EventName = "VideoReceiveRequestValueIgnored", Level = LogLevel.Warning,
        Message = "Call {CallId}: a value of a video receive request is out of bounds and ignored (sizes 16 to 8192, frame rates 0.1 to 120).")]
    public static partial void RequestValueIgnored(ILogger logger, string callId);
}
