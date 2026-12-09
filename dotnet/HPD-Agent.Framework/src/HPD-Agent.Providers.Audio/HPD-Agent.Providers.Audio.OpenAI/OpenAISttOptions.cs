#pragma warning disable MEAI001 // HPD-Agent intentionally wraps the experimental Microsoft.Extensions.AI audio contracts.
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;

namespace HPD.Agent.Providers.Audio.OpenAI;

/// <summary>OpenAI-specific speech-to-text operation options.</summary>
public sealed class OpenAISttOptions : global::HPD.Agent.ISpeechToTextProviderOptions
{
    /// <summary>Gets or sets the transcription prompt.</summary>
    [JsonPropertyName("prompt")]
    public string? Prompt { get; set; }

    /// <summary>Gets or sets transcription sampling temperature.</summary>
    [JsonPropertyName("temperature")]
    public float? Temperature { get; set; }

    /// <summary>Gets or sets the OpenAI transcription response format.</summary>
    [JsonPropertyName("responseFormat")]
    public string? ResponseFormat { get; set; }

    /// <summary>Gets or sets requested timestamp granularities.</summary>
    [JsonPropertyName("timestampGranularities")]
    public string[]? TimestampGranularities { get; set; }

    /// <summary>Gets or sets whether token log probabilities are requested.</summary>
    [JsonPropertyName("includeLogprobs")]
    public bool? IncludeLogprobs { get; set; }

    /// <summary>Gets or sets literal vocabulary hints for retained realtime transcription.</summary>
    [JsonPropertyName("keywords")]
    public string[]? Keywords { get; set; }

    /// <summary>Gets or sets the retained transcription delay: minimal, low, medium, high, or xhigh.</summary>
    [JsonPropertyName("realtimeDelay")]
    public string? RealtimeDelay { get; set; }

    /// <summary>
    /// The server turn detection's speech threshold, from 0 to 1, when the provider commits (<c>Voice.Turn.Commits</c>
    /// is <c>Provider</c>, on <c>gpt-transcribe</c>). Null uses 0.5.
    /// </summary>
    [JsonPropertyName("serverVadThreshold")]
    public double? ServerVadThreshold { get; set; }

    /// <summary>
    /// The audio before detected speech that the server's turn detection keeps, in milliseconds, when the provider
    /// commits. Null uses 600.
    /// </summary>
    [JsonPropertyName("serverVadPrefixPaddingMilliseconds")]
    public int? ServerVadPrefixPaddingMilliseconds { get; set; }

    /// <summary>
    /// The silence, in milliseconds, after which the server's turn detection commits, when the provider commits. Null
    /// uses 350.
    /// </summary>
    [JsonPropertyName("serverVadSilenceDurationMilliseconds")]
    public int? ServerVadSilenceDurationMilliseconds { get; set; }

    /// <summary>The problem with the server turn-detection settings, or null when they are valid.</summary>
    internal static string? ValidateServerVad(OpenAISttOptions options)
    {
        if (options.ServerVadThreshold is { } threshold && (double.IsNaN(threshold) || threshold is < 0 or > 1))
            return "OpenAI serverVadThreshold must be from 0 to 1.";
        if (options.ServerVadPrefixPaddingMilliseconds is < 0)
            return "OpenAI serverVadPrefixPaddingMilliseconds must not be negative.";
        if (options.ServerVadSilenceDurationMilliseconds is <= 0)
            return "OpenAI serverVadSilenceDurationMilliseconds must be positive.";
        return null;
    }
}
