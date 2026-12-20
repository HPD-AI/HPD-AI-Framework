#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion;

/// <summary>
/// Log events of the congestion package, categories <c>HPD.Media.Congestion.CongestionController</c>,
/// <c>HPD.Media.Congestion.BitrateAllocator</c> and <c>HPD.Media.Congestion.RtcpCircuitBreaker</c>.
/// </summary>
/// <remarks>
/// <b>Event ids.</b> The package owns 7000-7049: 7000-7009 the controller, 7010-7019 the allocator, 7020-7029 the circuit breaker.
/// <b>Levels.</b> Warning reports a breaker action; Debug everything else. Events are written on a state change only, never per
/// packet, and never while a lock is held. Payloads and addresses are never logged.
/// </remarks>
internal static partial class CongestionLog
{
    public const string ControllerCategory = "HPD.Media.Congestion.CongestionController";

    public const string AllocatorCategory = "HPD.Media.Congestion.BitrateAllocator";

    public const string BreakerCategory = "HPD.Media.Congestion.RtcpCircuitBreaker";

    [LoggerMessage(EventId = 7000, EventName = "CongestionStateChanged", Level = LogLevel.Debug,
        Message = "Congestion controller: state {State}, limit {Limit}, target {TargetBitrate} bit/s.")]
    public static partial void StateChanged(ILogger logger, BandwidthState state, BandwidthLimit limit, long targetBitrate);

    [LoggerMessage(EventId = 7001, EventName = "CongestionRouteChanged", Level = LogLevel.Debug,
        Message = "Congestion controller: the network route changed; the estimate restarts at {StartBitrate} bit/s.")]
    public static partial void RouteChanged(ILogger logger, long startBitrate);

    [LoggerMessage(EventId = 7002, EventName = "CongestionFeedbackLost", Level = LogLevel.Debug,
        Message = "Congestion controller: no congestion feedback for {Silence} while sending; the target is held at {TargetBitrate} bit/s.")]
    public static partial void FeedbackLost(ILogger logger, TimeSpan silence, long targetBitrate);

    [LoggerMessage(EventId = 7003, EventName = "CongestionFeedbackHalved", Level = LogLevel.Debug,
        Message = "Congestion controller: no congestion feedback for {Silence}; the target halves to {TargetBitrate} bit/s.")]
    public static partial void FeedbackHalved(ILogger logger, TimeSpan silence, long targetBitrate);

    [LoggerMessage(EventId = 7004, EventName = "CongestionFeedbackResumed", Level = LogLevel.Debug,
        Message = "Congestion controller: congestion feedback resumed at target {TargetBitrate} bit/s.")]
    public static partial void FeedbackResumed(ILogger logger, long targetBitrate);

    [LoggerMessage(EventId = 7010, EventName = "AllocatorPausedChanged", Level = LogLevel.Debug,
        Message = "Bitrate allocator: {Paused} of {Senders} senders are paused at target {TargetBitrate} bit/s.")]
    public static partial void PausedChanged(ILogger logger, int paused, int senders, long targetBitrate);

    [LoggerMessage(EventId = 7020, EventName = "CircuitBreakerTripped", Level = LogLevel.Warning,
        Message = "RTP circuit breaker tripped ({Reason}): {Action}; a restart on the same path should wait {RestartDelay}.")]
    public static partial void BreakerTripped(ILogger logger, CircuitBreakerReason reason, CircuitBreakerAction action, TimeSpan restartDelay);

    [LoggerMessage(EventId = 7021, EventName = "CircuitBreakerRecovered", Level = LogLevel.Debug,
        Message = "RTP circuit breaker: the reduced rate resolved the congestion; normal sending resumes.")]
    public static partial void BreakerRecovered(ILogger logger);

    [LoggerMessage(EventId = 7022, EventName = "CircuitBreakerArmed", Level = LogLevel.Debug,
        Message = "RTP circuit breaker armed ({Arming}).")]
    public static partial void BreakerArmed(ILogger logger, CircuitBreakerArming arming);
}
