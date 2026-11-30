#nullable enable

using System.Net.WebSockets;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers;

// Calls this side places through a carrier: admitted before they are answered, attached to their stream when it starts,
// and ended by the carrier's outcome or the ringing timeout. The registry is per carrier and per process.
public sealed partial class CarrierCallEndpoint
{
    /// <summary>How long after the ringing timeout a dialed call waits for its stream or its outcome before giving up.</summary>
    internal static readonly TimeSpan AnswerGrace = TimeSpan.FromSeconds(30);

    private const int MaxEarlyOutcomes = 256;
    private static readonly TimeSpan EarlyOutcomeLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Places a call through <paramref name="carrier"/> and admits it, connecting; see <see cref="Carrier.DialCoreAsync"/>.</summary>
    internal async ValueTask<CarrierAudioCall> DialAsync(
        Carrier carrier,
        CarrierDialRequest request,
        Func<string, CancellationToken, Task<string>> place,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.To, "request.To");
        ArgumentException.ThrowIfNullOrEmpty(request.From, "request.From");
        ArgumentNullException.ThrowIfNull(request.Parameters, "request.Parameters");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.RingingTimeout, TimeSpan.Zero, "request.RingingTimeout");
        if (!entries.TryGetValue(carrier.Name, out Entry? entry) || !ReferenceEquals(entry.Carrier, carrier))
        {
            throw new InvalidOperationException($"The carrier '{carrier.Name}' is not served by this endpoint.");
        }

        string publicBase = options.PublicBaseUrl ?? throw new InvalidOperationException(
            "Dialing needs CarrierCallEndpointOptions.PublicBaseUrl: the carrier is told the public webhook URL of the answered call before any request arrives.");
        ObjectDisposedException.ThrowIf(host.IsDisposed, host);
        if (host.MaxCalls is { } max && host.ActiveCalls >= max)
        {
            callMetrics.RecordRefused(carrier.Name, AudioCallRefusalReasons.HostFull);
            Log.DialRefusedBusy(logger, carrier.Name, max);
            throw new AudioCallException(AudioCallFailure.Busy, max == 1 ? "A call is already in progress." : $"The host already runs {max} calls.");
        }

        string webhookUrl = publicBase.TrimEnd('/') + basePath + "/" + carrier.Name;
        Interlocked.Increment(ref entry.Placing);
        try
        {
            string callId = await place(webhookUrl, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(callId))
            {
                throw new InvalidOperationException($"The carrier '{carrier.Name}' placed a call without an id.");
            }

            var pending = new CarrierCallInfo
            {
                Carrier = carrier.Name,
                CallId = callId,
                From = request.From,
                To = request.To,
                Direction = AudioCallDirection.Outbound,
                CustomParameters = new Dictionary<string, string>(request.Parameters, StringComparer.Ordinal),
                MediaFormat = carrier.MediaFormat
            };

            CarrierAudioCall call;
            try
            {
                // The call exists at the carrier now, so admission is not cancelled: a refusal ends it there instead.
                call = await host.AdmitAsync(
                    callId,
                    carrier.Name,
                    _ => Task.FromResult(Register(entry, pending, request.RingingTimeout)),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AudioCallException or ObjectDisposedException or InvalidOperationException or ArgumentException)
            {
                Log.DialedCallNotAdmitted(logger, callId, carrier.Name, exception);
                await EndThroughCarrierAsync(carrier, pending).ConfigureAwait(false);
                throw;
            }

            Track(callId);
            Log.CallDialed(logger, callId, carrier.Name, request.To, request.RingingTimeout.TotalSeconds);

            // An outcome that arrived while the call was being admitted.
            if (entry.EarlyOutcomes.TryRemove(callId, out EarlyOutcome? early))
            {
                Apply(entry, callId, early.Failure);
            }

            return call;
        }
        finally
        {
            Interlocked.Decrement(ref entry.Placing);
        }
    }

    /// <summary>Ends a dialed call that has no stream from the carrier's outcome; see <see cref="Carrier.EndDialedCall"/>.</summary>
    internal bool EndDialedCall(Carrier carrier, string callId, AudioCallFailure? failure)
    {
        if (!entries.TryGetValue(carrier.Name, out Entry? entry) || !ReferenceEquals(entry.Carrier, carrier))
        {
            return false;
        }

        if (Apply(entry, callId, failure))
        {
            return true;
        }

        if (Volatile.Read(ref entry.Placing) == 0)
        {
            return false;
        }

        // A dial may still be admitting this call: keep the outcome briefly. The dial applies it once admitted; if it was
        // admitted meanwhile, apply it here. Whichever side removes the kept outcome applies it.
        KeepEarlyOutcome(entry, callId, failure);
        if (entry.Dialed.ContainsKey(callId) && entry.EarlyOutcomes.TryRemove(callId, out EarlyOutcome? kept))
        {
            return Apply(entry, callId, kept.Failure);
        }

        return false;
    }

    private CarrierAudioCall Register(Entry entry, CarrierCallInfo pending, TimeSpan ringingTimeout)
    {
        CarrierAudioCall call = CarrierAudioCall.CreateDialed(pending, callOptions, entry.Carrier.CallControl);
        var dialed = new DialedCall(call);
        string callId = pending.CallId;
        call.Closing = closing =>
        {
            if (entry.Dialed.TryRemove(new KeyValuePair<string, DialedCall>(callId, dialed)))
            {
                dialed.Dispose();
            }
        };

        // The timer exists before the call is visible, so a claim always disposes it; it is due 30 s after the ringing
        // timeout at the earliest, long after the call is registered.
        dialed.Timer = options.TimeProvider.CreateTimer(
            static state =>
            {
                var (endpoint, owner, id, waiting) = ((CarrierCallEndpoint, Entry, string, DialedCall))state!;
                endpoint.OnRingingTimeout(owner, id, waiting);
            },
            (this, entry, callId, dialed),
            ringingTimeout + AnswerGrace,
            Timeout.InfiniteTimeSpan);
        if (!entry.Dialed.TryAdd(callId, dialed))
        {
            dialed.Dispose();
            throw new InvalidOperationException($"A call '{callId}' is already waiting for its stream.");
        }

        return call;
    }

    private void OnRingingTimeout(Entry entry, string callId, DialedCall dialed)
    {
        if (!TryClaim(entry, callId, dialed))
        {
            return;
        }

        Log.DialedCallTimedOut(logger, callId, entry.Carrier.Name);

        // Not ended by the carrier: closing cancels it through the carrier's API.
        dialed.Call.FailDialed(AudioCallFailure.NoAnswer, "The call was not answered in time.", carrierEnded: false);
    }

    /// <summary>Ends the dialed call waiting under <paramref name="callId"/>, if any, from the carrier's outcome.</summary>
    private bool Apply(Entry entry, string callId, AudioCallFailure? failure)
    {
        if (!entry.Dialed.TryGetValue(callId, out DialedCall? dialed) || !TryClaim(entry, callId, dialed))
        {
            return false;
        }

        if (failure is { } reason)
        {
            Log.DialedCallFailed(logger, callId, entry.Carrier.Name, reason);
            dialed.Call.FailDialed(reason, $"The carrier reported that the call ended: {AudioCallMetrics.FailureName(reason)}.", carrierEnded: true);
        }
        else
        {
            Log.DialedCallEndedWithoutStream(logger, callId, entry.Carrier.Name);
            dialed.Call.EndDialedByCarrier();
        }

        return true;
    }

    /// <summary>Takes a dialed call out of the registry; only the one caller that removes it acts on it.</summary>
    private static bool TryClaim(Entry entry, string callId, DialedCall dialed)
    {
        if (!entry.Dialed.TryRemove(new KeyValuePair<string, DialedCall>(callId, dialed)))
        {
            return false;
        }

        dialed.Dispose();
        return true;
    }

    private void KeepEarlyOutcome(Entry entry, string callId, AudioCallFailure? failure)
    {
        DateTimeOffset now = options.TimeProvider.GetUtcNow();
        foreach (KeyValuePair<string, EarlyOutcome> kept in entry.EarlyOutcomes)
        {
            if (kept.Value.Expires <= now)
            {
                entry.EarlyOutcomes.TryRemove(kept);
            }
        }

        if (entry.EarlyOutcomes.Count < MaxEarlyOutcomes)
        {
            entry.EarlyOutcomes[callId] = new EarlyOutcome(failure, now + EarlyOutcomeLifetime);
            Log.EarlyOutcomeKept(logger, callId, entry.Carrier.Name);
        }
    }

    private async Task RunDialedStreamAsync(CarrierAudioCall call, WebSocket socket, ICarrierProtocol protocol, CarrierCallInfo start, CancellationToken cancellationToken)
    {
        switch (call.TryAttach(socket, protocol, start))
        {
            case CarrierAttachResult.Attached:
                Log.StreamAttached(logger, start.CallId, start.Carrier);
                await RunUntilEndAsync(call, cancellationToken).ConfigureAwait(false);
                return;
            case CarrierAttachResult.FormatMismatch:
                Log.StreamFormatMismatch(logger, start.CallId, start.Carrier, start.MediaFormat.Encoding, start.MediaFormat.SampleRate, start.MediaFormat.ChannelCount);
                await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "The stream's media format cannot carry the call.").ConfigureAwait(false);
                call.FailDialed(AudioCallFailure.NotAcceptable, "The answered call's stream has another media format than the carrier's.", carrierEnded: false);
                return;
            default:
                Log.StreamForEndedCall(logger, start.CallId, start.Carrier);
                await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "The call has ended.").ConfigureAwait(false);
                return;
        }
    }

    /// <summary>A dialed call waiting for its stream, with its ringing timer.</summary>
    private sealed class DialedCall(CarrierAudioCall call) : IDisposable
    {
        public CarrierAudioCall Call { get; } = call;

        public ITimer? Timer { get; set; }

        public void Dispose() => Timer?.Dispose();
    }

    /// <summary>An outcome kept until the dial that placed the call admits it.</summary>
    private sealed record EarlyOutcome(AudioCallFailure? Failure, DateTimeOffset Expires);
}
