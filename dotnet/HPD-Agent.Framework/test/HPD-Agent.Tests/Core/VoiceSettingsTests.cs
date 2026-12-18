using System.Text.Json;
using HPD.Agent.Serialization;
using HPD.Agent.Validation;

namespace HPD.Agent.Tests.Core;

/// <summary>How voice behaviour is written, read, layered and checked.</summary>
public sealed class VoiceSettingsTests
{
    [Fact]
    public void Voice_IsUnsetByDefault_AndHasItsDefaultsWhenAdded()
    {
        Assert.Null(new AgentConfig().Voice);
        Assert.Null(new AgentRunConfig().Voice);

        var voice = new AgentConfig().WithVoice().Voice!;

        Assert.True(voice.Enabled);
        Assert.Null(voice.Greeting);
        Assert.Equal(VoiceApprovals.SpeechOrDtmf, voice.Approvals);
        Assert.Equal(ReadAloudMode.Off, voice.ReadAloud);
        Assert.True(voice.BargeIn.Enabled);
        Assert.Equal(VoiceTextChunking.Sentence, voice.Output.Chunking);
        Assert.False(voice.Recording.CallAudio);
    }

    [Fact]
    public void TurnAndBargeIn_DefaultToTheReferenceTimings()
    {
        var voice = new AgentConfig().WithVoice().Voice!;

        Assert.Equal(TimeSpan.FromSeconds(1), voice.Turn.TranscriptWait);
        Assert.Equal(VoiceTranscriptCommits.Local, voice.Turn.Commits);
        Assert.Equal(TimeSpan.FromSeconds(5), voice.Turn.CommitTimeout);
        Assert.Equal(0, voice.BargeIn.MinWords);
        Assert.True(voice.BargeIn.ResumeAfterFalseInterruption);
        Assert.Equal(TimeSpan.FromSeconds(2), voice.BargeIn.FalseInterruptionTimeout);
        Assert.True(voice.Turn.Preemptive.Enabled);
        Assert.Equal(3, voice.Turn.Preemptive.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(10), voice.Turn.Preemptive.MaxSpeechDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), voice.Turn.Preemptive.Timeout);
        Assert.Equal(VoiceTranscriptTiming.Spoken, voice.Output.TranscriptTiming);
    }

    [Fact]
    public void Json_RoundTripsThePreemptiveSettings_AndAPartialSectionKeepsTheRestsDefaults()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            Turn = new VoiceTurnSettings
            {
                Preemptive = new VoicePreemptiveSettings { Enabled = false, MaxAttempts = 2, MaxSpeechDuration = TimeSpan.FromSeconds(4) }
            }
        });

        var json = HpdAgentConfigSerializer.Serialize(config);
        Assert.Contains("\"preemptive\"", json, StringComparison.Ordinal);
        Assert.Contains("\"maxSpeechDuration\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Voice, HpdAgentConfigSerializer.Deserialize(json)!.Voice);

        var timing = HpdAgentConfigSerializer.Serialize(new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            Output = new VoiceOutputSettings { TranscriptTiming = VoiceTranscriptTiming.Generated }
        }));
        Assert.Contains("\"transcriptTiming\": \"generated\"", timing.Replace("\":\"", "\": \""), StringComparison.Ordinal);
        Assert.Equal(VoiceTranscriptTiming.Generated, HpdAgentConfigSerializer.Deserialize(timing)!.Voice!.Output.TranscriptTiming);

        var partial = HpdAgentConfigSerializer.Deserialize(
            """{ "name": "a", "voice": { "turn": { "preemptive": { "maxAttempts": 1 } } } }""")!;
        Assert.Equal(new VoicePreemptiveSettings { MaxAttempts = 1 }, partial.Voice!.Turn.Preemptive);
    }

    [Fact]
    public void Json_RoundTripsTheTranscriptWaitAndBargeInSettings()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            BargeIn = new VoiceBargeInSettings
            {
                MinWords = 2,
                ResumeAfterFalseInterruption = false,
                FalseInterruptionTimeout = TimeSpan.FromMilliseconds(1500)
            },
            Turn = new VoiceTurnSettings { TranscriptWait = TimeSpan.FromMilliseconds(800) }
        });

        var json = HpdAgentConfigSerializer.Serialize(config);
        var read = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Contains("\"minWords\"", json, StringComparison.Ordinal);
        Assert.Contains("\"resumeAfterFalseInterruption\"", json, StringComparison.Ordinal);
        Assert.Contains("\"falseInterruptionTimeout\"", json, StringComparison.Ordinal);
        Assert.Contains("\"transcriptWait\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Voice, read.Voice);
    }

    [Fact]
    public void WithVoice_ChangesTheCurrentSettings()
    {
        var config = new AgentConfig()
            .WithVoice(v => v with { Greeting = "Hi." })
            .WithVoice(v => v with { ReadAloud = ReadAloudMode.Always });

        Assert.Equal("Hi.", config.Voice!.Greeting);
        Assert.Equal(ReadAloudMode.Always, config.Voice.ReadAloud);
        Assert.Throws<InvalidOperationException>(() => new AgentConfig().WithVoice(_ => null!));
    }

    [Fact]
    public void Json_RoundTripsTheAgentSection_WithNamedEnums()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            Greeting = "Hi, this is Acme.",
            Approvals = VoiceApprovals.Speech,
            ReadAloud = ReadAloudMode.WhenInputWasAudio,
            BargeIn = new VoiceBargeInSettings { MinSpeech = TimeSpan.FromMilliseconds(450) },
            Turn = new VoiceTurnSettings { CompleteThreshold = 0.7 },
            Output = new VoiceOutputSettings { Chunking = VoiceTextChunking.Phrase },
            Recording = new VoiceRecordingSettings { CallAudio = true }
        });

        var json = HpdAgentConfigSerializer.Serialize(config);
        var read = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Contains("\"voice\"", json, StringComparison.Ordinal);
        Assert.Contains("\"whenInputWasAudio\"", json, StringComparison.Ordinal);
        Assert.Contains("\"phrase\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Voice, read.Voice);
    }

    [Fact]
    public void Json_RoundTripsTheRunOverride_AndOmitsWhatIsUnset()
    {
        var run = new AgentRunConfig { Voice = new VoiceSettings { ReadAloud = ReadAloudMode.Always } };

        var json = HpdAgentConfigSerializer.Serialize(run);
        var read = HpdAgentConfigSerializer.DeserializeRunConfig(json)!;

        Assert.Equal(run.Voice, read.Voice);
        Assert.DoesNotContain("approvals", json, StringComparison.Ordinal);
        Assert.DoesNotContain("voice", HpdAgentConfigSerializer.Serialize(new AgentRunConfig()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "name": "a", "voice": { "greting": "Hi" } }""")]
    [InlineData("""{ "name": "a", "voice": { "turn": { "silence": "00:00:01" } } }""")]
    [InlineData("""{ "name": "a", "voice": { "readAloud": 1 } }""")]
    [InlineData("""{ "name": "a", "voice": { "approvals": "sometimes" } }""")]
    public void Json_RefusesUnknownFieldsAndValues(string json)
    {
        // A settings record is read by its own strict reader, which reports the member's path (an AgentRunConfigurationException).
        Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.Deserialize(json));
    }

    [Theory]
    [InlineData("""{ "name": "a", "audio": { "enabled": true } }""")]
    [InlineData("""{ "name": "a", "audio": { "inputMode": "batchSpeechToText", "outputMode": "textToSpeech" } }""")]
    public void Json_RefusesTheRemovedAudioSection(string json)
    {
        // D8: the old audio section is gone with no mapping of its fields; it is an unknown field like any other.
        Assert.ThrowsAny<JsonException>(() => HpdAgentConfigSerializer.Deserialize(json));
    }

    [Fact]
    public void Json_RefusesAGreetingOnARun()
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            HpdAgentConfigSerializer.DeserializeRunConfig("""{ "voice": { "greeting": "Hi" } }"""));
        Assert.Equal("override_not_overridable", error.Code);
        Assert.Equal("voice.greeting", error.Path);
    }

    [Fact]
    public void RunOverride_LayersMemberByMember_AndAppliesToTheAgentSettings()
    {
        var lower = new AgentRunConfig { Voice = new VoiceSettings { ReadAloud = ReadAloudMode.Always, Enabled = false } };
        var higher = new AgentRunConfig { Voice = new VoiceSettings { Enabled = true, Approvals = VoiceApprovals.Off } };

        var layered = AgentRunConfig.Layer(lower, higher).Voice!;
        var effective = VoiceSettings.Resolve(new AgentConfig { Voice = new VoiceSettings { Greeting = "Hi." } }, new AgentRunConfig { Voice = layered });

        Assert.Equal(ReadAloudMode.Always, layered.ReadAloud);
        Assert.True(layered.Enabled);
        Assert.Equal(VoiceApprovals.Off, layered.Approvals);
        Assert.Equal("Hi.", effective.Greeting);
        Assert.Equal(ReadAloudMode.Always, effective.ReadAloud);
        Assert.Equal(VoiceApprovals.Off, effective.Approvals);
        Assert.Null(AgentRunConfig.Layer(new AgentRunConfig(), new AgentRunConfig()).Voice);
    }

    [Fact]
    public void Validator_AllowsAZeroFalseInterruptionTimeout_WhenResumeIsOff()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            BargeIn = new VoiceBargeInSettings
            {
                ResumeAfterFalseInterruption = false,
                FalseInterruptionTimeout = TimeSpan.Zero
            }
        });

        Assert.DoesNotContain(AgentConfigValidator.Validate(config), error => error.Contains("Voice", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_NamesEachBadVoiceSetting()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            Greeting = " ",
            BargeIn = new VoiceBargeInSettings { MinWords = -1, FalseInterruptionTimeout = TimeSpan.Zero },
            Turn = new VoiceTurnSettings
            {
                CompleteThreshold = 2,
                IncompleteSilence = TimeSpan.FromMilliseconds(100),
                TranscriptWait = TimeSpan.FromMilliseconds(-1),
                Commits = (VoiceTranscriptCommits)7,
                CommitTimeout = TimeSpan.Zero,
                Preemptive = new VoicePreemptiveSettings { MaxAttempts = 0, MaxSpeechDuration = TimeSpan.Zero, Timeout = TimeSpan.Zero }
            },
            Output = new VoiceOutputSettings { MaxChunkCharacters = 0 }
        });

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains(errors, error => error.Contains("Voice.Greeting", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.CompleteThreshold", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.IncompleteSilence", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.TranscriptWait", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.Commits", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.CommitTimeout", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.BargeIn.MinWords", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.BargeIn.FalseInterruptionTimeout", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Output.MaxChunkCharacters", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.Preemptive.MaxAttempts", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.Preemptive.MaxSpeechDuration", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.Turn.Preemptive.Timeout", StringComparison.Ordinal));
        Assert.DoesNotContain(
            AgentConfigValidator.Validate(new AgentConfig { Name = "a" }.WithVoice()),
            error => error.Contains("Voice", StringComparison.Ordinal));
    }

    [Fact]
    public void GreetingRedialWindowAndApprovalTimeout_HaveDefaults_RoundTrip_AndAreChecked()
    {
        var voice = new AgentConfig().WithVoice().Voice!;
        Assert.Equal(TimeSpan.FromMinutes(2), voice.GreetingRedialWindow);
        Assert.Equal(TimeSpan.FromSeconds(15), voice.ApprovalTimeout);

        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            GreetingRedialWindow = TimeSpan.FromSeconds(30),
            ApprovalTimeout = TimeSpan.FromSeconds(8)
        });
        var json = HpdAgentConfigSerializer.Serialize(config);
        var read = HpdAgentConfigSerializer.Deserialize(json)!.Voice!;

        Assert.Contains("\"greetingRedialWindow\"", json, StringComparison.Ordinal);
        Assert.Contains("\"approvalTimeout\"", json, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), read.GreetingRedialWindow);
        Assert.Equal(TimeSpan.FromSeconds(8), read.ApprovalTimeout);

        var bad = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            GreetingRedialWindow = TimeSpan.FromSeconds(-1),
            ApprovalTimeout = TimeSpan.Zero
        });
        var errors = AgentConfigValidator.Validate(bad);
        Assert.Contains(errors, error => error.Contains("Voice.GreetingRedialWindow", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("Voice.ApprovalTimeout", StringComparison.Ordinal));
        Assert.DoesNotContain(
            AgentConfigValidator.Validate(new AgentConfig { Name = "a" }.WithVoice(v => v with { GreetingRedialWindow = TimeSpan.Zero })),
            error => error.Contains("Voice", StringComparison.Ordinal));
    }

    [Fact]
    public void RunSnapshot_RefusesBadVoiceOverrides()
    {
        var run = new AgentRunConfig { Voice = new VoiceSettings { Turn = new VoiceTurnSettings { CompleteThreshold = -1 } } };

        var error = Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(run, null));
        Assert.Contains("Voice.Turn.CompleteThreshold", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_RoundTripsTheCommitSettings_WithANamedEnum()
    {
        var config = new AgentConfig { Name = "a" }.WithVoice(v => v with
        {
            Turn = new VoiceTurnSettings
            {
                Commits = VoiceTranscriptCommits.Provider,
                CommitTimeout = TimeSpan.FromSeconds(3)
            }
        });

        var json = HpdAgentConfigSerializer.Serialize(config);
        var read = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Matches("\"commits\":\\s*\"provider\"", json);
        Assert.Contains("\"commitTimeout\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Voice, read.Voice);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<VoiceTranscriptCommits>("1"));
    }

    [Fact]
    public void RunOverride_LayersTheTurnGroupMemberByMember_IncludingTheCommitSettings()
    {
        // A group is no longer replaced as a whole: the higher layer changes only the members it sets (059 nested settings).
        var run = Settings.Layer(
            new VoiceSettings { Turn = new VoiceTurnSettings { CommitTimeout = TimeSpan.FromSeconds(2) } },
            new VoiceSettings { Turn = new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Provider } });

        var effective = VoiceSettings.Resolve(new AgentConfig { Voice = new VoiceSettings() }, new AgentRunConfig { Voice = run });

        Assert.Equal(VoiceTranscriptCommits.Provider, effective.Turn.Commits);
        Assert.Equal(TimeSpan.FromSeconds(2), effective.Turn.CommitTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(300), effective.Turn.CompleteSilence);
        var error = Assert.Throws<InvalidOperationException>(() => AgentRunConfigSnapshot.Capture(
            new AgentRunConfig { Voice = new VoiceSettings { Turn = new VoiceTurnSettings { CommitTimeout = TimeSpan.Zero } } },
            null));
        Assert.Contains("Voice.Turn.CommitTimeout", error.Message, StringComparison.Ordinal);
    }
}
