using HPD.Agent.ErrorHandling;
using HPD.Agent.Serialization;

namespace HPD.Agent.Voice.Tests;

/// <summary>The voice events are in the application's event composition, with their durability, and round-trip.</summary>
public sealed class VoiceEventTests
{
    internal static AgentEventComposition Composition =>
        AgentEventCompositionHost.TryGetApplication(typeof(VoiceEventTests).Assembly.GetName().Name!, out var composition)
            ? composition
            : throw new InvalidOperationException("The generated test event composition was not initialized.");

    public static TheoryData<AgentEvent, string, AgentEventDurability, string> Events => new()
    {
        { new CallStartedEvent("c1", "sip", "inbound", "+15551234567", "Ann", true), "CALL_STARTED", AgentEventDurability.Durable, "call" },
        {
            new CallEndedEvent("c1", CallEndReason.Transferred, TimeSpan.FromSeconds(42), 2, 3, 1, ["support", "billing"]),
            "CALL_ENDED", AgentEventDurability.Durable, "call"
        },
        {
            new CallFailedEvent("c1", new ProviderErrorInfo { Code = "provider.configuration_invalid", Message = "The API key is missing." }, HPD.Agent.Providers.ProviderClientFamily.TextToSpeech),
            "CALL_FAILED", AgentEventDurability.Durable, "call"
        },
        { new CallTransferredEvent("c1", "sip:queue@pbx.example.com"), "CALL_TRANSFERRED", AgentEventDurability.Durable, "call" },
        { new CallBridgedEvent("c1", "+15553334444", "c2"), "CALL_BRIDGED", AgentEventDurability.Durable, "call" },
        {
            new CallBridgeEndedEvent("c1", "c2", "bridged-party", TimeSpan.FromSeconds(30)),
            "CALL_BRIDGE_ENDED", AgentEventDurability.Durable, "call"
        },
        {
            new CallRecordingCapturedEvent("c1", "content-2", "audio/wav", TimeSpan.FromSeconds(42), ["caller", "agent"]),
            "CALL_RECORDING_CAPTURED", AgentEventDurability.Durable, "call"
        },
        { new CallerSpeechStartedEvent("c1", TimeSpan.FromSeconds(1)), "CALLER_SPEECH_STARTED", AgentEventDurability.LiveOnly, "call" },
        {
            new CallTurnLatencyEvent(
                "c1", "u1", [TimeSpan.FromMilliseconds(-200), TimeSpan.FromMilliseconds(700)], TimeSpan.FromMilliseconds(1000),
                "adopted", 1, TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(1010), TimeSpan.FromMilliseconds(1300),
                TimeSpan.FromMilliseconds(1600)),
            "CALL_TURN_LATENCY", AgentEventDurability.LiveOnly, "call"
        },
        {
            new CallerSpeechEndedEvent("c1", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)),
            "CALLER_SPEECH_ENDED", AgentEventDurability.LiveOnly, "call"
        },
        { new SpeechOutputStartedEvent("m1", "c1"), "SPEECH_OUTPUT_STARTED", AgentEventDurability.LiveOnly, "speech-output" },
        {
            new SpeechOutputProgressEvent("m1", null, TimeSpan.FromMilliseconds(500), "Our hours are"),
            "SPEECH_OUTPUT_PROGRESS", AgentEventDurability.LiveOnly, "speech-output"
        },
        {
            new SpeechOutputPausedEvent("m1", "c1", TimeSpan.FromMilliseconds(800), 9),
            "SPEECH_OUTPUT_PAUSED", AgentEventDurability.LiveOnly, "speech-output"
        },
        {
            new SpeechOutputResumedEvent("m1", "c1", TimeSpan.FromMilliseconds(800)),
            "SPEECH_OUTPUT_RESUMED", AgentEventDurability.LiveOnly, "speech-output"
        },
        {
            new SpeechOutputCompletedEvent("m1", "c1", TimeSpan.FromSeconds(3)),
            "SPEECH_OUTPUT_COMPLETED", AgentEventDurability.LiveOnly, "speech-output"
        },
        {
            new SpeechOutputInterruptedEvent("m1", "c1", TimeSpan.FromSeconds(1), "Our hours are"),
            "SPEECH_OUTPUT_INTERRUPTED", AgentEventDurability.LiveOnly, "speech-output"
        },
        { new SpeechOutputFailedEvent("m1", "c1", new ProviderErrorInfo { Code = "tts.synthesis_failed", Message = "TTS failed", StatusCode = 402 }), "SPEECH_OUTPUT_FAILED", AgentEventDurability.LiveOnly, "speech-output" },
        {
            new SpeechOutputArtifactCapturedEvent("m1", null, "content-1", "audio/wav", TimeSpan.FromSeconds(3)),
            "SPEECH_OUTPUT_ARTIFACT_CAPTURED", AgentEventDurability.Durable, "speech-output"
        }
    };

    [Theory]
    [MemberData(nameof(Events))]
    public void Event_IsRegistered_WithItsDurabilityAndFamily_AndRoundTrips(
        AgentEvent evt,
        string discriminator,
        AgentEventDurability durability,
        string family)
    {
        var codec = Composition.Codec;
        Assert.True(codec.TryGetByType(evt.GetType(), out var descriptor));
        Assert.Equal(discriminator, descriptor.Discriminator);
        Assert.Equal(durability, descriptor.Durability);
        Assert.Equal(family, descriptor.FamilyId);

        var json = codec.Serialize(evt);
        var read = codec.DeserializeEvent(json);

        Assert.IsType(evt.GetType(), read);
        Assert.Equal(json, codec.Serialize(read));
    }
}
