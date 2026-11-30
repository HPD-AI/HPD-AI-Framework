using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace HPD.Media.LiveKit;

/// <summary>
/// The LiveKit room client's instruments on the shared <c>HPD.RealtimeMedia</c> meter, and its spans on the
/// <c>HPD.RealtimeMedia</c> activity source (design T-S9 section 10).
/// </summary>
internal sealed class LiveKitMetrics
{
    /// <summary>The meter and activity source name shared by every HPD realtime media instrument and span.</summary>
    public const string SourceName = "HPD.RealtimeMedia";

    /// <summary>The span from the signal connection's start until the join response is processed, or the join fails.</summary>
    public const string JoinActivityName = "livekit.join";

    /// <summary>The span of one resume attempt: reconnecting the signal connection until the ICE restart settled, or the attempt failed.</summary>
    public const string ResumeActivityName = "livekit.resume";

    /// <summary>The span of one full rejoin attempt: a new signal and peer connection until the tracks are published again, or the attempt failed.</summary>
    public const string RejoinActivityName = "livekit.rejoin";

    /// <summary>The span of one server API call (all its attempts), named <c>livekit.server</c> with the method in <c>rpc.method</c>.</summary>
    public const string ServerActivityName = "livekit.server";

    private static readonly Meter SharedMeter = new(SourceName);
    private static readonly ConditionalWeakTable<Meter, LiveKitMetrics> ByMeter = new();

    private LiveKitMetrics(Meter meter)
    {
        Rooms = meter.CreateUpDownCounter<long>(
            "hpd.livekit.rooms",
            "{room}",
            "LiveKit room memberships of this process, by state (connecting, connected, reconnecting).");
        Reconnects = meter.CreateCounter<long>(
            "hpd.livekit.reconnects",
            "{attempt}",
            "Attempts to recover a lost LiveKit session, by kind (resume, rejoin) and outcome (success, failure, timeout).");
        SignalRoundTrip = meter.CreateHistogram<double>(
            "hpd.livekit.signal.rtt",
            "ms",
            "Round-trip time of the LiveKit signal connection, from ping_req to pong_resp.");
        ServerRequests = meter.CreateCounter<long>(
            "hpd.livekit.server.requests",
            "{request}",
            "LiveKit server API calls, by method and outcome (ok, or the Twirp error code).");
        ServerDuration = meter.CreateHistogram<double>(
            "hpd.livekit.server.duration",
            "ms",
            "Duration of LiveKit server API calls including retries, by method.");
    }

    /// <summary>Gets the activity source of LiveKit spans.</summary>
    public static ActivitySource ActivitySource { get; } = new(SourceName);

    /// <summary>Gets the room membership counter (tag <c>state</c>).</summary>
    public UpDownCounter<long> Rooms { get; }

    /// <summary>Gets the reconnect attempt counter (tags <c>kind</c> and <c>outcome</c>).</summary>
    public Counter<long> Reconnects { get; }

    /// <summary>Gets the signal round-trip histogram.</summary>
    public Histogram<double> SignalRoundTrip { get; }

    /// <summary>Gets the server API call counter (tags <c>method</c> and <c>outcome</c>).</summary>
    public Counter<long> ServerRequests { get; }

    /// <summary>Gets the server API call duration histogram (tag <c>method</c>).</summary>
    public Histogram<double> ServerDuration { get; }

    /// <summary>Gets the instruments on the meter <paramref name="meterFactory"/> creates, or on the process-wide meter.</summary>
    public static LiveKitMetrics Get(IMeterFactory? meterFactory)
    {
        Meter meter = meterFactory is null ? SharedMeter : meterFactory.Create(new MeterOptions(SourceName));
        return ByMeter.GetValue(meter, static m => new LiveKitMetrics(m));
    }

    /// <summary>Counts a reconnect attempt's outcome: <c>success</c>, <c>failure</c>, or <c>timeout</c> when the recovery gave up.</summary>
    public void RecordReconnect(LiveKitReconnectKind kind, string outcome) => Reconnects.Add(
        1,
        new KeyValuePair<string, object?>("kind", kind == LiveKitReconnectKind.Resume ? "resume" : "rejoin"),
        new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Records a membership moving from one state to another (null for none).</summary>
    public void MoveRoom(string? from, string? to)
    {
        if (from is not null)
        {
            Rooms.Add(-1, new KeyValuePair<string, object?>("state", from));
        }

        if (to is not null)
        {
            Rooms.Add(1, new KeyValuePair<string, object?>("state", to));
        }
    }
}
