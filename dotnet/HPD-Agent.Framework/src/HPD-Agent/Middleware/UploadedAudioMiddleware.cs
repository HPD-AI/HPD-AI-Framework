#pragma warning disable MEAI001 // Speech-to-text contracts are experimental in Microsoft.Extensions.AI.
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>
/// Applies <see cref="VoiceConfig.Uploads"/> to the audio files in a turn's user messages, before they are stored or
/// sent: the model gets the file, a transcript made with the agent's speech-to-text client, or a note that a file was
/// sent; or the run is refused. A run on a realtime model is left alone: the realtime model takes the audio itself.
/// </summary>
/// <remarks>
/// Built in, ahead of <see cref="ContentLifecycleMiddleware"/>, so a file the model is not given is never stored as the
/// model's input. The speech-to-text client is the run's (<see cref="AgentClientSet.GetSpeechToTextAsync"/>), resolved
/// only when a transcript is needed.
/// </remarks>
internal sealed class UploadedAudioMiddleware : IAgentMiddleware
{
    private readonly IReadOnlyList<ProviderDescriptor> _providers;

    /// <param name="providers">The runtime's providers, whose catalog models say which chat models take audio.</param>
    public UploadedAudioMiddleware(IReadOnlyList<ProviderDescriptor> providers) => _providers = providers;

    /// <inheritdoc />
    public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        if (context.RunConfig.Clients.Transport is AgentModelTransportMode.Realtime)
            return;
        if (!context.UserInputMessages.Any(static message => message.Contents.Any(IsAudio)))
            return;

        var uploads = (context.AgentConfig?.Voice ?? new VoiceConfig()).With(context.RunConfig.Voice).Uploads;
        ISpeechToTextClient? speechToText = null;
        var speechToTextResolved = false;
        async ValueTask<ISpeechToTextClient?> SpeechToTextAsync()
        {
            if (!speechToTextResolved)
            {
                speechToText = context.ClientSet is { } clients
                    ? await clients.GetSpeechToTextAsync(cancellationToken).ConfigureAwait(false)
                    : null;
                speechToTextResolved = true;
            }
            return speechToText;
        }

        var handling = uploads.Handling;
        if (handling == UploadedAudioHandling.Reject)
            throw Refused("uploaded_audio.rejected",
                "The message has an audio file, and this agent refuses audio files (Voice.Uploads.Handling is Reject).");

        if (handling == UploadedAudioHandling.RouteByModel)
        {
            var takesAudio = uploads.ModelTakesAudio ?? ChatModelTakesAudio(context);
            if (takesAudio is null)
                takesAudio = !uploads.AllowTranscription || await SpeechToTextAsync().ConfigureAwait(false) is null;
            if (takesAudio == true)
                return;
        }

        for (var index = 0; index < context.UserInputMessages.Count; index++)
        {
            var message = context.UserInputMessages[index];
            if (!message.Contents.Any(IsAudio))
                continue;
            var contents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
            {
                if (!IsAudio(content))
                {
                    contents.Add(content);
                    continue;
                }
                contents.Add(handling == UploadedAudioHandling.ReferenceOnly
                    ? Reference(content)
                    : await TranscribeAsync(content, uploads, SpeechToTextAsync, cancellationToken).ConfigureAwait(false));
            }
            context.UserInputMessages[index] = new ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                AdditionalProperties = message.AdditionalProperties,
                CreatedAt = message.CreatedAt,
                MessageId = message.MessageId,
                RawRepresentation = message.RawRepresentation
            };
        }
    }

    private static async Task<AIContent> TranscribeAsync(
        AIContent content,
        VoiceUploadsConfig uploads,
        Func<ValueTask<ISpeechToTextClient?>> speechToText,
        CancellationToken cancellationToken)
    {
        if (!uploads.AllowTranscription)
            throw Refused("uploaded_audio.transcription_not_allowed",
                "The message has an audio file the model does not take, and Voice.Uploads.AllowTranscription is false.");
        if (content is not DataContent data)
            throw Refused("uploaded_audio.not_transcribable",
                $"The message has an audio file by reference ({MediaTypeOf(content)}) that the model does not take; " +
                "only an audio file sent with its bytes can be transcribed.");
        var client = await speechToText().ConfigureAwait(false)
            ?? throw Refused("uploaded_audio.no_speech_to_text",
                "The message has an audio file the model does not take, and the agent has no speech-to-text client to " +
                "transcribe it. Set Clients.SpeechToText, use a model that takes audio, or set Voice.Uploads.Handling.");

        using var stream = new MemoryStream(data.Data.ToArray(), writable: false);
        var response = await client.GetTextAsync(stream, new SpeechToTextOptions(), cancellationToken).ConfigureAwait(false);
        var name = string.IsNullOrWhiteSpace(data.Name) ? string.Empty : $" of {data.Name}";
        return new TextContent($"[Audio transcript{name}] {response.Text}")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AudioContent.TranscribedFromPropertyKey] = data.MediaType
            }
        };
    }

    private static TextContent Reference(AIContent content)
    {
        var name = content switch
        {
            DataContent { Name: { Length: > 0 } dataName } => $" {dataName}",
            _ => string.Empty
        };
        var size = content is DataContent data ? $", {data.Data.Length} bytes" : string.Empty;
        return new TextContent($"[Audio file{name} ({MediaTypeOf(content)}{size}) was sent; it is not available to you]");
    }

    /// <summary>Whether the catalog lists the run's chat model with audio input; null when it does not list the model.</summary>
    private bool? ChatModelTakesAudio(BeforeMessageTurnContext context)
    {
        var chat = context.ClientSet?.GetResolvedConfig(ProviderClientFamily.Chat) ?? context.AgentConfig?.Clients.Chat;
        if (chat?.Provider?.Key is not { } providerKey || chat.ModelName is not { } modelName)
            return null;
        var provider = _providers.FirstOrDefault(provider =>
            string.Equals(provider.Key, providerKey, StringComparison.OrdinalIgnoreCase) ||
            provider.Aliases.Contains(providerKey, StringComparer.OrdinalIgnoreCase));
        var model = provider?.Models.FirstOrDefault(model => string.Equals(model.Id, modelName, StringComparison.Ordinal));
        return model?.InputModalities.Contains("audio", StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsAudio(AIContent content) => content switch
    {
        DataContent data => AudioContent.IsAudioMediaType(data.MediaType),
        UriContent uri => uri.HasTopLevelMediaType("audio"),
        HostedFileContent hosted => hosted.HasTopLevelMediaType("audio"),
        _ => false
    };

    private static string MediaTypeOf(AIContent content) => content switch
    {
        DataContent data => data.MediaType,
        UriContent uri => uri.MediaType,
        HostedFileContent hosted => hosted.MediaType ?? "audio",
        _ => "audio"
    };

    private static AgentRunConfigurationException Refused(string code, string message) =>
        new(code, "voice.uploads", message);
}
