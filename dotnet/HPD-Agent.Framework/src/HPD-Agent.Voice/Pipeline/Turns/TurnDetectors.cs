using HPD.Agent.Providers;
using HPD.Audio.TurnDetection;
using HPD.Audio.TurnDetection.SmartTurn;
using HPD.Audio.VoiceActivity;
using HPD.Audio.VoiceActivity.Silero;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Agent.Voice.Pipeline.Turns;

/// <summary>
/// Picks a call's voice activity and end-of-turn detectors (proposal 7.2): the answering agent's own, resolved through
/// its client set (decision D15), or Silero and Smart Turn by default.
/// </summary>
/// <remarks>
/// <para>
/// A configured <see cref="AgentClientsConfig.VoiceActivity"/> or <see cref="AgentClientsConfig.EndOfTurn"/> is resolved
/// with <see cref="AgentClientSet.GetVoiceActivityAsync{TComponent}"/> and
/// <see cref="AgentClientSet.GetEndOfTurnAsync{TComponent}"/> for the RealtimeMedia contracts,
/// <see cref="IVoiceActivityDetector"/> (16 kHz) and <see cref="IEndOfTurnDetector"/>: the Silero provider
/// (<c>WithSileroVoiceActivity</c>) and the Smart Turn provider (<c>WithSmartTurnEndOfTurn</c>) give these with their
/// configured settings. The client set owns what it resolves: a per-session detector (Silero) is the call's own set's,
/// built for the call and released at hang-up; a reusable one (Smart Turn) is shared through the agent's client cache. A
/// provider whose component is another contract, or that fails to resolve, is logged and the default is used.
/// </para>
/// <para>
/// The defaults are the same detectors with their default settings: Silero voice activity and Smart Turn end of turn,
/// with the models shipped in their RealtimeMedia packages (<c>hpd-models/</c> next to the app). A model loads once per
/// process for each set of settings (<see cref="SileroVoiceActivityModel.Shared"/>, <see cref="SmartTurnDetector.Shared"/>),
/// so a configured provider with default settings and the default use the same one: Silero gives each call its own
/// detector over it; Smart Turn serializes detection across calls. A model that fails to load is logged and the call
/// falls back: the energy detector for voice activity, no score for end of turn (turns then end on
/// <see cref="VoiceTurnSettings.IncompleteSilence"/>); the next call tries the load again.
/// </para>
/// </remarks>
internal static class TurnDetectors
{
    /// <summary>The turn evidence for <paramref name="call"/>: the agent's detectors, or the defaults.</summary>
    public static async ValueTask<ITurnEvidenceSource> CreateEvidenceAsync(
        VoiceCallSetup call,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        logger ??= NullLogger.Instance;
        var voiceActivity = await CreateVoiceActivityAsync(call.Clients, logger, cancellationToken).ConfigureAwait(false);
        var endOfTurn = await CreateEndOfTurnAsync(call.Clients, logger, cancellationToken).ConfigureAwait(false);
        return new VoiceActivityTurnEvidence(voiceActivity, endOfTurn, call.Voice.Turn, ownsEndOfTurn: false, logger);
    }

    /// <summary>
    /// The agent's voice activity detector from <paramref name="clients"/>, borrowed (disposing it leaves the set's
    /// component alone); otherwise Silero, or the energy detector when the model does not load.
    /// </summary>
    public static async ValueTask<IVoiceActivityDetector> CreateVoiceActivityAsync(
        AgentClientSet? clients,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        logger ??= NullLogger.Instance;
        if (clients is not null)
        {
            try
            {
                if (await clients.GetVoiceActivityAsync<IVoiceActivityDetector>(cancellationToken).ConfigureAwait(false) is { } detector)
                {
                    if (detector.SampleRate == VoiceActivityMonitor.SampleRate)
                        return new BorrowedVoiceActivityDetector(detector);
                    logger.LogWarning(
                        "The agent's voice activity detector reads {Rate} Hz frames, and calls detect at {Expected} Hz; the " +
                        "default detector is used.", detector.SampleRate, VoiceActivityMonitor.SampleRate);
                }
            }
            catch (Exception exception) when (IsUnusable(exception, cancellationToken))
            {
                logger.LogWarning(
                    exception,
                    "The agent's voice activity provider ({Provider}) does not give calls an IVoiceActivityDetector; the " +
                    "default detector is used.",
                    ProviderOf(clients, ProviderClientFamily.VoiceActivityDetection));
            }
        }
        return CreateDefaultVoiceActivity(logger);
    }

    /// <summary>
    /// The agent's end-of-turn detector from <paramref name="clients"/> (the set owns it); otherwise Smart Turn, or none
    /// when the model does not load.
    /// </summary>
    public static async ValueTask<IEndOfTurnDetector?> CreateEndOfTurnAsync(
        AgentClientSet? clients,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        logger ??= NullLogger.Instance;
        if (clients is not null)
        {
            try
            {
                if (await clients.GetEndOfTurnAsync<IEndOfTurnDetector>(cancellationToken).ConfigureAwait(false) is { } detector)
                    return detector;
            }
            catch (Exception exception) when (IsUnusable(exception, cancellationToken))
            {
                logger.LogWarning(
                    exception,
                    "The agent's end-of-turn provider ({Provider}) does not give calls an IEndOfTurnDetector; Smart Turn is used.",
                    ProviderOf(clients, ProviderClientFamily.EndOfTurnDetection));
            }
        }
        return CreateDefaultEndOfTurn(logger);
    }

    /// <summary>Silero, or the energy detector when the model does not load.</summary>
    public static IVoiceActivityDetector CreateDefaultVoiceActivity(ILogger? logger = null)
    {
        try
        {
            return SileroVoiceActivityModel.Shared().CreateDetector(VoiceActivityMonitor.SampleRate);
        }
        catch (Exception exception)
        {
            (logger ?? NullLogger.Instance).LogWarning(
                exception, "The Silero voice activity model did not load; calls use the energy detector.");
            return CreateEnergyVoiceActivity();
        }
    }

    /// <summary>The energy detector at the rate calls detect at.</summary>
    public static IVoiceActivityDetector CreateEnergyVoiceActivity() =>
        new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { SampleRate = VoiceActivityMonitor.SampleRate });

    /// <summary>Smart Turn, or none when the model does not load.</summary>
    public static IEndOfTurnDetector? CreateDefaultEndOfTurn(ILogger? logger = null)
    {
        try
        {
            return SmartTurnDetector.Shared();
        }
        catch (Exception exception)
        {
            (logger ?? NullLogger.Instance).LogWarning(
                exception, "The Smart Turn model did not load; turns end on silence.");
            return null;
        }
    }

    // A provider that cannot give the contract, or fails to set up: the call goes on with the default.
    private static bool IsUnusable(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private static string ProviderOf(AgentClientSet clients, ProviderClientFamily family)
    {
        try
        {
            return clients.GetResolvedConfig(family)?.Provider?.Key ?? "configured";
        }
        catch (ObjectDisposedException)
        {
            return "configured";
        }
    }

    /// <summary>A detector the client set owns: the call's monitor disposes this wrapper, not the detector.</summary>
    internal sealed class BorrowedVoiceActivityDetector(IVoiceActivityDetector inner) : IVoiceActivityDetector
    {
        /// <summary>The client set's detector.</summary>
        public IVoiceActivityDetector Inner => inner;

        public int SampleRate => inner.SampleRate;

        public int FrameSize => inner.FrameSize;

        public float Detect(ReadOnlySpan<float> frame) => inner.Detect(frame);

        public void Reset() => inner.Reset();

        public void Dispose()
        {
        }
    }
}
