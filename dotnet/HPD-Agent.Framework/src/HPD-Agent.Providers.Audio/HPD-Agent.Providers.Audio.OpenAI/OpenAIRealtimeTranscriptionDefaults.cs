#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI realtime contracts.
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Audio.OpenAI;

/// <summary>
/// Gives a realtime session that asks for input transcription with no model
/// <see cref="OpenAIAudioProvider.DefaultRealtimeInputTranscriptionModel"/>: OpenAI names no default for it.
/// </summary>
/// <remarks>
/// The options' <see cref="TranscriptionOptions"/> is filled in place: the realtime executor builds a new one for each
/// session it opens.
/// </remarks>
internal sealed class OpenAIRealtimeTranscriptionDefaults(IRealtimeClient inner) : DelegatingRealtimeClient(inner)
{
    public override Task<IRealtimeClientSession> CreateSessionAsync(
        RealtimeSessionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options?.TranscriptionOptions is { } transcription && string.IsNullOrWhiteSpace(transcription.ModelId))
            transcription.ModelId = OpenAIAudioProvider.DefaultRealtimeInputTranscriptionModel;
        return base.CreateSessionAsync(options, cancellationToken);
    }
}
