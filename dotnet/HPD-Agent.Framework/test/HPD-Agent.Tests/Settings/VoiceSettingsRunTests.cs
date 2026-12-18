using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Serialization;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>The one voice settings type as a run: every run-settable member over the definition, nested groups, resets, sub-agent merge, strict JSON and documents.</summary>
public class VoiceSettingsRunTests
{
    private static List<string> R(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);

    /// <summary>An agent definition that sets every voice member to a value that is not the default.</summary>
    private const string FullAgent = """
        {
          "enabled": false, "greeting": "Hello.", "greetingRedialWindow": "00:01:00", "approvals": "speech", "approvalTimeout": "00:00:20", "readAloud": "whenInputWasAudio",
          "bargeIn": { "enabled": false, "minSpeech": "00:00:00.5000000", "minWords": 2, "resumeAfterFalseInterruption": false, "falseInterruptionTimeout": "00:00:03" },
          "turn": {
            "completeSilence": "00:00:00.4000000", "incompleteSilence": "00:00:02", "completeThreshold": 0.6, "transcriptWait": "00:00:02", "commits": "provider",
            "commitTimeout": "00:00:06", "ignoreBackchannels": false,
            "preemptive": { "enabled": false, "maxAttempts": 2, "maxSpeechDuration": "00:00:08", "timeout": "00:00:04" }
          },
          "output": { "chunking": "phrase", "transcriptTiming": "generated", "maxChunkCharacters": 200, "stripMarkdown": false },
          "recording": { "callAudio": true, "replyAudio": true },
          "uploads": { "handling": "reject" }
        }
        """;

    private static AgentConfig Agent(string voice = FullAgent) => HpdAgentConfigSerializer.Deserialize($$"""{ "name": "a", "voice": {{voice}} }""")!;
    private static AgentRunConfig Run(string voice) => HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "voice": {{voice}} }""")!;

    private static JsonNode Json(VoiceSettings voice) => JsonNode.Parse(Settings.ToJson(voice).GetRawText())!;

    // --- shape and defaults --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Members_AreRunSettable_ExceptTheGreetingRedialWindowAndApprovalTimeout()
    {
        Assert.Equal("voice", VoiceSettings.Section);
        var definitionOnly = VoiceSettings.Members.Where(static member => !member.RunSettable).Select(static member => member.Name).ToArray();
        Assert.Equal(new[] { "greeting", "greetingRedialWindow", "approvalTimeout" }, definitionOnly);
        foreach (var group in new[] { "bargeIn", "turn", "output", "recording", "uploads" })
            Assert.True(VoiceSettings.Members.Single(member => member.Name == group).IsGroup, group);
        Assert.True(VoiceTurnSettings.Members.Single(static member => member.Name == "preemptive").IsGroup);
        Assert.All(VoiceSettings.Members.Where(static member => member.RunSettable), static member => Assert.Equal(Combine.Replace, member.Combine));
        Assert.All(VoiceTurnSettings.Members, static member => Assert.True(member.RunSettable));
    }

    [Fact]
    public void Defaults_MatchTheFormerVoiceConfig()
    {
        var voice = new VoiceSettings();
        Assert.True(voice.Enabled); Assert.Null(voice.Greeting); Assert.Equal(TimeSpan.FromMinutes(2), voice.GreetingRedialWindow);
        Assert.Equal(VoiceApprovals.SpeechOrDtmf, voice.Approvals); Assert.Equal(TimeSpan.FromSeconds(15), voice.ApprovalTimeout);
        Assert.Equal(ReadAloudMode.Off, voice.ReadAloud);
        Assert.Equal((true, TimeSpan.FromMilliseconds(300), 0, true, TimeSpan.FromSeconds(2)),
            (voice.BargeIn.Enabled, voice.BargeIn.MinSpeech, voice.BargeIn.MinWords, voice.BargeIn.ResumeAfterFalseInterruption, voice.BargeIn.FalseInterruptionTimeout));
        Assert.Equal((TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500), 0.5, TimeSpan.FromSeconds(1), VoiceTranscriptCommits.Local, TimeSpan.FromSeconds(5), true),
            (voice.Turn.CompleteSilence, voice.Turn.IncompleteSilence, voice.Turn.CompleteThreshold, voice.Turn.TranscriptWait, voice.Turn.Commits, voice.Turn.CommitTimeout, voice.Turn.IgnoreBackchannels));
        Assert.Equal((true, 3, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)),
            (voice.Turn.Preemptive.Enabled, voice.Turn.Preemptive.MaxAttempts, voice.Turn.Preemptive.MaxSpeechDuration, voice.Turn.Preemptive.Timeout));
        Assert.Equal((VoiceTextChunking.Sentence, VoiceTranscriptTiming.Spoken, 360, true),
            (voice.Output.Chunking, voice.Output.TranscriptTiming, voice.Output.MaxChunkCharacters, voice.Output.StripMarkdown));
        Assert.Equal((false, false), (voice.Recording.CallAudio, voice.Recording.ReplyAudio));
        Assert.Equal(UploadedAudioHandling.Transcribe, voice.Uploads.Handling);
        Assert.Empty(voice.Validate("Voice"));
        Assert.Equal(new VoiceSettings(), HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "voice": {} }""")!.Voice);
    }

    [Fact]
    public void Validate_KeepsTheFormerText_ForTheRelationsBetweenSettings()
    {
        var errors = new VoiceSettings
        {
            BargeIn = new VoiceBargeInSettings { FalseInterruptionTimeout = TimeSpan.Zero },
            Turn = new VoiceTurnSettings { CompleteSilence = TimeSpan.FromSeconds(2), IncompleteSilence = TimeSpan.FromSeconds(1) }
        }.Validate("Voice").ToArray();

        Assert.Equal(new[]
        {
            "Voice.BargeIn.FalseInterruptionTimeout must be positive when BargeIn.ResumeAfterFalseInterruption is true.",
            "Voice.Turn.IncompleteSilence must be at least Turn.CompleteSilence."
        }, errors.OrderBy(static error => error, StringComparer.Ordinal).ToArray());
    }

    // --- every run-settable member over the definition ----------------------------------------------------------------------------

    public static TheoryData<string, string> RunSettableLeaves() => new()
    {
        { "enabled", "true" }, { "approvals", "\"off\"" }, { "readAloud", "\"always\"" },
        { "bargeIn.enabled", "true" }, { "bargeIn.minSpeech", "\"00:00:00.2000000\"" }, { "bargeIn.minWords", "5" },
        { "bargeIn.resumeAfterFalseInterruption", "true" }, { "bargeIn.falseInterruptionTimeout", "\"00:00:04\"" },
        { "turn.completeSilence", "\"00:00:00.5000000\"" }, { "turn.incompleteSilence", "\"00:00:03\"" }, { "turn.completeThreshold", "0.8" },
        { "turn.transcriptWait", "\"00:00:03\"" }, { "turn.commits", "\"local\"" }, { "turn.commitTimeout", "\"00:00:09\"" }, { "turn.ignoreBackchannels", "true" },
        { "turn.preemptive.enabled", "true" }, { "turn.preemptive.maxAttempts", "5" }, { "turn.preemptive.maxSpeechDuration", "\"00:00:12\"" },
        { "turn.preemptive.timeout", "\"00:00:07\"" },
        { "output.chunking", "\"sentence\"" }, { "output.transcriptTiming", "\"spoken\"" }, { "output.maxChunkCharacters", "100" }, { "output.stripMarkdown", "true" },
        { "recording.callAudio", "false" }, { "recording.replyAudio", "false" },
        { "uploads.handling", "\"sendToModel\"" },
    };

    [Theory]
    [MemberData(nameof(RunSettableLeaves))]
    public void Run_ChangesExactlyTheMemberItSets_AndEverythingElseKeepsTheAgentsValue(string path, string value)
    {
        var agent = Agent();
        var segments = path.Split('.');
        var runJson = value;
        for (var i = segments.Length - 1; i >= 0; i--) runJson = $"{{ \"{segments[i]}\": {runJson} }}";

        var effective = VoiceSettings.Resolve(agent, Run(runJson));

        var expected = Json(agent.Voice!);
        var cursor = expected;
        for (var i = 0; i < segments.Length - 1; i++) cursor = cursor[segments[i]]!;
        cursor[segments[^1]] = JsonNode.Parse(value);
        Assert.True(JsonNode.DeepEquals(expected, Json(effective)), $"{path}: expected {expected.ToJsonString()} but got {Json(effective).ToJsonString()}");
        Assert.NotEqual(agent.Voice, effective);
    }

    [Fact]
    public void Run_ChangingOneMemberOfAGroup_DoesNotReplaceTheGroup()
    {
        var effective = VoiceSettings.Resolve(Agent(), Run("""{ "turn": { "completeSilence": "00:00:00.5000000" } }"""));

        Assert.Equal(TimeSpan.FromMilliseconds(500), effective.Turn.CompleteSilence);
        Assert.Equal(TimeSpan.FromSeconds(2), effective.Turn.IncompleteSilence);
        Assert.Equal(VoiceTranscriptCommits.Provider, effective.Turn.Commits);
        Assert.False(effective.Turn.Preemptive.Enabled);
        Assert.Equal(2, effective.Turn.Preemptive.MaxAttempts);
        Assert.Equal("Hello.", effective.Greeting);
    }

    [Fact]
    public void Run_WithNoVoice_ReturnsTheAgentsSettings_AndAnAgentWithNoneGetsTheDefaults()
    {
        var agent = Agent();
        Assert.Same(agent.Voice, VoiceSettings.Resolve(agent, null));
        Assert.Same(agent.Voice, VoiceSettings.Resolve(agent, new AgentRunConfig()));
        Assert.Equal(new VoiceSettings(), VoiceSettings.Resolve(null, null));
        Assert.Equal(ReadAloudMode.Always, VoiceSettings.Resolve(new AgentConfig(), new AgentRunConfig { Voice = new VoiceSettings { ReadAloud = ReadAloudMode.Always } }).ReadAloud);
    }

    [Theory]
    [InlineData("""{ "greeting": "Hi" }""", "run.voice.greeting")]
    [InlineData("""{ "greetingRedialWindow": "00:00:01" }""", "run.voice.greetingRedialWindow")]
    [InlineData("""{ "approvalTimeout": "00:00:01" }""", "run.voice.approvalTimeout")]
    public void Run_RefusesTheDefinitionOnlyMembers_WithTheirPath(string voice, string path)
    {
        var run = new AgentRunConfig { Voice = JsonSerializer.Deserialize<VoiceSettings>(voice, HPDJsonContext.Default.Options)! };
        var error = Fails(() => AgentRunConfigSnapshot.Capture(run, null));
        Assert.Equal(("override_not_overridable", path), (error.Code, error.Path));
        Assert.Equal(path, Fails(() => VoiceSettings.Resolve(new AgentConfig(), run)).Path);
    }

    [Fact]
    public void Run_ARelationBetweenTwoSettings_IsCheckedAgainstTheAgentThatSuppliesTheOther()
    {
        var agent = Agent();   // completeSilence 400 ms, incompleteSilence 2 s
        // On its own the layer is valid: it sets one of the two; against this agent the pair holds.
        var fine = VoiceSettings.Resolve(agent, Run("""{ "turn": { "incompleteSilence": "00:00:01" } }"""));
        Assert.Equal(TimeSpan.FromSeconds(1), fine.Turn.IncompleteSilence);
        Assert.NotNull(AgentRunConfigSnapshot.Capture(Run("""{ "turn": { "completeSilence": "00:00:05" } }"""), null));

        var broken = Assert.Throws<InvalidOperationException>(() => VoiceSettings.Resolve(agent, Run("""{ "turn": { "completeSilence": "00:00:05" } }""")));
        Assert.Contains("Voice.Turn.IncompleteSilence must be at least Turn.CompleteSilence.", broken.Message, StringComparison.Ordinal);
        // A layer that sets both and breaks the rule is refused on its own.
        var both = Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(
            Run("""{ "turn": { "completeSilence": "00:00:05", "incompleteSilence": "00:00:01" } }"""), null));
        Assert.Contains("Voice.Turn.IncompleteSilence must be at least Turn.CompleteSilence.", both.Message, StringComparison.Ordinal);
    }

    // --- resets ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Reset_ReturnsAMemberToTheAgentsValue_AtAnyDepth()
    {
        var agent = Agent();
        var run = Run("""{ "readAloud": "always", "turn": { "completeSilence": "00:00:00.5000000" } }""");
        Assert.Equal(ReadAloudMode.Always, VoiceSettings.Resolve(agent, run).ReadAloud);

        var reset = new AgentRunConfig { Resets = R("/voice/readAloud", "/voice/turn/completeSilence", "/voice/turn/preemptive/maxAttempts") };
        Assert.True(JsonNode.DeepEquals(Json(agent.Voice!), Json(VoiceSettings.Resolve(agent, reset))));

        // A reset undoes what a lower layer set, keeping the lower layer's other members.
        var layered = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/voice/turn/completeSilence") });
        var effective = VoiceSettings.Resolve(agent, layered);
        Assert.Equal(ReadAloudMode.Always, effective.ReadAloud);
        Assert.Equal(TimeSpan.FromMilliseconds(400), effective.Turn.CompleteSilence);
        Assert.Equal(new[] { "/voice/turn/completeSilence" }, layered.Resets!);
        Assert.False(Settings.IsSet(layered.Voice!.Turn, "completeSilence"));
        Assert.Equal(ReadAloudMode.Always, layered.Voice.ReadAloud);
    }

    [Fact]
    public void Reset_AWholeGroup_ReturnsItToTheAgentsValue()
    {
        var agent = Agent();
        var run = Run("""{ "turn": { "completeSilence": "00:00:00.5000000", "commits": "local", "preemptive": { "maxAttempts": 9 } }, "output": { "chunking": "sentence" } }""");
        var layered = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/voice/turn") });

        var effective = VoiceSettings.Resolve(agent, layered);

        Assert.Equal(agent.Voice!.Turn, effective.Turn);
        Assert.Equal(VoiceTextChunking.Sentence, effective.Output.Chunking);       // another group is untouched
        Assert.False(Settings.IsSet(layered.Voice!, "turn"));
        Assert.Equal(new[] { "/voice/turn" }, layered.Resets!);

        var preemptive = VoiceSettings.Resolve(agent, AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/voice/turn/preemptive") }));
        Assert.Equal(agent.Voice.Turn.Preemptive, preemptive.Turn.Preemptive);
        Assert.Equal(VoiceTranscriptCommits.Local, preemptive.Turn.Commits);
    }

    [Fact]
    public void Reset_ALaterValueInAGroup_ExpandsAnEarlierGroupResetIntoItsMembers()
    {
        var below = Run("""{ "turn": { "completeSilence": "00:00:00.5000000", "commits": "local" } }""");
        var layered = AgentRunConfig.Layer(below, new AgentRunConfig { Resets = R("/voice/turn") }, Run("""{ "turn": { "commitTimeout": "00:00:09" } }"""));

        Assert.DoesNotContain("/voice/turn", layered.Resets!);
        Assert.Contains("/voice/turn/completeSilence", layered.Resets!);
        Assert.DoesNotContain("/voice/turn/commitTimeout", layered.Resets!);
        var effective = VoiceSettings.Resolve(Agent(), layered);
        Assert.Equal(TimeSpan.FromMilliseconds(400), effective.Turn.CompleteSilence);   // the earlier value was undone by the group reset
        Assert.Equal(VoiceTranscriptCommits.Provider, effective.Turn.Commits);
        Assert.Equal(TimeSpan.FromSeconds(9), effective.Turn.CommitTimeout);
    }

    [Theory]
    [InlineData("/voice/greeting", "override_not_overridable", "run.voice.greeting")]
    [InlineData("/voice/approvalTimeout", "override_not_overridable", "run.voice.approvalTimeout")]
    [InlineData("/voice/turn/bogus", "override_reset_unknown", "run.resets")]
    [InlineData("/voice/turn/preemptive/maxAttempts/x", "override_reset_unknown", "run.resets")]
    [InlineData("/voice", "override_reset_invalid", "run.resets")]
    [InlineData("/voice/turn/", "override_reset_invalid", "run.resets")]
    public void Reset_Errors_NameTheFullPath(string pointer, string code, string path)
    {
        var error = Fails(() => VoiceSettings.Resolve(Agent(), new AgentRunConfig { Resets = R(pointer) }));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Fact]
    public void Reset_AndASetOfTheSameMemberInOneRun_Conflict()
    {
        var error = Fails(() => VoiceSettings.Resolve(Agent(), new AgentRunConfig
        {
            Voice = new VoiceSettings { Turn = new VoiceTurnSettings { CompleteSilence = TimeSpan.FromSeconds(1) } },
            Resets = R("/voice/turn/completeSilence")
        }));
        Assert.Equal(("override_reset_conflict", "run.voice.turn.completeSilence"), (error.Code, error.Path));
        Assert.Equal("run.voice.turn", Fails(() => VoiceSettings.Resolve(Agent(), new AgentRunConfig
        {
            Voice = new VoiceSettings { Turn = new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Local } },
            Resets = R("/voice/turn")
        })).Path);
        Assert.Equal("override_reset_unknown", Fails(() => AgentRunConfigSnapshot.Capture(new AgentRunConfig { Resets = R("/voices/turn") }, null)).Code);
        Assert.Equal("override_reset_unknown", Fails(() => AgentRunConfigSnapshot.Capture(new AgentRunConfig { Resets = R("/voice/turn/nope") }, null)).Code);
    }

    // --- sub-agent run configs -------------------------------------------------------------------------------------------------------

    [Fact]
    public void SubAgentRunConfigs_Merge_LayerVoiceMemberWise_AndComposeItsResets()
    {
        var shared = new SubAgentRunConfig { Voice = Run("""{ "readAloud": "always", "turn": { "completeSilence": "00:00:00.5000000", "commits": "local" } }""").Voice };
        var exact = new SubAgentRunConfig
        {
            Voice = Run("""{ "turn": { "incompleteSilence": "00:00:03" } }""").Voice,
            Resets = R("/voice/turn/commits")
        };

        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);

        Assert.Equal(ReadAloudMode.Always, merged.Voice!.ReadAloud);
        Assert.Equal(TimeSpan.FromMilliseconds(500), merged.Voice.Turn.CompleteSilence);
        Assert.Equal(TimeSpan.FromSeconds(3), merged.Voice.Turn.IncompleteSilence);
        Assert.False(Settings.IsSet(merged.Voice.Turn, "commits"));
        Assert.Equal(new[] { "/voice/turn/commits" }, merged.Resets!);
        Assert.Equal(VoiceTranscriptCommits.Provider, VoiceSettings.Resolve(Agent(), merged).Turn.Commits);
    }

    // --- strict JSON and documents ---------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "greting": "Hi" }""", "override_unknown_member", "voice.greting")]
    [InlineData("""{ "turn": { "bogus": 1 } }""", "override_unknown_member", "voice.turn.bogus")]
    [InlineData("""{ "turn": { "preemptive": { "bogus": 1 } } }""", "override_unknown_member", "voice.turn.preemptive.bogus")]
    [InlineData("""{ "turn": { "commits": "sometimes" } }""", "override_invalid_value", "voice.turn.commits")]
    [InlineData("""{ "turn": { "completeSilence": 5 } }""", "override_invalid_value", "voice.turn.completeSilence")]
    [InlineData("""{ "bargeIn": { "minWords": "2" } }""", "override_invalid_value", "voice.bargeIn.minWords")]
    [InlineData("""{ "turn": null }""", "override_null_not_allowed", "voice.turn")]
    [InlineData("""{ "enabled": null }""", "override_null_not_allowed", "voice.enabled")]
    [InlineData("""{ "output": { "chunking": 1 } }""", "override_invalid_value", "voice.output.chunking")]
    public void Json_RefusesWithTheFullPath(string voice, string code, string path)
    {
        var error = Fails(() => HpdAgentConfigSerializer.Deserialize($$"""{ "name": "a", "voice": {{voice}} }"""));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Theory]
    [InlineData("""{ "greeting": "Hi" }""", "voice.greeting")]
    [InlineData("""{ "approvalTimeout": "00:00:09" }""", "voice.approvalTimeout")]
    public void Json_ARunRefusesTheDefinitionOnlyMembers_WhenItIsRead(string voice, string path)
    {
        var error = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "voice": {{voice}} }"""));
        Assert.Equal(("override_not_overridable", path), (error.Code, error.Path));
    }

    [Fact]
    public void Documents_RoundTripTheFullSection_InJsonAndYaml_WithPresence()
    {
        var config = Agent();
        foreach (var format in new[] { HpdConfigFormat.Json, HpdConfigFormat.Yaml })
        {
            var restored = HpdAgentConfigSerializer.Deserialize(HpdAgentConfigSerializer.Serialize(config, format), format)!;
            Assert.Equal(config.Voice, restored.Voice);
            Assert.True(JsonNode.DeepEquals(Json(config.Voice!), Json(restored.Voice!)));
        }
        // Only the members that were set are written; an explicit null (the greeting) survives.
        var sparse = new AgentConfig { Name = "a", Voice = new VoiceSettings { Greeting = null, Turn = new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Provider } } };
        var json = HpdAgentConfigSerializer.Serialize(sparse);
        Assert.Contains("\"greeting\": null", json.Replace("\":null", "\": null"), StringComparison.Ordinal);
        Assert.DoesNotContain("approvals", json, StringComparison.Ordinal);
        Assert.DoesNotContain("bargeIn", json, StringComparison.Ordinal);
        var back = HpdAgentConfigSerializer.Deserialize(json)!.Voice!;
        Assert.Equal(sparse.Voice, back);
        Assert.True(Settings.IsSet(back, "greeting"));
        Assert.False(Settings.IsSet(back, "approvals"));
        Assert.True(Settings.IsSet(back.Turn, "commits"));

        var run = new AgentRunConfig { Voice = new VoiceSettings { Turn = new VoiceTurnSettings { Preemptive = new VoicePreemptiveSettings { MaxAttempts = 1 } } }, Resets = R("/voice/turn/commits") };
        var runJson = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("maxAttempts", runJson, StringComparison.Ordinal);
        var runBack = HpdAgentConfigSerializer.DeserializeRunConfig(runJson)!;
        Assert.Equal(run.Voice, runBack.Voice);
        Assert.Equal(run.Resets, runBack.Resets);
    }

    [Fact]
    public void Wire_WritesEnumsByNameAndDurationsAsText()
    {
        var voice = new VoiceSettings { Approvals = VoiceApprovals.Off, GreetingRedialWindow = TimeSpan.FromSeconds(90), Turn = new VoiceTurnSettings { CompleteSilence = TimeSpan.FromMilliseconds(250) } };
        Assert.Equal("""{"greetingRedialWindow":"00:01:30","approvals":"off","turn":{"completeSilence":"00:00:00.2500000"}}""", Settings.ToJson(voice).GetRawText());
    }

    [Fact]
    public void Schema_NestsTheGroups_WithRunFlagsAndRules()
    {
        var schema = Settings.JsonSchema<VoiceSettings>();
        var properties = schema["properties"]!;
        Assert.False(properties["greeting"]!["x-runSettable"]!.GetValue<bool>());
        Assert.True(properties["readAloud"]!["x-runSettable"]!.GetValue<bool>());
        Assert.Equal("replace", properties["readAloud"]!["x-combine"]!.GetValue<string>());
        var turn = properties["turn"]!;
        Assert.True(turn["x-runSettable"]!.GetValue<bool>());
        Assert.Equal("duration", turn["properties"]!["completeSilence"]!["format"]!.GetValue<string>());
        Assert.True(turn["properties"]!["preemptive"]!["properties"]!["maxAttempts"]!["x-runSettable"]!.GetValue<bool>());
        Assert.Equal(new[] { "off", "speech", "speechOrDtmf" }, properties["approvals"]!["enum"]!.AsArray().Select(static node => node!.GetValue<string>()).ToArray());
    }
}
