#pragma warning disable MEAI001 // Speech-to-text contracts are experimental in Microsoft.Extensions.AI.
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>
/// Applies <see cref="VoiceConfig.Uploads"/> to the audio files in a turn's user messages, before they are stored or
/// sent. A chat model gets a transcript made with the agent's speech-to-text client (the default), a note that a file
/// was sent, or the file itself when the agent says its model takes audio; or the run is refused. A run on a realtime
/// model is left alone: the realtime model hears the audio itself.
/// </summary>
/// <remarks>
/// Built in, ahead of <see cref="ContentLifecycleMiddleware"/>, so a file the model is not given is never stored as the
/// model's input. The speech-to-text client is the run's (<see cref="AgentClientSet.GetSpeechToTextAsync"/>), resolved
/// only when a transcript is needed.
/// </remarks>
internal sealed class UploadedAudioMiddleware : IAgentMiddleware
{
    /// <inheritdoc />
    public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        if (context.RunConfig.Clients.Transport.GetValueOrDefault() is AgentModelTransportMode.Realtime)
            return;
        if (!context.UserInputMessages.Any(static message => message.Contents.Any(IsAudio)))
            return;

        var uploads = VoiceSettings.Resolve(context.RunConfig.Voice, context.AgentConfig?.Voice).Uploads;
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
        if (handling == UploadedAudioHandling.SendToModel)
            return;
        if (handling == UploadedAudioHandling.Reject)
            throw Refused("uploaded_audio.rejected",
                "The message has an audio file, and this agent refuses audio files (Voice.Uploads.Handling is Reject).");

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
                    : await TranscribeAsync(content, SpeechToTextAsync, cancellationToken).ConfigureAwait(false));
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
        Func<ValueTask<ISpeechToTextClient?>> speechToText,
        CancellationToken cancellationToken)
    {
        if (content is not DataContent data)
            throw Refused("uploaded_audio.not_transcribable",
                $"The message has an audio file by reference ({MediaTypeOf(content)}); a chat model does not take audio, " +
                "and only an audio file sent with its bytes can be transcribed.");
        var client = await speechToText().ConfigureAwait(false)
            ?? throw Refused("uploaded_audio.no_speech_to_text",
                "The message has an audio file, and this agent has no speech-to-text client to transcribe it for its chat " +
                "model. Set Clients.SpeechToText, set Voice.Uploads.Handling to SendToModel for a model that takes audio, or use the realtime transport.");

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
