using HPD.Audio.Calls;

namespace HPD.Agent.Voice;

/// <summary>What a call's session does for <see cref="ICallControl"/>: transfer and bridge need the call's pipeline.</summary>
internal interface ICallSessionControl
{
    bool CanTransfer { get; }

    bool CanBridge { get; }

    bool IsBridged { get; }

    ValueTask TransferAsync(string target, CancellationToken cancellationToken);

    ValueTask BridgeAsync(string to, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="ICallControl"/> over one call. Hang-up and DTMF go straight to the call; transfer and bridge go through the
/// call's session (<see cref="VoiceCallSession"/>), which holds the pipeline they pause and the events they write.
/// </summary>
internal sealed class CallControl(AudioCall call, ICallSessionControl? session = null) : ICallControl
{
    public string CallId => call.Id;

    public string Route => call.Route;

    public bool CanTransfer => session?.CanTransfer ?? false;

    public bool CanBridge => session?.CanBridge ?? false;

    public bool IsBridged => session?.IsBridged ?? false;

    public ValueTask TransferAsync(string target, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        return session?.TransferAsync(target, cancellationToken)
            ?? throw new NotSupportedException($"Calls on route '{call.Route}' cannot be transferred.");
    }

    public ValueTask SendDtmfAsync(string digits, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digits);
        if (!call.CanSendDtmf)
            throw new NotSupportedException($"Calls on route '{call.Route}' cannot send DTMF digits.");
        return call.SendDtmfAsync(digits, cancellationToken: cancellationToken);
    }

    public ValueTask BridgeAsync(string to, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        return session?.BridgeAsync(to, cancellationToken)
            ?? throw new NotSupportedException($"Calls on route '{call.Route}' cannot be bridged.");
    }

    public ValueTask HangUpAsync(CancellationToken cancellationToken = default) =>
        call.HangUpAsync(AudioCallEnd.HungUp, cancellationToken);
}
