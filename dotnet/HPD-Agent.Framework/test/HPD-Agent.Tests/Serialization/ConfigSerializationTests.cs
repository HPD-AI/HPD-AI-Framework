using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Audio;
using HPD.Agent.Audio.Output;
using HPD.Agent.Audio.Policies;
using Xunit;

namespace HPD.Agent.Tests.Serialization;

/// <summary>
/// Tests for config serialization.
/// Verifies that AgentConfig with ToolHarnesses and Middlewares can be
/// serialized to JSON and deserialized back.
/// </summary>
public class ConfigSerializationTests
{
    [Fact]
    public void AgentConfig_OmittedCollapsing_DefaultsToEnabled()
    {
        var config = JsonSerializer.Deserialize("{}", HPDJsonContext.Default.AgentConfig);

        Assert.NotNull(config);
        Assert.True(config.Collapsing.Enabled);
    }

    [Fact]
    public void AgentConfig_ExplicitlyDisabledCollapsing_RemainsDisabled()
    {
        var config = JsonSerializer.Deserialize(
            """{ "collapsing": { "enabled": false } }""",
            HPDJsonContext.Default.AgentConfig);

        Assert.NotNull(config);
        Assert.False(config.Collapsing.Enabled);
    }

    [Fact]
    public void AgentConfig_NullCollapsing_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => JsonSerializer.Deserialize(
            """{ "collapsing": null }""",
            HPDJsonContext.Default.AgentConfig));
    }

    [Fact]
    public void AgentConfigSnapshot_PreservesCollapsingConfiguration()
    {
        var source = new AgentConfig
        {
            Collapsing = new CollapsingConfig
            {
                Enabled = false,
                MaxFunctionNamesInDescription = 3,
                EnableErrorRecovery = false,
                RecoveryHistoryMode = ContainerRecoveryHistoryMode.Preserve,
                HideToolHarnessInteractionsWithinTurn = false,
                NeverCollapse = ["SmallHarness"]
            }
        };

        var snapshot = AgentConfigSnapshot.Create(source);

        Assert.NotSame(source.Collapsing, snapshot.Collapsing);
        Assert.False(snapshot.Collapsing.Enabled);
        Assert.Equal(3, snapshot.Collapsing.MaxFunctionNamesInDescription);
        Assert.False(snapshot.Collapsing.EnableErrorRecovery);
        Assert.Equal(ContainerRecoveryHistoryMode.Preserve, snapshot.Collapsing.RecoveryHistoryMode);
        Assert.False(snapshot.Collapsing.HideToolHarnessInteractionsWithinTurn);
        Assert.Contains("SmallHarness", snapshot.Collapsing.NeverCollapse);
    }

    [Fact]
    public void AgentBuilder_DefaultsHarnessCollapsingToEnabled()
    {
        var builder = new AgentBuilder();

        Assert.True(builder.Config.Collapsing.Enabled);
    }

    [Fact]
    public void ConfigureHarnessCollapsing_CustomizesWithoutEnabling()
    {
        var builder = new AgentBuilder(new AgentConfig
        {
            Collapsing = new CollapsingConfig { Enabled = false }
        });

        builder.ConfigureHarnessCollapsing(config => config.NeverCollapse.Add("SmallHarness"));

        Assert.False(builder.Config.Collapsing.Enabled);
        Assert.Contains("SmallHarness", builder.Config.Collapsing.NeverCollapse);
    }

    [Fact]
    public void WithoutHarnessCollapsing_DisablesDefault()
    {
        var builder = new AgentBuilder().WithoutHarnessCollapsing();

        Assert.False(builder.Config.Collapsing.Enabled);
    }

    [Fact]
    public void ToolHarnessReference_SimpleString_RoundTrip()
    {
        // Arrange
        var reference = new ToolHarnessReference { Name = "MathToolHarness" };
        var options = new JsonSerializerOptions { WriteIndented = true };

        // Act
        var json = JsonSerializer.Serialize(reference, options);
        var deserialized = JsonSerializer.Deserialize<ToolHarnessReference>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("MathToolHarness", deserialized.Name);
        Assert.Null(deserialized.Functions);
        Assert.Null(deserialized.Config);
        Assert.Null(deserialized.Metadata);
    }

    [Fact]
    public void ToolHarnessReference_ImplicitConversion_FromString()
    {
        // Arrange & Act
        ToolHarnessReference reference = "SearchToolHarness";

        // Assert
        Assert.Equal("SearchToolHarness", reference.Name);
    }

    [Fact]
    public void ToolHarnessReference_RichSyntax_RoundTrip()
    {
        // Arrange
        var json = """
            {
              "name": "FileToolHarness",
              "functions": ["ReadFile", "WriteFile"],
              "config": { "basePath": "/tmp" },
              "metadata": { "allowDelete": false }
            }
            """;

        // Act
        var reference = JsonSerializer.Deserialize<ToolHarnessReference>(json);
        var serialized = JsonSerializer.Serialize(reference);
        var roundTripped = JsonSerializer.Deserialize<ToolHarnessReference>(serialized);

        // Assert
        Assert.NotNull(reference);
        Assert.Equal("FileToolHarness", reference.Name);
        Assert.NotNull(reference.Functions);
        Assert.Equal(2, reference.Functions.Count);
        Assert.Contains("ReadFile", reference.Functions);
        Assert.Contains("WriteFile", reference.Functions);
        Assert.True(reference.Config.HasValue);
        Assert.True(reference.Metadata.HasValue);

        Assert.NotNull(roundTripped);
        Assert.Equal("FileToolHarness", roundTripped.Name);
    }

    [Fact]
    public void ToolHarnessReference_RejectsRemovedMiddlewareConfigs()
    {
        const string json = """{"name":"DatabaseHarness","middlewareConfigs":{"RateLimit":{}}}""";

        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ToolHarnessReference>(json));
        Assert.Contains("Unknown harness reference property 'middlewareConfigs'", error.Message);
    }

    [Fact]
    public void MiddlewareReference_SimpleString_RoundTrip()
    {
        // Arrange
        var reference = new MiddlewareReference { Name = "LoggingMiddleware" };
        var options = new JsonSerializerOptions { WriteIndented = true };

        // Act
        var json = JsonSerializer.Serialize(reference, options);
        var deserialized = JsonSerializer.Deserialize<MiddlewareReference>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("LoggingMiddleware", deserialized.Name);
        Assert.Null(deserialized.Config);
    }

    [Fact]
    public void MiddlewareReference_ImplicitConversion_FromString()
    {
        // Arrange & Act
        MiddlewareReference reference = "RetryMiddleware";

        // Assert
        Assert.Equal("RetryMiddleware", reference.Name);
    }

    [Fact]
    public void MiddlewareReference_RichSyntax_RoundTrip()
    {
        // Arrange
        var json = """
            {
              "name": "RateLimitMiddleware",
              "config": { "requestsPerMinute": 60 }
            }
            """;

        // Act
        var reference = JsonSerializer.Deserialize<MiddlewareReference>(json);
        var serialized = JsonSerializer.Serialize(reference);
        var roundTripped = JsonSerializer.Deserialize<MiddlewareReference>(serialized);

        // Assert
        Assert.NotNull(reference);
        Assert.Equal("RateLimitMiddleware", reference.Name);
        Assert.True(reference.Config.HasValue);

        Assert.NotNull(roundTripped);
        Assert.Equal("RateLimitMiddleware", roundTripped.Name);
    }

    [Fact]
    public void AgentConfig_WithToolHarnesses_RoundTrip()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            SystemInstructions = "You are a helpful assistant.",
            ToolHarnesses = new List<ToolHarnessReference>
            {
                "MathToolHarness",
                new ToolHarnessReference
                {
                    Name = "SearchToolHarness",
                    Functions = new List<string> { "WebSearch" }
                }
            }
        };

        // Act
        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var deserialized = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal("TestAgent", deserialized.Name);
        Assert.Equal(2, deserialized.ToolHarnesses.Count);
        Assert.Equal("MathToolHarness", deserialized.ToolHarnesses[0].Name);
        Assert.Equal("SearchToolHarness", deserialized.ToolHarnesses[1].Name);
    }

    [Fact]
    public void AgentConfig_WithMiddlewares_RoundTrip()
    {
        // Arrange
        var config = new AgentConfig
        {
            Name = "TestAgent",
            Middlewares = new List<MiddlewareReference>
            {
                "LoggingMiddleware",
                new MiddlewareReference { Name = "RetryMiddleware" }
            }
        };

        // Act
        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var deserialized = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Equal(2, deserialized.Middlewares.Count);
        Assert.Equal("LoggingMiddleware", deserialized.Middlewares[0].Name);
        Assert.Equal("RetryMiddleware", deserialized.Middlewares[1].Name);
    }

    [Fact]
    public void AgentConfig_WithAudio_RoundTripsThroughSourceGeneratedContext()
    {
        var config = new AgentConfig
        {
            Name = "VoiceAgent",
            Audio = new AudioConfig
            {
                Enabled = true,
                InputMode = AudioInputMode.BatchSpeechToText,
                OutputMode = AudioOutputMode.TextToSpeech,
                AssistantOutputMode = AssistantOutputSynthesisMode.ProgressiveWithFinalFallback,
                ProgressiveRouteMode = ProgressiveTextToSpeechRouteMode.ForcePushText,
                PushTextAggregationMode = PushTextInputAggregationMode.Sentence,
                ArtifactCapturePolicy = AssistantAudioArtifactCapturePolicy.MetadataOnly,
                EnablePlayback = true,
                Policy = new AudioPolicySet
                {
                    InputMedia = new InputMediaPolicy
                    {
                        HandlingMode = InputMediaHandlingMode.TranscribeOnly,
                        AllowBatchTranscription = true,
                        RetainInputMediaArtifact = true,
                        AllowDerivedTextPersistence = false,
                        AllowDigestCapture = false
                    },
                    Trace = new TraceCapturePolicy
                    {
                        CaptureTraceRecords = true,
                        CaptureRawMedia = false,
                        CaptureProviderPayloads = true
                    },
                    Privacy = new PrivacyPolicy
                    {
                        RedactRawAudioByDefault = true,
                        AllowMetadataOnlyReplay = true,
                        AllowTranscriptReplay = false
                    },
                    ThreadProjection = new ThreadProjectionPolicy
                    {
                        ProjectCommittedUserTurns = true,
                        ProjectCommittedAssistantOutputs = true,
                        ProjectInputContentMetadata = true,
                        ProjectRawInputMedia = false
                    }
                },
                Pacing = new TextToSpeechPacingOptions
                {
                    Mode = TextToSpeechPacingMode.Phrase,
                    First = new TextToSpeechFirstSegmentOptions
                    {
                        MinCharacters = 12,
                        MaxCharacters = 80,
                        EmitFirstSafeSentenceImmediately = false
                    },
                    Continuation = new TextToSpeechContinuationOptions
                    {
                        MaxCharacters = 160,
                        PreferSentenceBoundaries = false,
                        AllowPhraseBoundaries = true,
                        MaxInFlightSynthesisRequests = 2
                    },
                    Filtering = new TextToSpeechFilteringOptions
                    {
                        Enabled = true,
                        RemoveCodeBlocks = false,
                        EmojiPolicy = TextToSpeechEmojiPolicy.Verbalize
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var deserialized = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        Assert.NotNull(deserialized?.Audio);
        Assert.Equal(AudioInputMode.BatchSpeechToText, deserialized.Audio.InputMode);
        Assert.Equal(AudioOutputMode.TextToSpeech, deserialized.Audio.OutputMode);
        Assert.Equal(AssistantOutputSynthesisMode.ProgressiveWithFinalFallback, deserialized.Audio.AssistantOutputMode);
        Assert.Equal(ProgressiveTextToSpeechRouteMode.ForcePushText, deserialized.Audio.ProgressiveRouteMode);
        Assert.Equal(PushTextInputAggregationMode.Sentence, deserialized.Audio.PushTextAggregationMode);
        Assert.Equal(AssistantAudioArtifactCapturePolicy.MetadataOnly, deserialized.Audio.ArtifactCapturePolicy);
        Assert.True(deserialized.Audio.EnablePlayback);
        Assert.NotNull(deserialized.Audio.Policy);
        Assert.Equal(InputMediaHandlingMode.TranscribeOnly, deserialized.Audio.Policy.InputMedia.HandlingMode);
        Assert.False(deserialized.Audio.Policy.InputMedia.AllowDerivedTextPersistence);
        Assert.True(deserialized.Audio.Policy.Trace.CaptureProviderPayloads);
        Assert.False(deserialized.Audio.Policy.Privacy.AllowTranscriptReplay);
        Assert.NotNull(deserialized.Audio.Pacing);
        Assert.Equal(TextToSpeechPacingMode.Phrase, deserialized.Audio.Pacing.Mode);
        Assert.Equal(12, deserialized.Audio.Pacing.First.MinCharacters);
        Assert.Equal(160, deserialized.Audio.Pacing.Continuation.MaxCharacters);
        Assert.Equal(TextToSpeechEmojiPolicy.Verbalize, deserialized.Audio.Pacing.Filtering.EmojiPolicy);
    }

    [Fact]
    public void AgentRunConfig_WithAudio_RoundTripsThroughSourceGeneratedContext()
    {
        var config = new AgentRunConfig
        {
            Clients = new AgentClientsConfig
            {
                TextToSpeech = new TextToSpeechClientConfig
                {
                    VoiceId = "voice-run",
                    Language = "en-US",
                    AudioFormat = "pcm16",
                    Speed = 1.25f
                }
            },
            Audio = new AudioRunConfig
            {
                Enabled = false,
                InputMode = AudioInputMode.ReferenceOnly,
                OutputMode = AudioOutputMode.TextOnly,
                AssistantOutputMode = AssistantOutputSynthesisMode.FinalText,
                ProgressiveRouteMode = ProgressiveTextToSpeechRouteMode.ForceSegment,
                PushTextAggregationMode = PushTextInputAggregationMode.ManualFlush,
                ArtifactCapturePolicy = AssistantAudioArtifactCapturePolicy.DigestOnly,
                ContentType = "audio/pcm",
                EnablePlayback = true,
                Pacing = new TextToSpeechPacingOptions
                {
                    Mode = TextToSpeechPacingMode.TokenBatch,
                    First = new TextToSpeechFirstSegmentOptions
                    {
                        MinCharacters = 8
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentRunConfig);
        var deserialized = JsonSerializer.Deserialize<AgentRunConfig>(json, HPDJsonContext.Default.AgentRunConfig);

        Assert.NotNull(deserialized?.Audio);
        Assert.False(deserialized.Audio.Enabled);
        Assert.Equal(AudioInputMode.ReferenceOnly, deserialized.Audio.InputMode);
        Assert.Equal(AudioOutputMode.TextOnly, deserialized.Audio.OutputMode);
        Assert.Equal(AssistantOutputSynthesisMode.FinalText, deserialized.Audio.AssistantOutputMode);
        Assert.Equal(ProgressiveTextToSpeechRouteMode.ForceSegment, deserialized.Audio.ProgressiveRouteMode);
        Assert.Equal(PushTextInputAggregationMode.ManualFlush, deserialized.Audio.PushTextAggregationMode);
        Assert.Equal(AssistantAudioArtifactCapturePolicy.DigestOnly, deserialized.Audio.ArtifactCapturePolicy);
        Assert.Equal("voice-run", deserialized.Clients.TextToSpeech!.VoiceId);
        Assert.Equal("en-US", deserialized.Clients.TextToSpeech.Language);
        Assert.Equal("pcm16", deserialized.Clients.TextToSpeech.AudioFormat);
        Assert.Equal("audio/pcm", deserialized.Audio.ContentType);
        Assert.Equal(1.25f, deserialized.Clients.TextToSpeech.Speed);
        Assert.True(deserialized.Audio.EnablePlayback);
        Assert.NotNull(deserialized.Audio.Pacing);
        Assert.Equal(TextToSpeechPacingMode.TokenBatch, deserialized.Audio.Pacing.Mode);
        Assert.Equal(8, deserialized.Audio.Pacing.First.MinCharacters);
    }

    [Fact]
    public void AgentConfig_CompleteExample_RoundTrip()
    {
        
        var json = """
            {
              "name": "ResearchAgent",
              "systemInstructions": "You are a research assistant.",
              "toolHarnesses": [
                "MathToolHarness",
                { "name": "SearchToolHarness" },
                { "name": "FileToolHarness", "functions": ["ReadFile"] }
              ],
              "middlewares": [
                "LoggingMiddleware",
                "RetryMiddleware"
              ],
              "collapsing": {
                "enabled": true,
                "neverCollapse": ["MathToolHarness"]
              }
            }
            """;

        // Act
        var config = JsonSerializer.Deserialize<AgentConfig>(json, HPDJsonContext.Default.AgentConfig);

        // Assert
        Assert.NotNull(config);
        Assert.Equal("ResearchAgent", config.Name);
        Assert.Equal("You are a research assistant.", config.SystemInstructions);

        // ToolHarnesses
        Assert.Equal(3, config.ToolHarnesses.Count);
        Assert.Equal("MathToolHarness", config.ToolHarnesses[0].Name);
        Assert.Equal("SearchToolHarness", config.ToolHarnesses[1].Name);
        Assert.Equal("FileToolHarness", config.ToolHarnesses[2].Name);
        Assert.Single(config.ToolHarnesses[2].Functions!);
        Assert.Equal("ReadFile", config.ToolHarnesses[2].Functions![0]);

        // Middlewares
        Assert.Equal(2, config.Middlewares.Count);
        Assert.Equal("LoggingMiddleware", config.Middlewares[0].Name);
        Assert.Equal("RetryMiddleware", config.Middlewares[1].Name);

        // Collapsing
        Assert.True(config.Collapsing.Enabled);
        Assert.Contains("MathToolHarness", config.Collapsing.NeverCollapse);
    }

    [Fact]
    public void ToolHarnessReference_StringSyntax_Serialization()
    {
        // Arrange - simple reference should serialize as string
        var reference = new ToolHarnessReference { Name = "MathToolHarness" };

        // Act
        var json = JsonSerializer.Serialize(reference);

        // Assert - should be serialized as simple string
        Assert.Equal("\"MathToolHarness\"", json);
    }

    [Fact]
    public void ToolHarnessReference_RichSyntax_Serialization()
    {
        // Arrange - reference with config should serialize as object
        var reference = new ToolHarnessReference
        {
            Name = "SearchToolHarness",
            Functions = new List<string> { "WebSearch" }
        };

        // Act
        var json = JsonSerializer.Serialize(reference);
        var parsed = JsonDocument.Parse(json);

        // Assert - should be serialized as object
        Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind);
        Assert.Equal("SearchToolHarness", parsed.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void MiddlewareReference_StringSyntax_Serialization()
    {
        // Arrange - simple reference should serialize as string
        var reference = new MiddlewareReference { Name = "LoggingMiddleware" };

        // Act
        var json = JsonSerializer.Serialize(reference);

        // Assert - should be serialized as simple string
        Assert.Equal("\"LoggingMiddleware\"", json);
    }
}
