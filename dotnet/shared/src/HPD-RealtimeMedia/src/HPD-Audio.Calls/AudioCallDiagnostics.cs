#nullable enable

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace HPD.Audio.Calls;

/// <summary>
/// The names behind the library's .NET metrics and traces: one <see cref="Meter"/> and one <see cref="System.Diagnostics.ActivitySource"/>,
/// both named <c>HPD.RealtimeMedia</c>. Subscribe with <c>AddMeter("HPD.RealtimeMedia")</c> and <c>AddSource("HPD.RealtimeMedia")</c>
/// in OpenTelemetry, or with a <see cref="MeterListener"/> or <see cref="ActivityListener"/>.
/// </summary>
/// <remarks>
/// Tags carry only bounded values: route names (which come from configuration), directions, and the names of
/// <see cref="AudioCallEnd"/> and <see cref="AudioCallFailure"/> values. Call ids, numbers, and addresses never appear in
/// tags.
/// </remarks>
public static class AudioCallDiagnostics
{
    /// <summary>The name of the meter every instrument is created on.</summary>
    public const string MeterName = "HPD.RealtimeMedia";

    /// <summary>The name of the activity source call setup spans come from.</summary>
    public const string ActivitySourceName = "HPD.RealtimeMedia";

    /// <summary>The name of the span that runs from a call's admission or dial until it connects or fails.</summary>
    public const string CallSetupActivityName = "call.setup";

    private static readonly Meter SharedMeter = new(new MeterOptions(MeterName) { Version = Version });

    /// <summary>Gets the activity source call setup spans come from.</summary>
    public static ActivitySource ActivitySource { get; } = new(ActivitySourceName, Version);

    private static string? Version => typeof(AudioCallDiagnostics).Assembly.GetName().Version?.ToString();

    /// <summary>
    /// Gets the meter to create instruments on: the one <paramref name="meterFactory"/> creates (the factory caches it, so
    /// every caller with the same factory gets the same meter), or a process-wide meter when the factory is null.
    /// </summary>
    /// <param name="meterFactory">The factory dependency injection provides, or null.</param>
    public static Meter GetMeter(IMeterFactory? meterFactory) =>
        meterFactory is null ? SharedMeter : meterFactory.Create(new MeterOptions(MeterName) { Version = Version });
}

/// <summary>
/// The call instruments the host records, on the <c>HPD.RealtimeMedia</c> meter. Route packages record their own
/// refusals (<see cref="RecordRefused"/>) and create their own instruments on <see cref="Meter"/>.
/// </summary>
/// <remarks>
/// <list type="table">
/// <listheader><term>Instrument</term><description>Type, unit, and tags</description></listheader>
/// <item><term><c>hpd.calls.active</c></term><description>UpDownCounter, <c>{call}</c>; <c>route</c>, <c>direction</c>.</description></item>
/// <item><term><c>hpd.calls.admitted</c></term><description>Counter, <c>{call}</c>; <c>route</c>, <c>direction</c>.</description></item>
/// <item><term><c>hpd.calls.refused</c></term><description>Counter, <c>{call}</c>; <c>route</c>, <c>reason</c> (<see cref="AudioCallRefusalReasons"/>).</description></item>
/// <item><term><c>hpd.calls.ended</c></term><description>Counter, <c>{call}</c>; <c>route</c>, <c>direction</c>, <c>end</c>, <c>failure</c>.</description></item>
/// <item><term><c>hpd.call.setup.duration</c></term><description>Histogram, <c>s</c>; <c>route</c>, <c>direction</c>, <c>outcome</c> (<c>connected</c> or the failure).</description></item>
/// <item><term><c>hpd.call.duration</c></term><description>Histogram, <c>s</c>, from admission until the call closed; <c>route</c>, <c>direction</c>, <c>end</c>.</description></item>
/// <item><term><c>hpd.call.audio.packets.lost</c></term><description>Counter, <c>{packet}</c>, a call's dropped packets added once when it ends; <c>route</c>.</description></item>
/// </list>
/// </remarks>
public sealed class AudioCallMetrics
{
    private static readonly ConditionalWeakTable<Meter, AudioCallMetrics> ByMeter = new();

    private AudioCallMetrics(Meter meter)
    {
        Meter = meter;
        ActiveCalls = meter.CreateUpDownCounter<long>("hpd.calls.active", "{call}", "Calls in progress.");
        AdmittedCalls = meter.CreateCounter<long>("hpd.calls.admitted", "{call}", "Calls admitted to a host.");
        RefusedCalls = meter.CreateCounter<long>("hpd.calls.refused", "{call}", "Calls refused before they were admitted.");
        EndedCalls = meter.CreateCounter<long>("hpd.calls.ended", "{call}", "Calls that ended.");
        SetupDuration = meter.CreateHistogram<double>(
            "hpd.call.setup.duration",
            "s",
            "Time from a call's admission or dial until it connected or failed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 20, 30, 60, 120] });
        CallDuration = meter.CreateHistogram<double>(
            "hpd.call.duration",
            "s",
            "Time from a call's admission until it closed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 5, 15, 30, 60, 120, 300, 600, 1200, 1800, 3600, 7200] });
        AudioPacketsLost = meter.CreateCounter<long>("hpd.call.audio.packets.lost", "{packet}", "Inbound audio packets a call dropped.");
    }

    /// <summary>Gets the meter the instruments live on; route packages create their own instruments on it.</summary>
    public Meter Meter { get; }

    /// <summary>Gets <c>hpd.calls.active</c>.</summary>
    public UpDownCounter<long> ActiveCalls { get; }

    /// <summary>Gets <c>hpd.calls.admitted</c>.</summary>
    public Counter<long> AdmittedCalls { get; }

    /// <summary>Gets <c>hpd.calls.refused</c>.</summary>
    public Counter<long> RefusedCalls { get; }

    /// <summary>Gets <c>hpd.calls.ended</c>.</summary>
    public Counter<long> EndedCalls { get; }

    /// <summary>Gets <c>hpd.call.setup.duration</c>.</summary>
    public Histogram<double> SetupDuration { get; }

    /// <summary>Gets <c>hpd.call.duration</c>.</summary>
    public Histogram<double> CallDuration { get; }

    /// <summary>Gets <c>hpd.call.audio.packets.lost</c>.</summary>
    public Counter<long> AudioPacketsLost { get; }

    /// <summary>
    /// Gets the instruments on the meter of <paramref name="meterFactory"/> (<see cref="AudioCallDiagnostics.GetMeter"/>).
    /// The same meter always gives the same instruments.
    /// </summary>
    /// <param name="meterFactory">The factory dependency injection provides, or null for the process-wide meter.</param>
    public static AudioCallMetrics Get(IMeterFactory? meterFactory) =>
        ByMeter.GetValue(AudioCallDiagnostics.GetMeter(meterFactory), static meter => new AudioCallMetrics(meter));

    /// <summary>Counts a call refused before admission.</summary>
    /// <param name="route">The route the call came in on or was placed on.</param>
    /// <param name="reason">Why, one of <see cref="AudioCallRefusalReasons"/>.</param>
    public void RecordRefused(string route, string reason)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(reason);
        RefusedCalls.Add(1, new KeyValuePair<string, object?>("route", route), new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>Gets the tag value of a direction: <c>inbound</c> or <c>outbound</c>.</summary>
    public static string DirectionName(AudioCallDirection direction) =>
        direction == AudioCallDirection.Outbound ? "outbound" : "inbound";

    /// <summary>Gets the tag value of an end reason, such as <c>hung_up</c> or <c>remote_hung_up</c>.</summary>
    public static string EndName(AudioCallEnd end) => end switch
    {
        AudioCallEnd.HungUp => "hung_up",
        AudioCallEnd.RemoteHungUp => "remote_hung_up",
        AudioCallEnd.Failed => "failed",
        AudioCallEnd.HandlerFaulted => "handler_faulted",
        AudioCallEnd.HostStopped => "host_stopped",
        AudioCallEnd.Rejected => "rejected",
        AudioCallEnd.Transferred => "transferred",
        _ => "unknown"
    };

    /// <summary>Gets the tag value of a failure: its wire name, such as <c>remote_busy</c> or <c>no_answer</c>.</summary>
    public static string FailureName(AudioCallFailure failure) => failure switch
    {
        AudioCallFailure.OfferRejected => "offer_rejected",
        AudioCallFailure.AnswerRejected => "answer_rejected",
        AudioCallFailure.NoCommonCodec => "no_common_codec",
        AudioCallFailure.IceFailed => "ice_failed",
        AudioCallFailure.DtlsFailed => "dtls_failed",
        AudioCallFailure.RenegotiationRejected => "renegotiation_rejected",
        AudioCallFailure.InvalidState => "invalid_state",
        AudioCallFailure.UnknownCall => "unknown_call",
        AudioCallFailure.Busy => "busy",
        AudioCallFailure.InvalidRequest => "invalid_request",
        AudioCallFailure.MediaTimeout => "media_timeout",
        AudioCallFailure.RemoteBusy => "remote_busy",
        AudioCallFailure.NoAnswer => "no_answer",
        AudioCallFailure.Declined => "declined",
        AudioCallFailure.NotFound => "not_found",
        AudioCallFailure.Unreachable => "unreachable",
        AudioCallFailure.AuthenticationFailed => "authentication_failed",
        AudioCallFailure.NotAcceptable => "not_acceptable",
        AudioCallFailure.ConnectionLost => "connection_lost",
        _ => "unknown"
    };
}

/// <summary>The <c>reason</c> values of <c>hpd.calls.refused</c>.</summary>
public static class AudioCallRefusalReasons
{
    /// <summary>The host already runs <see cref="AudioCallHostOptions.MaxCalls"/> calls.</summary>
    public const string HostFull = "host_full";

    /// <summary>A trunk's call limit was reached.</summary>
    public const string TrunkLimit = "trunk_limit";

    /// <summary>The request failed authentication.</summary>
    public const string Authentication = "auth";

    /// <summary>No trunk matched the call.</summary>
    public const string NoTrunk = "no_trunk";

    /// <summary>The application refused the call before it was admitted, such as a carrier answer that rejects it.</summary>
    public const string Rejected = "rejected";

    /// <summary>A carrier's media stream for the call never started properly: no valid start message arrived in time.</summary>
    public const string InvalidStream = "invalid_stream";

    /// <summary>The trunk the call matched does not allow its caller.</summary>
    public const string CallerNotAllowed = "caller_not_allowed";

    /// <summary>No media port was free for the call.</summary>
    public const string NoMediaPorts = "no_media_ports";
}
