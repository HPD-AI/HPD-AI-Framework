using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>The generated run-time overrides of <see cref="VoiceConfig"/>: reading, layering, applying and validating.</summary>
public sealed class VoiceConfigOverridesTests
{
    private static VoiceConfigOverrides Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return VoiceConfigOverrides.FromJson(document.RootElement, "Voice");
    }

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    [Fact]
    public void FromJson_ReadsEveryRunOverridableMember_WithNestedSectionsMergedMemberByMember()
    {
        var layer = Read("""
            { "enabled": false, "approvals": "speech", "readAloud": "whenInputWasAudio",
              "bargeIn": { "minWords": 2 }, "turn": { "commits": "provider", "preemptive": { "maxAttempts": 1 } },
              "output": { "chunking": "phrase" }, "recording": { "callAudio": true }, "uploads": { "handling": "reject" } }
            """);
        var agent = new VoiceConfig { Greeting = "Hi.", Turn = new VoiceTurnConfig { CompleteSilence = TimeSpan.FromSeconds(1), IncompleteSilence = TimeSpan.FromSeconds(3) } };
        var effective = layer.Apply(agent);

        Assert.False(effective.Enabled);
        Assert.Equal(VoiceApprovals.Speech, effective.Approvals);
        Assert.Equal(ReadAloudMode.WhenInputWasAudio, effective.ReadAloud);
        Assert.Equal(2, effective.BargeIn.MinWords);
        Assert.True(effective.BargeIn.Enabled);
        Assert.Equal(VoiceTranscriptCommits.Provider, effective.Turn.Commits);
        Assert.Equal(TimeSpan.FromSeconds(1), effective.Turn.CompleteSilence);
        Assert.Equal(1, effective.Turn.Preemptive.MaxAttempts);
        Assert.Equal(VoiceTextChunking.Phrase, effective.Output.Chunking);
        Assert.True(effective.Recording.CallAudio);
        Assert.Equal(UploadedAudioHandling.Reject, effective.Uploads.Handling);
        Assert.Equal("Hi.", effective.Greeting);
    }

    [Theory]
    [InlineData("""{ "greeting": "Hi" }""", "override_not_overridable", "Voice.greeting")]
    [InlineData("""{ "greetingRedialWindow": "00:01:00" }""", "override_not_overridable", "Voice.greetingRedialWindow")]
    [InlineData("""{ "approvalTimeout": "00:00:30" }""", "override_not_overridable", "Voice.approvalTimeout")]
    [InlineData("""{ "greting": "Hi" }""", "override_unknown_member", "Voice.greting")]
    [InlineData("""{ "Enabled": true }""", "override_unknown_member", "Voice.Enabled")]
    [InlineData("""{ "turn": { "silence": "00:00:01" } }""", "override_unknown_member", "Voice.turn.silence")]
    [InlineData("""{ "enabled": "yes" }""", "override_invalid_value", "Voice.enabled")]
    [InlineData("""{ "readAloud": 1 }""", "override_invalid_value", "Voice.readAloud")]
    [InlineData("""{ "approvals": "sometimes" }""", "override_invalid_value", "Voice.approvals")]
    [InlineData("""{ "turn": { "completeSilence": "soon" } }""", "override_invalid_value", "Voice.turn.completeSilence")]
    [InlineData("""{ "enabled": true, "enabled": false }""", "override_duplicate_member", "Voice.enabled")]
    [InlineData("""[]""", "override_invalid_type", "Voice")]
    public void FromJson_RefusesBadInput_WithTheFullPath(string json, string code, string path)
    {
        var error = Refused(json);

        Assert.Equal(code, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void FromJson_RefusesExplicitNull_ForEveryMemberThatCannotBeNull()
    {
        Assert.Equal("override_null_not_allowed", Refused("""{ "enabled": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "turn": null }""").Code);
        Assert.Equal("override_null_not_allowed", Refused("""{ "turn": { "commits": null } }""").Code);
    }

    [Fact]
    public void FromJson_ReadsAndValidatesResets()
    {
        var layer = Read("""{ "resets": ["/recording", "/turn/commits"] }""");
        var agent = new VoiceConfig
        {
            Recording = new VoiceRecordingConfig { CallAudio = true },
            Turn = new VoiceTurnConfig { Commits = VoiceTranscriptCommits.Provider }
        };

        // A reset gives the setting back to the agent's own value, never the library default.
        Assert.Equal(agent, layer.Apply(agent));
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/greeting"] }""").Code);
        Assert.Equal("override_reset_conflict", Refused("""{ "enabled": false, "resets": ["/enabled"] }""").Code);
    }

    [Fact]
    public void Layer_HigherWinsMemberByMember_AndAResetDropsTheLowerValue()
    {
        var lower = Read("""{ "readAloud": "always", "enabled": false, "turn": { "commitTimeout": "00:00:02", "commits": "local" } }""");
        var higher = Read("""{ "enabled": true, "approvals": "off", "turn": { "commits": "provider" }, "resets": ["/readAloud"] }""");

        var layered = VoiceConfigOverrides.Layer(lower, higher);
        var effective = layered.Apply(new VoiceConfig { ReadAloud = ReadAloudMode.WhenInputWasAudio });

        Assert.True(effective.Enabled);
        Assert.Equal(VoiceApprovals.Off, effective.Approvals);
        Assert.Equal(ReadAloudMode.WhenInputWasAudio, effective.ReadAloud);
        Assert.Equal(VoiceTranscriptCommits.Provider, effective.Turn.Commits);
        Assert.Equal(TimeSpan.FromSeconds(2), effective.Turn.CommitTimeout);
    }

    [Fact]
    public void AgentRunConfigLayer_AndSubAgentMerge_CombineVoiceTheSameWay()
    {
        var shared = new SubAgentRunConfig { Voice = new VoiceConfigOverrides { ReadAloud = ReadAloudMode.Always, Enabled = false } };
        var exact = new SubAgentRunConfig { Voice = new VoiceConfigOverrides { Enabled = true } };

        var viaLayer = AgentRunConfig.Layer(shared, exact).Voice!.Apply(new VoiceConfig());
        var viaMerge = SubAgentRunConfigurations.Merge(shared, exact, null).Voice!.Apply(new VoiceConfig());

        Assert.Equal(viaLayer, viaMerge);
        Assert.True(viaMerge.Enabled);
        Assert.Equal(ReadAloudMode.Always, viaMerge.ReadAloud);
    }

    [Fact]
    public void Validation_RunsOnTheEffectiveValue_WithTheMessagesOfTheRecord()
    {
        var bad = Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(
            new AgentRunConfig { Voice = new VoiceConfigOverrides { Turn = new VoiceTurnConfigOverrides { CompleteThreshold = 2 } } }, composition: null));
        Assert.Equal("Voice.Turn.CompleteThreshold must be from 0 to 1.", bad.Message);

        var layer = new VoiceConfigOverrides { Turn = new VoiceTurnConfigOverrides { CompleteSilence = TimeSpan.FromSeconds(2) } };
        var roomy = new VoiceConfig { Turn = new VoiceTurnConfig { IncompleteSilence = TimeSpan.FromSeconds(5) } };

        // Alone the layer is fine: the related silence belongs to the agent that supplies it.
        Assert.Empty(VoiceSettings.ValidateLayer(layer, "Voice"));
        Assert.Empty(VoiceSettings.ValidateAgainst(layer, roomy, "Voice"));
        Assert.Equal(["Voice.Turn.IncompleteSilence must be at least Turn.CompleteSilence."],
            VoiceSettings.ValidateAgainst(layer, new VoiceConfig(), "Voice"));
    }

    [Fact]
    public void AgentConfigValidation_StillRejectsInvalidAgentValues()
    {
        var errors = new VoiceConfig { Greeting = " ", ApprovalTimeout = TimeSpan.Zero }.Validate("Voice").ToArray();

        Assert.Contains("Voice.Greeting must have text, or be null for no greeting.", errors);
        Assert.Contains("Voice.ApprovalTimeout must be positive.", errors);
    }

    [Fact]
    public void SystemTextJson_ReadsAndWritesTheRunConfigThroughTheSourceGeneratedContexts()
    {
        const string json = """{"voice":{"readAloud":"always","turn":{"commits":"provider"},"resets":["/recording"]}}""";

        var run = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.AgentRunConfig)!;
        var written = JsonSerializer.Serialize(run, AgentEventJsonContext.Default.AgentRunConfig);

        Assert.Contains("\"voice\":{\"readAloud\":\"always\",\"turn\":{\"commits\":\"provider\"},\"resets\":[\"/recording\"]}", written);
        Assert.Throws<AgentRunConfigurationException>(() => JsonSerializer.Deserialize(
            """{"voice":{"greeting":"Hi"}}""", HPDJsonContext.Default.AgentRunConfig));
    }

    [Fact]
    public void JsonSchema_ListsOnlyTheRunOverridableMembers()
    {
        var properties = VoiceConfigOverrides.JsonSchema()["properties"]!.AsObject().Select(static pair => pair.Key).Order().ToArray();

        Assert.Equal(["approvals", "bargeIn", "enabled", "output", "readAloud", "recording", "resets", "turn", "uploads"], properties);
    }
}
