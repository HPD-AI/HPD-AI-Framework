using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Agent.Workflows;

// Proves the core settings run with no reflection under NativeAOT / trimming: the agent definition and run config wire, the strict
// reader and writer (Settings.FromJson / ToJson), layering and resets, sub-agent defaults and workflow run entries.
static void Check(bool condition, string what)
{
    if (!condition) { Console.Error.WriteLine("FAILED: " + what); Environment.Exit(1); }
    Console.WriteLine("ok: " + what);
}

static T Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T exception) { return exception; }
    Console.Error.WriteLine("FAILED: expected " + typeof(T).Name);
    Environment.Exit(1);
    return null!;
}

static Exception ThrowsAny(Action action)
{
    try { action(); }
    catch (Exception exception) { return exception; }
    Console.Error.WriteLine("FAILED: expected an exception");
    Environment.Exit(1);
    return null!;
}

// Settings.FromJson / ToJson on a core section
using var document = JsonDocument.Parse("""{ "enabled": false, "maxInlineResultBytes": 4096, "failureMode": "failClosed" }""");
var toolOutputs = Settings.FromJson<ToolOutputSettings>(document.RootElement, "toolOutputs");
Check(!toolOutputs.Enabled && toolOutputs.MaxInlineResultBytes == 4096, "Settings.FromJson reads a core section");
var written = Settings.ToJson(toolOutputs).GetRawText();
Check(Settings.FromJson<ToolOutputSettings>(JsonDocument.Parse(written).RootElement, "toolOutputs") == toolOutputs, "Settings.ToJson round trips");
Check(Throws<AgentRunConfigurationException>(() => Settings.FromJson<ToolOutputSettings>(JsonDocument.Parse("""{ "nope": 1 }""").RootElement, "toolOutputs")) is not null,
    "an unknown member is a strict error");
Check(Settings.Describe<ToolOutputSettings>().Schema.Count > 0, "Settings.Describe builds a schema");

// A map of enum values, merged by key
var inputs = Settings.FromJson<ToolInputSettings>(JsonDocument.Parse("""{ "default": "compact", "tools": { "A": "hidden" } }""").RootElement, "toolInputs");
Check(inputs.Default == InputSchemaMode.Compact && inputs.Tools!["A"] == InputSchemaMode.Hidden, "a map of modes is read");
Check(Settings.ToJson(inputs).GetProperty("tools").GetProperty("A").GetString() == "hidden", "a map of modes is written");
var merged = AgentRunConfig.Layer(new AgentRunConfig { ToolInputs = inputs }, new AgentRunConfig { ToolInputs = new ToolInputSettings().Use(InputSchemaMode.Full, "B") });
Check(merged.ToolInputs is { Default: InputSchemaMode.Compact, Tools.Count: 2 }, "layers merge tool modes by name");

// The agent definition
var config = new AgentConfig { Name = "a", ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 1024 } };
var json = HpdAgentConfigSerializer.Serialize(config);
var back = HpdAgentConfigSerializer.Deserialize(json)!;
Check(back.ToolOutputs == config.ToolOutputs, "AgentConfig round trips through the definition wire");
Check(config.Clone().ToolOutputs == config.ToolOutputs, "AgentConfig.Clone carries a section");

// A run, layering and resets
var lower = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 2048 }, Streaming = new StreamingSettings { CoalesceDeltas = true } };
var higher = new AgentRunConfig { ToolOutputs = new ToolOutputSettings { Enabled = false } };
var layered = AgentRunConfig.Layer(lower, higher);
Check(layered.ToolOutputs is { Enabled: false, MaxInlineResultBytes: 2048 } && layered.Streaming!.CoalesceDeltas, "AgentRunConfig.Layer combines sections member by member");
var runJson = HpdAgentConfigSerializer.Serialize(layered);
var runBack = HpdAgentConfigSerializer.DeserializeRunConfig(runJson)!;
Check(runBack.ToolOutputs == layered.ToolOutputs && runBack.Streaming == layered.Streaming, "AgentRunConfig round trips");
var reset = AgentRunConfig.Layer(layered, new AgentRunConfig { Resets = ["/toolOutputs/maxInlineResultBytes"] });
Check(reset.ToolOutputs is { MaxInlineResultBytes: null }, "a reset clears a member");
Check(Throws<AgentRunConfigurationException>(() => AgentRunConfig.Layer(new AgentRunConfig { Resets = ["/toolOutputs/nope"] })) is not null,
    "an unknown reset pointer is refused");

// Sub-agent defaults
var subAgent = new SubAgentRunConfig
{
    DescendantDefaults = new SubAgentRunDefaults { ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 512 }, Resets = ["/streaming/coalesceDeltas"] },
};
var subJson = HpdAgentConfigSerializer.Serialize(subAgent);
var subBack = HpdAgentConfigSerializer.DeserializeSubAgentRunConfig(subJson)!;
Check(subBack.DescendantDefaults?.ToolOutputs?.MaxInlineResultBytes == 512 && subBack.DescendantDefaults.Resets is ["/streaming/coalesceDeltas"],
    "sub-agent defaults round trip");

// Workflow run entries
using var entries = JsonDocument.Parse("""[{ "workflow": "w", "node": "n", "run": { "toolOutputs": { "maxInlineResultBytes": 64 } } }]""");
var workflow = WorkflowRunConfig.Read(entries.RootElement);
Check(workflow is [{ ToolOutputs.MaxInlineResultBytes: 64 }], "workflow run entries read run settings");
Check(ThrowsAny(() => WorkflowRunConfig.Read(JsonDocument.Parse("""[{ "run": { "nope": 1 } }]""").RootElement)) is not null,
    "a workflow run entry is read strictly");

Console.WriteLine("Core settings AOT smoke passed.");
