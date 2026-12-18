using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Serialization;
using System.Text.Json;

namespace HPD.Agent.Tests.Serialization;

public sealed class AgentConfigSerializationTests
{
    private sealed class ProviderTestOptions : IProviderConfig
    {
        public int budget { get; set; }
        public bool enabled { get; set; }
    }

    [Fact]
    public void ReadFile_YamlExtension_LoadsAgentConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-config-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
        name: YAML Agent
        systemInstructions:
          text: Answer carefully.
        maxAgenticIterations: 4
        """);

        try
        {
            var config = HpdAgentConfigSerializer.ReadFile(path);

            config.Should().NotBeNull();
            config!.Name.Should().Be("YAML Agent");
            config.SystemInstructions.Text.Should().Be("Answer carefully.");
            config.MaxAgenticIterations.Should().Be(4);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Deserialize_CurrentProviderAndHarnessYaml_LoadsPortableDefinition()
    {
        var config = HpdAgentConfigSerializer.Deserialize(
            """
            clients:
              chat:
                provider:
                  key: openrouter
                modelName: deepseek/deepseek-v4-pro
                temperature: 0.1
                maxOutputTokens: 64
            toolHarnesses:
              - name: CodingHarness
              - name: ComputerHarness
            """,
            format: HpdConfigFormat.Yaml);

        config.Should().NotBeNull();
        config!.Clients.Chat.Should().NotBeNull();
        var chat = config.Clients.Chat!;
        chat.Provider!.Key.Should().Be("openrouter");
        chat.ModelName.Should().Be("deepseek/deepseek-v4-pro");
        chat.Temperature.Should().Be(0.1);
        chat.MaxOutputTokens.Should().Be(64);
        config.ToolHarnesses.Select(reference => reference.Name)
            .Should().Equal("CodingHarness", "ComputerHarness");
    }

    [Fact]
    public void ReadFileWithSource_YamlExtension_LoadsAgentConfigAndItsDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-builder-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
        name: Builder YAML Agent
        systemInstructions:
          text: Build from the obvious API.
        maxAgenticIterations: 3
        """);

        try
        {
            var loaded = HpdAgentConfigSerializer.ReadFileWithSource(path)!;

            loaded.Config.Name.Should().Be("Builder YAML Agent");
            loaded.Config.SystemInstructions.Text.Should().Be("Build from the obvious API.");
            loaded.Config.MaxAgenticIterations.Should().Be(3);
            loaded.SourceDirectory.Should().Be(Path.GetDirectoryName(Path.GetFullPath(path)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Serialize_YamlFormat_EmitsYaml()
    {
        var config = new AgentConfig
        {
            Name = "Exported Agent",
            SystemInstructions = "Export me."
        };

        var yaml = HpdAgentConfigSerializer.Serialize(config, HpdConfigFormat.Yaml);

        yaml.Should().Contain("name: Exported Agent");
        yaml.Should().Contain("text: Export me.");
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void CommunicationCapabilities_RoundTrip(HpdConfigFormat format)
    {
        var config = new AgentConfig
        {
            Name = "Communication Agent",
            EnableParentCommunication = true,
            AllowUserQuestions = true
        };

        var restored = HpdAgentConfigSerializer.Deserialize(
            HpdAgentConfigSerializer.Serialize(config, format),
            format);

        restored.Should().NotBeNull();
        restored!.EnableParentCommunication.Should().BeTrue();
        restored.AllowUserQuestions.Should().BeTrue();
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void ToolOutputs_RoundTripAllIndependentControls(HpdConfigFormat format)
    {
        var config = new AgentConfig
        {
            Name = "Content Agent",
            ToolOutputs = new ToolOutputSettings
            {
                Enabled = false,
                MaxInlineResultBytes = 4096,
                FailureMode = ToolOutputFailureMode.PreserveInline,
                ContentRetrievalEnabled = true,
                RetrievalLimits = new ContentRetrievalLimits
                {
                    MaxListResultsPerCall = 7,
                    MaxReadBytesPerCall = 2048,
                    MaxReadBytesPerTurn = 8192,
                    MaxReadCallsPerTurn = 3,
                    MaxListCallsPerTurn = 4
                }
            }
        };

        var restored = HpdAgentConfigSerializer.Deserialize(
            HpdAgentConfigSerializer.Serialize(config, format),
            format)!;

        restored.ToolOutputs.Enabled.Should().BeFalse();
        restored.ToolOutputs.MaxInlineResultBytes.Should().Be(4096);
        restored.ToolOutputs.FailureMode.Should().Be(ToolOutputFailureMode.PreserveInline);
        restored.ToolOutputs.ContentRetrievalEnabled.Should().BeTrue();
        restored.ToolOutputs.RetrievalLimits.MaxListResultsPerCall.Should().Be(7);
        restored.ToolOutputs.RetrievalLimits.MaxReadBytesPerCall.Should().Be(2048);
        restored.ToolOutputs.RetrievalLimits.MaxReadBytesPerTurn.Should().Be(8192);
        restored.ToolOutputs.RetrievalLimits.MaxReadCallsPerTurn.Should().Be(3);
        restored.ToolOutputs.RetrievalLimits.MaxListCallsPerTurn.Should().Be(4);
    }

    [Fact]
    public void Deserialize_RejectsUnknownAgentConfigProperties()
    {
        var json = """
        {
          "name": "Strict Agent",
          "systemInstructions": { "text": "No stale config." },
          "oldProvider": "openai"
        }
        """;

        var act = () => HpdAgentConfigSerializer.Deserialize(json);

        act.Should().Throw<JsonException>()
            .WithMessage("*oldProvider*");
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void Resilience_RetryPolicies_RoundTrip(HpdConfigFormat format)
    {
        var config = new AgentConfig
        {
            Name = "Retry Agent",
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    ModelRetries = new()
                    {
                        MaxRetries = 4,
                        RetryDelay = TimeSpan.FromMilliseconds(25)
                    },
                    FunctionRetries = new()
                    {
                        MaxRetries = 2,
                        RetryDelay = TimeSpan.FromMilliseconds(50),
                        Exclude = new()
                        {
                            Harnesses = ["ComputerHarness"],
                            Functions = ["SendPayment"],
                            Actions =
                            [
                                new ActionRetryExclusion
                                {
                                    Function = "Files",
                                    Action = "delete"
                                }
                            ]
                        }
                    }
                }
            }
        };

        var serialized = HpdAgentConfigSerializer.Serialize(config, format);
        var restored = HpdAgentConfigSerializer.Deserialize(serialized, format);

        restored.Should().NotBeNull();
        restored!.Resilience.Should().NotBeNull();
        restored.Resilience!.Retry.Should().NotBeNull();
        restored.Resilience.Retry!.ModelRetries.MaxRetries.Should().Be(4);
        restored.Resilience.Retry.FunctionRetries.MaxRetries.Should().Be(2);
        restored.Resilience.Retry.FunctionRetries.Exclude.Harnesses.Should()
            .BeEquivalentTo("ComputerHarness");
        restored.Resilience.Retry.FunctionRetries.Exclude.Functions.Should()
            .BeEquivalentTo("SendPayment");
        restored.Resilience.Retry.FunctionRetries.Exclude.Actions.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new ActionRetryExclusion
            {
                Function = "Files",
                Action = "delete"
            });
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void Deserialize_RejectsRetiredCombinedRetryConfiguration(HpdConfigFormat format)
    {
        var text = format == HpdConfigFormat.Json
            ? """
              {
                "name": "Legacy Retry Agent",
                "errorHandling": {
                  "maxRetries": 3
                }
              }
              """
            : """
              name: Legacy Retry Agent
              errorHandling:
                maxRetries: 3
              """;

        var act = () => HpdAgentConfigSerializer.Deserialize(text, format);

        act.Should().Throw<JsonException>()
            .WithMessage("*maxRetries*");
    }

    [Fact]
    public void Deserialize_RejectsStringNumbers()
    {
        var json = """
        {
          "name": "Strict Agent",
          "maxAgenticIterations": "4"
        }
        """;

        var act = () => HpdAgentConfigSerializer.Deserialize(json);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Deserialize_ProviderPayloadWithoutComposition_FailsExplicitly()
    {
        var json = """
        {
          "clients": {
            "chat": {
              "providerKey": "openai",
              "providerOptions": { "serviceTier": "auto" }
            }
          }
        }
        """;

        var exception = Assert.Throws<AgentRunConfigurationException>(
            () => HpdAgentConfigSerializer.Deserialize(json));

        exception.Code.Should().Be("ProviderCompositionNotInstalled");
        exception.Path.Should().Be("clients.chat");
    }

    [Fact]
    public void ProviderConfig_IsStoredAsTypedPayload()
    {
        var config = new ChatClientSettings
        {
            Provider = new HPD.Agent.Providers.ProviderReference { Key = "provider-options" },
            ProviderConfig = new ProviderTestOptions { budget = 512, enabled = true }
        };

        var options = config.ProviderConfig as ProviderTestOptions;

        options.Should().NotBeNull();
        options!.budget.Should().Be(512);
        options.enabled.Should().BeTrue();
    }

    [Fact]
    public void LegacyProviderMapAndConstructionOptions_AreRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-options-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
        name: YAML Agent
        clients:
          providers:
            openai:
              providerKey: openai
              constructionOptions:
                organizationId: org_1
                projectId: proj_agent
          chat:
            providerKey: openai
            modelName: gpt-agent
            constructionOptions:
              projectId: proj_chat
              reasoningEffort: medium
        """);

        try
        {
            var act = () => HpdAgentConfigSerializer.ReadFile(path);

            // Clients are read by the generated strict reader, which refuses a member it does not know and names it.
            act.Should().Throw<AgentRunConfigurationException>().Which.Message.Should().Contain("clients.providers");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
