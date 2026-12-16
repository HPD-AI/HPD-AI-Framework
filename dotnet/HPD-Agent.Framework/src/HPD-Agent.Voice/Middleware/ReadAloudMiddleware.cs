#pragma warning disable MEAI001 // Microsoft.Extensions.AI text-to-speech contracts are experimental.
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Outbound;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Agent.Voice;

/// <summary>
/// Reads replies aloud in runs that are not calls (<see cref="VoiceConfig.ReadAloud"/>): when a turn ends, its final
/// answer is synthesized with the agent's text-to-speech client, stored in the runtime's content store, and announced on
/// the thread with <see cref="SpeechOutputArtifactCapturedEvent"/>, which names the reply's message and the audio's content
/// id. <see cref="VoiceRuntimeExtensions.AddVoice"/> adds it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The mode is the agent's <see cref="VoiceConfig.ReadAloud"/> with the run's <see cref="AgentRunConfig.Voice"/> over
/// it, so a read-aloud button sets <see cref="ReadAloudMode.Always"/> for one run. Nothing happens when voice is turned
/// off (<see cref="VoiceConfig.Enabled"/>).</item>
/// <item><see cref="ReadAloudMode.WhenInputWasAudio"/> reads the answer only when the turn's input carried audio, such as a
/// voice note.</item>
/// <item>Calls are skipped: every reply on a call is spoken already.</item>
/// <item>The audio is WAV (PCM16 mono), cut and cleaned of markdown as on a call; with an output format a call cannot play
/// (<c>Clients.TextToSpeech.AudioFormat</c> such as <c>mp3</c>) it is the provider's own bytes.</item>
/// <item>The message's text is not changed and the audio is not added to it, so the model never reads the audio back.
/// A failure (no text-to-speech client, a provider error) publishes <see cref="SpeechOutputFailedEvent"/> and leaves the
/// turn as it was.</item>
/// </list>
/// </remarks>
public sealed class ReadAloudMiddleware : IAgentMiddleware
{
    private readonly ILogger _logger;

    /// <summary>Creates the middleware.</summary>
    /// <param name="logger">Logs failures; none by default.</param>
    public ReadAloudMiddleware(ILogger? logger = null) => _logger = logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var agentVoice = context.AgentConfig?.Voice ?? new VoiceConfig();
        var voice = context.RunConfig.Voice?.Apply(agentVoice, "RunConfig.Voice") ?? agentVoice;
        if (!voice.Enabled || voice.ReadAloud == ReadAloudMode.Off)
            return;
        if (context.Channel?.GetCapability<ICallControl>() is not null)
            return; // a call: spoken already
        if (voice.ReadAloud == ReadAloudMode.WhenInputWasAudio && !context.UserInputMessages.Any(HasAudio))
            return;
        if (context.TurnHistory.LastOrDefault(static message => message.Role == ChatRole.Assistant) is not { } reply ||
            string.IsNullOrWhiteSpace(reply.Text))
            return;
        var messageId = reply.MessageId ?? context.FinalResponse.ResponseId ?? "msg-" + Guid.NewGuid().ToString("N");

        ITextToSpeechClient? client = null;
        try
        {
            client = context.ClientSet is { } clients
                ? await clients.GetTextToSpeechAsync(cancellationToken).ConfigureAwait(false)
                : null;
            if (client is null)
            {
                await FailAsync(context, messageId, SpeechFailures.Framework(
                        "tts.not_configured",
                        "The reply was not read aloud: the agent has no text-to-speech client. Set Clients.TextToSpeech."))
                    .ConfigureAwait(false);
                return;
            }
            var config = context.ClientSet!.GetResolvedConfig(ProviderClientFamily.TextToSpeech) as TextToSpeechClientConfig
                ?? context.AgentConfig?.Clients.TextToSpeech;
            var audio = await ReadAloudSynthesis.SynthesizeAsync(
                    client, config, voice.Output, messageId, reply.Text, _logger, cancellationToken)
                .ConfigureAwait(false);
            if (audio is null)
            {
                await FailAsync(context, messageId, SpeechFailures.Framework(
                        "tts.no_audio",
                        "The reply was not read aloud: the text-to-speech client returned no audio.",
                        ErrorCategory.Unknown))
                    .ConfigureAwait(false);
                return;
            }
            if (context.ContentStore is not { } store || context.SessionId is not { } sessionId)
            {
                await FailAsync(context, messageId, SpeechFailures.Framework(
                        "read_aloud.no_content_store",
                        "The reply was not read aloud: the run has no content store or session."))
                    .ConfigureAwait(false);
                return;
            }

            var info = await store.WriteBytesAsync(
                    ContentScope.Create(sessionId),
                    audio.Data,
                    new ContentMetadata
                    {
                        ContentType = audio.MediaType,
                        Name = $"read-aloud-{messageId}{Extension(audio.MediaType)}",
                        Origin = ContentSource.Agent,
                        Tags = ReadAloudTags(messageId, context.ThreadId)
                    },
                    new ContentWriteOptions { Mode = ContentWriteMode.Create },
                    cancellationToken)
                .ConfigureAwait(false);
            await context.PublishAsync(
                    new SpeechOutputArtifactCapturedEvent(messageId, null, info.Address.ContentId, info.ContentType, audio.Duration),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Reading message {MessageId} aloud failed.", messageId);
            var handler = client?.GetService(typeof(IProviderErrorHandler)) as IProviderErrorHandler;
            await FailAsync(context, messageId, SpeechFailures.Describe(exception, handler, SpeechFailures.SynthesisFailed))
                .ConfigureAwait(false);
        }
    }

    private async Task FailAsync(AfterMessageTurnContext context, string messageId, ProviderErrorInfo error)
    {
        try
        {
            await context.PublishAsync(new SpeechOutputFailedEvent(messageId, null, error), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "Publishing the read-aloud failure of message {MessageId} failed.", messageId);
        }
    }

    // The input carried audio: an upload, a voice note, a stored or hosted audio file.
    internal static bool HasAudio(ChatMessage message) => message.Contents.Any(static content => content switch
    {
        DataContent data => AudioContent.IsAudioMediaType(data.MediaType),
        StoredContentReferenceContent stored => stored.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase),
        UriContent uri => uri.HasTopLevelMediaType("audio"),
        HostedFileContent hosted => hosted.HasTopLevelMediaType("audio"),
        TextContent text => text.AdditionalProperties?.ContainsKey(AudioContent.TranscribedFromPropertyKey) == true,
        _ => false
    });

    // The artifact's tags; thread-id only when the turn has a thread.
    private static Dictionary<string, string> ReadAloudTags(string messageId, string? threadId)
    {
        var tags = new Dictionary<string, string>
        {
            ["kind"] = "artifact",
            ["artifact-kind"] = "read-aloud",
            ["message-id"] = messageId
        };
        if (threadId is not null)
            tags["thread-id"] = threadId;
        return tags;
    }

    private static string Extension(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/mpeg" => ".mp3",
        "audio/opus" => ".opus",
        "audio/aac" => ".aac",
        "audio/flac" => ".flac",
        _ => string.Empty
    };
}
