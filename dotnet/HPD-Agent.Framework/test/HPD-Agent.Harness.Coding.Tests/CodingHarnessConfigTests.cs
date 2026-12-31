using FluentAssertions;
using HPD.Agent;
using HPD.Agent.ToolHarness.Coding;
using HPDOS.ToolHarnesses.Middleware;
using System.Collections.Immutable;

namespace HPD.Agent.ToolHarness.Coding.Tests;

public sealed class CodingHarnessConfigTests
{
    [Fact]
    public void Defaults_match_documented_edit_and_file_limits()
    {
        var config = new CodingHarnessConfig();

        config.Validate();
        config.EditFile.MaxEdits.Should().Be(20);
        config.EditFile.MaxNormalizationNotes.Should().Be(50);
        config.EditFile.MinRecoveryOldStringChars.Should().Be(10);
        config.EditFile.MaxRecoveryCandidates.Should().Be(20);
        config.EditFile.MaxReplacementCandidates.Should().Be(20_000);
        config.Files.MaxMutableFileBytes.Should().Be(50L * 1024 * 1024);
        config.Files.MaxEventSnapshotChars.Should().Be(500_000);
        config.Files.MaxEventTextEditChars.Should().Be(100_000);
        config.Files.MaxEventHunks.Should().Be(200);
        config.Files.DiffContextLines.Should().Be(3);
        config.Files.MaxEventNotes.Should().Be(50);
    }

    [Fact]
    public void Invalid_edit_and_file_limits_are_rejected()
    {
        var invalidEdit = new CodingHarnessConfig
        {
            EditFile = new EditFileConfig
            {
                MinRecoveryOldStringChars = 9
            }
        };
        var invalidFile = new CodingHarnessConfig
        {
            Files = new FileMutationConfig
            {
                MaxMutableFileBytes = 0
            }
        };

        var editError = FluentActions.Invoking(invalidEdit.Validate)
            .Should().Throw<AgentRunConfigurationException>().Subject.Single();
        var fileError = FluentActions.Invoking(invalidFile.Validate)
            .Should().Throw<AgentRunConfigurationException>().Subject.Single();

        editError.Code.Should().Be("CodingEditSettingsInvalid");
        fileError.Code.Should().Be("CodingFileMutationSettingsInvalid");
    }

    [Fact]
    public void Unknown_language_servers_and_debuggers_are_refused_with_the_names_there_are()
    {
        var server = FluentActions.Invoking(new CodingHarnessConfig
            {
                LanguageServers = new LanguageServerSettings { DisabledServers = ["pyrigth"] }
            }.Validate)
            .Should().Throw<AgentRunConfigurationException>().Subject.Single();
        var debugger = FluentActions.Invoking(new CodingHarnessConfig
            {
                Debuggers = new DebuggerSettings { EnabledAdapters = ["codelldb", "dbg"] }
            }.Validate)
            .Should().Throw<AgentRunConfigurationException>().Subject.Single();

        server.Code.Should().Be("CodingToolUnknown");
        server.Path.Should().Be("config.languageServers.disabledServers");
        server.Message.Should().Contain("'pyrigth'").And.Contain("pyright,");
        debugger.Path.Should().Be("config.debuggers.enabledAdapters");
        debugger.Message.Should().Contain("'dbg'").And.Contain("debugpy, delve");
    }

    [Fact]
    public void Large_policy_values_are_not_rejected_by_arbitrary_product_caps()
    {
        var map = Enumerable.Range(0, 300).ToImmutableDictionary(
            i => $"token-{i}",
            i => $"replacement-{i}",
            StringComparer.Ordinal);
        var config = new CodingHarnessConfig
        {
            EditFile = new EditFileConfig
            {
                MaxEdits = 5_000,
                MaxNormalizationNotes = 20_000,
                MinRecoveryOldStringChars = 32,
                MaxRecoveryCandidates = 2_000,
                MaxReplacementCandidates = 2_000_000,
                Recovery = new EditRecoveryConfig
                {
                    DesanitizationMap = map
                }
            },
            Files = new FileMutationConfig
            {
                MaxMutableFileBytes = int.MaxValue,
                MaxEventSnapshotChars = 32_000_000,
                MaxEventTextEditChars = 32_000_000,
                MaxEventHunks = 20_000,
                DiffContextLines = 200,
                MaxEventNotes = 20_000
            }
        };

        config.Validate();
    }

    [Fact]
    public void Component_settings_round_trip_through_the_generated_contract()
    {
        var contract = HPD.Agent.Generated.HarnessSettings_CodingHarnessConfig.Contract;
        var json = System.Text.Json.JsonDocument.Parse("""{"editFile":{"maxEdits":7,"recovery":{"desanitization":false}},"files":{"diffContextLines":9}}""").RootElement;

        var config = (CodingHarnessConfig)contract.Decode(json);

        config.EditFile.MaxEdits.Should().Be(7);
        config.EditFile.Recovery.Desanitization.Should().BeFalse();
        config.Files.DiffContextLines.Should().Be(9);
        config.Commands.MaxActiveBackgroundCommands.Should().Be(8, "members the document leaves out keep their default");
        contract.Encode(config).GetRawText().Should().Be("""{"editFile":{"maxEdits":7,"recovery":{"desanitization":false}},"files":{"diffContextLines":9}}""");
    }

    [Fact]
    public void Edit_and_file_limits_are_run_members()
    {
        var members = HPD.Agent.Generated.HarnessSettings_CodingHarnessConfig.Contract.SupportsRunOverrides;
        members.Should().BeTrue();
        HPD.Agent.Generated.HarnessSettings_CodingHarnessConfig.Contract.Schema.ToJsonString()
            .Should().Contain("maxEdits").And.Contain("diffContextLines");
    }
}
