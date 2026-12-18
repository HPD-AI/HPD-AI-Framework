using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Client.Tests;

public sealed class HpdAgentRunConfigTests
{
    private static HpdAgentRunConfig Full() => new()
    {
        Chat = new HpdAgentRunChatConfig
        {
            ProviderKey = "anthropic",
            ModelName = "claude-sonnet",
            Temperature = 0.7,
            MaxOutputTokens = 4096,
            TopP = 0.9,
            FrequencyPenalty = 0.1,
            PresencePenalty = 0.2
        },
        SystemInstructions = new HpdAgentRunSystemInstructions { Text = "Be brief.", Append = "Be concise." },
        Security = new HpdAgentRunSecurity
        {
            Approval = HpdAgentApprovalPolicy.AutoApprove,
            SandboxEscape = HpdAgentSandboxEscape.Deny,
            PermissionOverrides =
            [
                new HpdAgentPermissionOverride("read_file", false),
                new HpdAgentPermissionOverride("write_file", true)
            ]
        },
        CoalesceDeltas = true,
        Compaction = Json("{}"),
        Goals = Json("""{"toolAccess":"readOnly"}"""),
        StructuredOutput = Json("""{"mode":"native"}""")
    };

    [Fact]
    public void WritesTheRunWireShape()
    {
        var json = Full().ToJsonElement();

        var chat = json.GetProperty("clients").GetProperty("chat");
        Assert.Equal("anthropic", chat.GetProperty("provider").GetProperty("key").GetString());
        Assert.Equal("claude-sonnet", chat.GetProperty("modelName").GetString());
        Assert.Equal(0.7, chat.GetProperty("temperature").GetDouble());
        Assert.Equal(4096, chat.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("Be brief.", json.GetProperty("systemInstructions").GetProperty("text").GetString());
        Assert.Equal("Be concise.", json.GetProperty("systemInstructions").GetProperty("append").GetString());
        var security = json.GetProperty("security");
        Assert.Equal("autoApprove", security.GetProperty("approval").GetString());
        Assert.Equal("deny", security.GetProperty("sandbox").GetProperty("escape").GetString());
        var overrides = security.GetProperty("permissionOverrides");
        Assert.Equal("read_file", overrides[0].GetProperty("selector").GetProperty("functionName").GetString());
        Assert.False(overrides[0].GetProperty("requiresPermission").GetBoolean());
        Assert.True(json.GetProperty("streaming").GetProperty("coalesceDeltas").GetBoolean());
        Assert.Equal(JsonValueKind.Object, json.GetProperty("compaction").ValueKind);
        Assert.Equal("readOnly", json.GetProperty("goals").GetProperty("toolAccess").GetString());
        Assert.Equal("native", json.GetProperty("structuredOutput").GetProperty("mode").GetString());

        // None of the legacy top-level names are written.
        foreach (var legacy in new[] { "providerKey", "modelId", "additionalSystemInstructions", "chat", "permissionOverrides", "coalesceDeltas", "sandbox", "skipTools", "runTimeout" })
            Assert.False(json.TryGetProperty(legacy, out _), legacy);
    }

    // The proof: the server's own reader, which rejects every member it does not know, accepts the output and reads the values back.
    [Fact]
    public void TheServersReaderAcceptsTheOutputAndReadsTheValuesBack()
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig(Full().ToJsonElement().GetRawText());

        Assert.NotNull(run);
        var chat = run!.Clients!.Chat!;
        Assert.Equal("anthropic", chat.Provider!.Key);
        Assert.Equal("claude-sonnet", chat.ModelName);
        Assert.Equal(0.7, chat.Temperature);
        Assert.Equal(4096, chat.MaxOutputTokens);
        Assert.Equal(0.9, chat.TopP);
        Assert.Equal("Be brief.", run.SystemInstructions!.Text);
        Assert.Equal("Be concise.", run.SystemInstructions.Append);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, run.Security!.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, run.Security.Sandbox.Escape);
        Assert.Collection(
            run.Security.PermissionOverrides,
            item => { Assert.Equal("read_file", item.Selector.FunctionName); Assert.False(item.RequiresPermission); },
            item => { Assert.Equal("write_file", item.Selector.FunctionName); Assert.True(item.RequiresPermission); });
        Assert.True(run.Streaming!.CoalesceDeltas);
        Assert.NotNull(run.Compaction);
        Assert.NotNull(run.Goals);
        Assert.Equal("native", run.StructuredOutput!.Mode);
    }

    [Theory]
    [InlineData(HpdAgentApprovalPolicy.ReviewProtectedActions, AgentApprovalPolicy.ReviewProtectedActions)]
    [InlineData(HpdAgentApprovalPolicy.AutoApprove, AgentApprovalPolicy.AutoApprove)]
    public void EveryApprovalPolicyIsReadAsItself(HpdAgentApprovalPolicy written, AgentApprovalPolicy expected)
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig(
            new HpdAgentRunConfig { Security = new HpdAgentRunSecurity { Approval = written } }.ToJsonElement().GetRawText());

        Assert.Equal(expected, run!.Security!.Approval);
    }

    [Theory]
    [InlineData(HpdAgentSandboxEscape.Ask, AgentSandboxEscapePolicy.Ask)]
    [InlineData(HpdAgentSandboxEscape.Deny, AgentSandboxEscapePolicy.Deny)]
    public void EverySandboxEscapeIsReadAsItself(HpdAgentSandboxEscape written, AgentSandboxEscapePolicy expected)
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig(
            new HpdAgentRunConfig { Security = new HpdAgentRunSecurity { SandboxEscape = written } }.ToJsonElement().GetRawText());

        Assert.Equal(expected, run!.Security!.Sandbox.Escape);
    }

    // The old shape is what the strict reader refuses, so the test above is not satisfied by a reader that ignores unknown names.
    [Theory]
    [InlineData("""{"providerKey":"anthropic"}""")]
    [InlineData("""{"modelId":"m"}""")]
    [InlineData("""{"additionalSystemInstructions":"x"}""")]
    [InlineData("""{"permissionOverrides":{"read_file":true}}""")]
    [InlineData("""{"coalesceDeltas":true}""")]
    public void TheServersReaderRefusesTheLegacyShape(string legacy) =>
        Assert.ThrowsAny<Exception>(() => HpdAgentConfigSerializer.DeserializeRunConfig(legacy));

    [Fact]
    public void OmitsUnsetFieldsAndSerializesEmptyConfigAsObject()
    {
        var empty = new HpdAgentRunConfig().ToJsonElement();
        var modelOnly = new HpdAgentRunConfig { Chat = new HpdAgentRunChatConfig { ModelName = "model-one" } }.ToJsonElement();

        Assert.Equal(JsonValueKind.Object, empty.ValueKind);
        Assert.Empty(empty.EnumerateObject());
        Assert.NotNull(HpdAgentConfigSerializer.DeserializeRunConfig(empty.GetRawText()));
        var clients = Assert.Single(modelOnly.EnumerateObject());
        Assert.Equal("clients", clients.Name);
        var chat = Assert.Single(clients.Value.EnumerateObject());
        Assert.Equal("chat", chat.Name);
        var model = Assert.Single(chat.Value.EnumerateObject());
        Assert.Equal("modelName", model.Name);
        Assert.Equal("model-one", model.Value.GetString());
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
