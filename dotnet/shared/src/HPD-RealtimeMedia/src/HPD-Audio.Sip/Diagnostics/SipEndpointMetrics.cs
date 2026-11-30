#nullable enable

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using HPD.Audio.Calls;

namespace HPD.Audio.Sip;

/// <summary>
/// The SIP endpoint instruments on the <c>HPD.RealtimeMedia</c> meter, one set per meter, shared by every endpoint on it.
/// </summary>
/// <remarks>
/// <list type="table">
/// <listheader><term>Instrument</term><description>Type, unit, and tags</description></listheader>
/// <item><term><c>hpd.sip.trunk.registered</c></term><description>ObservableGauge, <c>1</c>: 1 while a registration trunk is registered, else 0; <c>endpoint</c>, <c>trunk</c>.</description></item>
/// <item><term><c>hpd.sip.authentication.refused</c></term><description>Counter, <c>{request}</c>: INVITEs refused for failed credentials or a rate-limited source; <c>endpoint</c>, <c>limited</c>.</description></item>
/// </list>
/// The gauge is observed from the endpoints that are running: an endpoint joins when it starts and leaves when it is
/// disposed, so a meter that outlives its endpoints holds no reference to them.
/// </remarks>
internal sealed class SipEndpointMetrics
{
    private static readonly ConditionalWeakTable<Meter, SipEndpointMetrics> ByMeter = new();

    private readonly Lock gate = new();
    private readonly List<SipEndpoint> endpoints = [];

    private SipEndpointMetrics(Meter meter)
    {
        AuthenticationRefused = meter.CreateCounter<long>(
            "hpd.sip.authentication.refused", "{request}", "INVITEs refused for failed credentials or a rate-limited source.");
        meter.CreateObservableGauge(
            "hpd.sip.trunk.registered", ObserveRegistrations, "1", "Whether each registration trunk is registered: 1 when registered, 0 otherwise.");
    }

    /// <summary>Gets <c>hpd.sip.authentication.refused</c>.</summary>
    public Counter<long> AuthenticationRefused { get; }

    /// <summary>Gets the instruments on the meter of <paramref name="meterFactory"/>, or on the process-wide meter.</summary>
    public static SipEndpointMetrics Get(IMeterFactory? meterFactory) =>
        ByMeter.GetValue(AudioCallDiagnostics.GetMeter(meterFactory), static meter => new SipEndpointMetrics(meter));

    /// <summary>Counts an INVITE refused for its authentication.</summary>
    public void RecordAuthenticationRefused(string endpoint, bool limited) =>
        AuthenticationRefused.Add(1, new KeyValuePair<string, object?>("endpoint", endpoint), new KeyValuePair<string, object?>("limited", limited));

    /// <summary>Starts observing a running endpoint's registrations.</summary>
    public void Add(SipEndpoint endpoint)
    {
        lock (gate)
        {
            endpoints.Add(endpoint);
        }
    }

    /// <summary>Stops observing an endpoint.</summary>
    public void Remove(SipEndpoint endpoint)
    {
        lock (gate)
        {
            endpoints.Remove(endpoint);
        }
    }

    private List<Measurement<int>> ObserveRegistrations()
    {
        SipEndpoint[] running;
        lock (gate)
        {
            running = [.. endpoints];
        }

        var measurements = new List<Measurement<int>>();
        foreach (SipEndpoint endpoint in running)
        {
            endpoint.ObserveRegistrations(measurements);
        }

        return measurements;
    }
}
