#nullable enable

namespace HPD.Audio.Calls;

/// <summary>
/// Handles calls, as a type rather than a delegate: a host created with a handler factory resolves one per call, so the
/// handler can take services that live for one call.
/// </summary>
public interface IAudioCallHandler
{
    /// <summary>
    /// Handles one call. The call ends when the method returns or throws; <paramref name="cancellationToken"/> is cancelled
    /// when the call ends first.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="cancellationToken">Cancelled when the call ends.</param>
    Task HandleAsync(AudioCall call, CancellationToken cancellationToken);
}
