#nullable enable

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers;

/// <summary>
/// The carrier instrument on the <c>HPD.RealtimeMedia</c> meter (<see cref="AudioCallDiagnostics.MeterName"/>):
/// <c>hpd.carrier.webhooks.rejected</c>, a Counter in <c>{request}</c> with the tags <c>carrier</c> (the carrier's name) and
/// <c>reason</c> (<c>invalid_signature</c>, <c>invalid_token</c>, <c>invalid_media_signature</c>, <c>call_mismatch</c>,
/// <c>no_start</c>, <c>busy</c>, or <c>rejected</c>, after <see cref="CarrierRejectionReason"/>).
/// </summary>
internal sealed class CarrierMetrics
{
    private static readonly ConditionalWeakTable<Meter, CarrierMetrics> ByMeter = new();

    private CarrierMetrics(Meter meter)
    {
        WebhooksRejected = meter.CreateCounter<long>(
            "hpd.carrier.webhooks.rejected",
            "{request}",
            "Carrier webhooks and media sockets the carrier endpoint refused.");
    }

    public Counter<long> WebhooksRejected { get; }

    public static CarrierMetrics Get(IMeterFactory? meterFactory) =>
        ByMeter.GetValue(AudioCallDiagnostics.GetMeter(meterFactory), static meter => new CarrierMetrics(meter));
}

public sealed partial class CarrierCallEndpoint
{
    // Event ids: HPD.Audio.Carriers owns 4000-4199; CarrierCallEndpoint uses 4000-4099 and CarrierAudioCall 4100-4199.
    // HPD.Audio.Carriers.Twilio owns 4200-4399. Numbers appear only at Debug, or in CarrierCallIdentity when
    // LogCallerIdentity is set; tokens, signatures, and keys never appear.
    private static partial class Log
    {
        [LoggerMessage(EventId = 4000, EventName = "CarrierEndpointCreated", Level = LogLevel.Information, Message = "Carrier endpoint serving {Carriers} under {Path}, public base {PublicBaseUrl}.")]
        public static partial void Created(ILogger logger, string carriers, string publicBaseUrl, string path);

        [LoggerMessage(EventId = 4001, EventName = "CarrierNoTokenKey", Level = LogLevel.Warning, Message = "No carrier TokenKey is set, so stream tokens are signed with a random key of this process: with several instances, a media socket that reaches another instance than its webhook is refused. Set the same TokenKey on every instance.")]
        public static partial void NoTokenKey(ILogger logger);

        [LoggerMessage(EventId = 4002, EventName = "CarrierNoPublicBaseUrl", Level = LogLevel.Warning, Message = "No carrier PublicBaseUrl is set, so webhook signatures are checked against the URL each request arrived with: behind a proxy or tunnel that terminates TLS they fail. Set PublicBaseUrl, or restore the forwarded scheme and host; dialing needs PublicBaseUrl.")]
        public static partial void NoPublicBaseUrl(ILogger logger);

        [LoggerMessage(EventId = 4003, EventName = "CarrierEndpointStopped", Level = LogLevel.Information, Message = "Carrier endpoint stopped; {CallCount} calls ended.")]
        public static partial void Stopped(ILogger logger, int callCount);

        [LoggerMessage(EventId = 4010, EventName = "CarrierRequestRejected", Level = LogLevel.Warning, Message = "A request from carrier {Carrier} was refused: {Reason} (call {CallId}).")]
        public static partial void RequestRejected(ILogger logger, string carrier, CarrierRejectionReason reason, string? callId);

        [LoggerMessage(EventId = 4011, EventName = "CarrierCallRefusedBusy", Level = LogLevel.Warning, Message = "Call {CallId} from carrier {Carrier} was refused: the host is full.")]
        public static partial void RefusedBusy(ILogger logger, string carrier, string? callId);

        [LoggerMessage(EventId = 4012, EventName = "CarrierCallRejectedByApplication", Level = LogLevel.Debug, Message = "Call {CallId} from carrier {Carrier} was rejected by the application's answer.")]
        public static partial void RejectedByApplication(ILogger logger, string carrier, string? callId);

        [LoggerMessage(EventId = 4013, EventName = "CarrierWebhookAnswered", Level = LogLevel.Debug, Message = "Call {CallId} on carrier {Carrier} ({Direction}) from {From} to {To} connected to a media stream.")]
        public static partial void WebhookAnswered(ILogger logger, string callId, string carrier, AudioCallDirection direction, string? from, string? to);

        [LoggerMessage(EventId = 4014, EventName = "CarrierCallIdentity", Level = LogLevel.Information, Message = "Call {CallId} on carrier {Carrier} is from {From} to {To}.")]
        public static partial void CallIdentity(ILogger logger, string callId, string carrier, string? from, string? to);

        [LoggerMessage(EventId = 4020, EventName = "CarrierStreamAttached", Level = LogLevel.Debug, Message = "The media stream of dialed call {CallId} on carrier {Carrier} started; the call is connected.")]
        public static partial void StreamAttached(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4021, EventName = "CarrierStreamForEndedCall", Level = LogLevel.Information, Message = "A media stream started for dialed call {CallId} on carrier {Carrier} after the call ended; the stream was closed.")]
        public static partial void StreamForEndedCall(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4022, EventName = "CarrierStreamFormatMismatch", Level = LogLevel.Warning, Message = "The media stream of dialed call {CallId} on carrier {Carrier} is {Encoding} at {SampleRate} Hz with {ChannelCount} channels, which the call cannot carry; the call failed.")]
        public static partial void StreamFormatMismatch(ILogger logger, string callId, string carrier, AudioEncoding encoding, int sampleRate, int channelCount);

        [LoggerMessage(EventId = 4023, EventName = "CarrierRefusedCallHangUpFailed", Level = LogLevel.Warning, Message = "Ending refused call {CallId} through the carrier {Carrier} failed.")]
        public static partial void RefusedCallHangUpFailed(ILogger logger, string callId, string carrier, Exception exception);

        [LoggerMessage(EventId = 4024, EventName = "CarrierRefusedCallHangUpRefused", Level = LogLevel.Warning, Message = "The carrier {Carrier} did not confirm ending refused call {CallId}.")]
        public static partial void RefusedCallHangUpRefused(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4025, EventName = "CarrierDuplicateStream", Level = LogLevel.Warning, Message = "A second media stream started for call {CallId} on carrier {Carrier}; it was closed.")]
        public static partial void DuplicateStream(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4030, EventName = "CarrierCallDialed", Level = LogLevel.Debug, Message = "Call {CallId} placed through carrier {Carrier} to {To}; it may ring for {RingingSeconds} s.")]
        public static partial void CallDialed(ILogger logger, string callId, string carrier, string to, double ringingSeconds);

        [LoggerMessage(EventId = 4031, EventName = "CarrierDialedCallFailed", Level = LogLevel.Information, Message = "Dialed call {CallId} on carrier {Carrier} ended before it was answered: {Failure}.")]
        public static partial void DialedCallFailed(ILogger logger, string callId, string carrier, AudioCallFailure failure);

        [LoggerMessage(EventId = 4032, EventName = "CarrierDialedCallEndedWithoutStream", Level = LogLevel.Information, Message = "The carrier {Carrier} ended dialed call {CallId} before its media stream started.")]
        public static partial void DialedCallEndedWithoutStream(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4033, EventName = "CarrierDialedCallTimedOut", Level = LogLevel.Information, Message = "Dialed call {CallId} on carrier {Carrier} had neither a media stream nor an outcome in time; it is cancelled.")]
        public static partial void DialedCallTimedOut(ILogger logger, string callId, string carrier);

        [LoggerMessage(EventId = 4034, EventName = "CarrierDialRefusedBusy", Level = LogLevel.Warning, Message = "A call through carrier {Carrier} was not placed: the host already runs {MaxCalls} calls.")]
        public static partial void DialRefusedBusy(ILogger logger, string carrier, int maxCalls);

        [LoggerMessage(EventId = 4035, EventName = "CarrierDialedCallNotAdmitted", Level = LogLevel.Warning, Message = "Call {CallId} placed through carrier {Carrier} was not admitted; it is ended at the carrier.")]
        public static partial void DialedCallNotAdmitted(ILogger logger, string callId, string carrier, Exception exception);

        [LoggerMessage(EventId = 4036, EventName = "CarrierEarlyOutcomeKept", Level = LogLevel.Debug, Message = "An outcome for call {CallId} on carrier {Carrier} arrived before its dial finished; it is kept until then.")]
        public static partial void EarlyOutcomeKept(ILogger logger, string callId, string carrier);
    }
}
