#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of registrations: ids 2100-2149 (see <see cref="SipLogCategories"/>).</summary>
/// <remarks>Warnings name the registration by its domain; the full address of record appears only at Debug.</remarks>
internal static partial class SipRegistrationLog
{
    [LoggerMessage(EventId = 2100, EventName = "SipRegistrationKeepAliveFailed", Level = LogLevel.Warning,
        Message = "SIP registration at {Domain}: the keep-alive to {RemoteEndPoint} failed ({Failure}); re-registering.")]
    public static partial void KeepAliveFailed(ILogger logger, string domain, IPEndPoint remoteEndPoint, SipKeepAliveFailure failure);

    [LoggerMessage(EventId = 2101, EventName = "SipRegistrationFaulted", Level = LogLevel.Warning,
        Message = "SIP registration at {Domain} failed unexpectedly.")]
    public static partial void RegistrationFaulted(ILogger logger, Exception exception, string domain);

    [LoggerMessage(EventId = 2102, EventName = "SipUnregistrationFailed", Level = LogLevel.Warning,
        Message = "SIP unregistration at {Domain} failed.")]
    public static partial void UnregistrationFailed(ILogger logger, Exception exception, string domain);

    [LoggerMessage(EventId = 2103, EventName = "SipRegistrationFailingRepeatedly", Level = LogLevel.Warning,
        Message = "SIP registration at {Domain} has failed {FailureCount} times in a row (last status {StatusCode}); retrying in {RetryDelay}.")]
    public static partial void RegistrationFailingRepeatedly(ILogger logger, string domain, int failureCount, int statusCode, TimeSpan retryDelay);

    [LoggerMessage(EventId = 2104, EventName = "SipRegistrationKeepAliveNotStarted", Level = LogLevel.Warning,
        Message = "SIP registration at {Domain}: the keep-alive could not start.")]
    public static partial void KeepAliveNotStarted(ILogger logger, Exception exception, string domain);

    [LoggerMessage(EventId = 2110, EventName = "SipRegistrationRetryScheduled", Level = LogLevel.Debug,
        Message = "SIP registration of {AddressOfRecord} failed with {StatusCode} ({FailureCount} in a row); retrying in {RetryDelay}.")]
    public static partial void RetryScheduled(ILogger logger, SipUri addressOfRecord, int statusCode, int failureCount, TimeSpan retryDelay);

    [LoggerMessage(EventId = 2111, EventName = "SipRegistered", Level = LogLevel.Debug,
        Message = "SIP registration of {AddressOfRecord} accepted; the registrar granted {Granted}.")]
    public static partial void Registered(ILogger logger, SipUri addressOfRecord, TimeSpan granted);
}
