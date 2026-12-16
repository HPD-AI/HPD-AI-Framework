using System.Collections.Immutable;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The top-level <c>resets</c> of a run configuration: RFC 6901 pointers relative to the overrides root, validated when read,
/// kept through layering, and applied by returning the member to the definition's value.
/// </summary>
public sealed class RunConfigResetsTests
{
    private static AgentRunConfig Read(string json) => HpdAgentConfigSerializer.DeserializeRunConfig(json)!;

    private static AgentRunConfigurationException Refused(string json)
        => Assert.Throws<AgentRunConfigurationException>(() => Read(json));

    private static AgentRunConfig Voice(ReadAloudMode mode, params string[] resets)
        => new() { Voice = new VoiceConfigOverrides { ReadAloud = mode }, Resets = [.. resets] };

    [Fact]
    public void ValidResets_AreReadAndWrittenBack()
    {
        var run = Read("""{ "resets": ["/compaction", "/clients/chat", "/allowUserQuestions"] }""");

        Assert.Equal(["/compaction", "/clients/chat", "/allowUserQuestions"], run.Resets.ToArray());
        var written = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("\"resets\"", written, StringComparison.Ordinal);
        Assert.Equal(run.Resets.ToArray(), Read(written).Resets.ToArray());
        Assert.DoesNotContain("resets", HpdAgentConfigSerializer.Serialize(new AgentRunConfig()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "resets": [""] }""", "override_reset_invalid")]
    [InlineData("""{ "resets": ["compaction"] }""", "override_reset_invalid")]
    [InlineData("""{ "resets": ["/nonsense"] }""", "override_reset_unknown")]
    [InlineData("""{ "resets": ["/Compaction"] }""", "override_reset_unknown")]
    [InlineData("""{ "resets": ["/voice/nonsense"] }""", "override_reset_unknown")]
    [InlineData("""{ "resets": ["/clients/nonsense"] }""", "override_reset_unknown")]
    [InlineData("""{ "resets": ["/allowUserQuestions/deeper"] }""", "override_reset_unknown")]
    [InlineData("""{ "resets": ["/harnesses"] }""", "override_reset_not_overridable")]
    [InlineData("""{ "resets": ["/middlewares"] }""", "override_reset_not_overridable")]
    [InlineData("""{ "resets": ["/resets"] }""", "override_reset_not_overridable")]
    [InlineData("""{ "compaction": { "automatic": null }, "resets": ["/compaction/automatic"] }""", "override_reset_conflict")]
    [InlineData("""{ "voice": { "readAloud": "off" }, "resets": ["/voice"] }""", "override_reset_conflict")]
    [InlineData("""{ "allowUserQuestions": true, "resets": ["/allowUserQuestions"] }""", "override_reset_conflict")]
    [InlineData("""{ "resets": ["/clients", "/clients/chat"] }""", "override_reset_conflict")]
    public void BadResets_AreRefusedWhenRead(string json, string code)
    {
        // The reset-and-value conflict of a nested pointer is found when the layer is captured, the rest when it is read.
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
        {
            var run = Read(json);
            AgentRunConfig.Layer(run);
        });

        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void TheRootPointer_IsRefused_NamingTheMember()
    {
        var error = Refused("""{ "resets": [""] }""");

        Assert.Equal("override_reset_invalid", error.Code);
        Assert.Contains("root pointer", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASubAgentEntry_AcceptsItsOwnMembers_AndTheWorkflowEntryDoesNot()
    {
        var subAgent = HpdAgentConfigSerializer.DeserializeSubAgentRunConfig("""{ "resets": ["/handoffCompaction", "/compaction"] }""");

        Assert.Equal(["/handoffCompaction", "/compaction"], subAgent!.Resets.ToArray());
        Assert.Equal("override_reset_unknown", Refused("""{ "resets": ["/handoffCompaction"] }""").Code);
    }

    [Fact]
    public void Layer_DropsWhatBeneathGave_AndKeepsTheReset()
    {
        var layered = AgentRunConfig.Layer(Voice(ReadAloudMode.Always), new AgentRunConfig { Resets = ["/voice"] });

        Assert.Null(layered.Voice);
        Assert.Equal(["/voice"], layered.Resets.ToArray());
    }

    [Fact]
    public void Layer_KeepsAValueAHigherLayerGivesAfterTheReset_AndStillUndoesWhatLiesBeneath()
    {
        var a = Voice(ReadAloudMode.Always);
        var b = new AgentRunConfig { Resets = ["/voice"] };
        var c = Voice(ReadAloudMode.Off);

        var bc = AgentRunConfig.Layer(b, c);
        var left = AgentRunConfig.Layer(AgentRunConfig.Layer(a, b), c);
        var right = AgentRunConfig.Layer(a, bc);

        Assert.Equal(["/voice"], bc.Resets.ToArray());
        Assert.Equal(ReadAloudMode.Off, bc.Voice!.ReadAloud.Value);
        Assert.Equal(ReadAloudMode.Off, left.Voice!.ReadAloud.Value);
        Assert.Equal(ReadAloudMode.Off, right.Voice!.ReadAloud.Value);
        Assert.Equal(left.Resets.ToArray(), right.Resets.ToArray());
    }

    [Fact]
    public void Layer_ResetsAMemberOfAClientFamily_ToTheDefinition()
    {
        var lower = new AgentRunConfig { Clients = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Temperature = 0.2 } } };
        var higher = new AgentRunConfig { Resets = ["/clients/chat"] };

        var layered = AgentRunConfig.Layer(lower, higher);

        Assert.Null(layered.Clients.GetFamilyConfig(ProviderClientFamily.Chat));
        Assert.Contains("/clients/chat", layered.Resets);
    }

    [Fact]
    public void Layer_ResetsAScalar()
    {
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { AllowUserQuestions = true },
            new AgentRunConfig { Resets = ["/allowUserQuestions"] });

        Assert.Null(layered.AllowUserQuestions);
    }

    [Fact]
    public void AReset_RestoresTheDefinitionsValue_NotTheLibraryDefault()
    {
        var definition = new VoiceConfig { ReadAloud = ReadAloudMode.WhenInputWasAudio };
        var layered = AgentRunConfig.Layer(Voice(ReadAloudMode.Off), new AgentRunConfig { Resets = ["/voice"] });

        var effective = layered.Voice is { } voice ? voice.Apply(definition) : definition;

        Assert.Equal(ReadAloudMode.WhenInputWasAudio, effective.ReadAloud);
    }

    [Fact]
    public void AResetThatWouldLoosenSecurity_IsRefused()
    {
        var lower = new AgentRunConfig { Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.ReviewProtectedActions } };

        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            AgentRunConfig.Layer(lower, new AgentRunConfig { Resets = ["/security"] }));

        Assert.Equal("override_narrow_violation", error.Code);
    }

    [Fact]
    public void ASubAgentsExactEntry_ResetsWhatTheSharedEntryGave()
    {
        var shared = new SubAgentRunConfig
        {
            Voice = new VoiceConfigOverrides { ReadAloud = ReadAloudMode.Always },
            AllowUserQuestions = true
        };
        var exact = new SubAgentRunConfig { Resets = ["/voice", "/allowUserQuestions", "/handoffCompaction"] };

        var child = SubAgentRunConfigurations.Layer(shared, exact, composition: null);

        Assert.Null(child.Voice);
        Assert.Null(child.AllowUserQuestions);
        Assert.Contains("/voice", child.Resets);
    }
}
