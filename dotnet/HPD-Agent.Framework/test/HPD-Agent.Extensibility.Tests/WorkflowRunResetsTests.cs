using System.Text.Json.Nodes;
using HPD.Agent.Workflows;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>A workflow node entry's top-level <c>resets</c> are read, written back and return the node's settings to its agent's definition.</summary>
public sealed class WorkflowRunResetsTests
{
    private const string Entries = """[{ "node": "write", "run": { "voice": { "enabled": false }, "resets": ["/compaction", "/clients/chat"] } }]""";

    [Fact]
    public void ANodeEntrysResets_AreReadAndWrittenBack()
    {
        var entries = RunConfigData.Read(Entries, providers: null);

        var entry = Assert.Single(entries);
        Assert.Equal(["/compaction", "/clients/chat"], entry.Resets.ToArray());
        var written = JsonNode.Parse(RunConfigData.TryWrite(entries, providers: null)!)!.AsArray();
        Assert.Equal(["/compaction", "/clients/chat"], written[0]!["run"]!["resets"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public void ANodeEntryWithABadReset_IsRefused()
    {
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            RunConfigData.Read("""[{ "node": "write", "run": { "resets": ["/harnesses"] } }]""", providers: null));

        Assert.Equal("override_reset_not_overridable", error.Code);
    }

    [Fact]
    public void ANodesReset_IgnoresTheWorkflowWideEntries_AndKeepsWhatItGivesItself()
    {
        var workflowWide = new AgentRunConfig { Voice = new VoiceConfigOverrides { ReadAloud = ReadAloudMode.Always }, AllowUserQuestions = true };
        var node = new AgentRunConfig { Resets = ["/voice"], AllowUserQuestions = false };

        var effective = AgentRunConfig.Layer(workflowWide, node);

        Assert.Null(effective.Voice);
        Assert.False(effective.AllowUserQuestions);
    }
}
