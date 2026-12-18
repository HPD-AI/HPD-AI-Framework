using System.Text.Json;
using HPD.Agent;
using HPD.Agent.ExternalSettings.Fixture;
using HPD.Agent.Serialization;

// Proves a section declared in a library outside core works with no reflection: the generated extension members, the keyed store, the strict
// reader and writer, layering, resets, process-local refusal and the unknown-section error all run under NativeAOT / trimming.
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

var config = new AgentConfig { Name = "web" }.WithBrowser(b => b with { Headless = true, BlockedHosts = ["a.test"], ViewportWidth = 900 });
Check(config.Browser.Headless && config.Browser.ViewportWidth == 900, "config.Browser reads what WithBrowser set");
Check(new AgentConfig().Browser == new BrowserSettings(), "an unset section reads its defaults");

var json = HpdAgentConfigSerializer.Serialize(config);
Check(json.Contains("\"browser\"", StringComparison.Ordinal), "the definition writes the browser section");
var back = HpdAgentConfigSerializer.Deserialize(json)!;
Check(back.Browser == config.Browser, "the definition round trips");
Check(config.Clone().Browser == config.Browser, "Clone carries the section");

var run = new AgentRunConfig().WithBrowser(b => b with { PageTimeoutSeconds = 5, BlockedHosts = ["a.test", "b.test"] });
var runJson = HpdAgentConfigSerializer.Serialize(run);
Check(HpdAgentConfigSerializer.DeserializeRunConfig(runJson)!.Browser == run.Browser, "the run round trips");

var layered = AgentRunConfig.Layer(new AgentRunConfig().WithBrowser(b => b with { BlockedHosts = ["a.test"] }), run);
Check(layered.Browser is { BlockedHosts.Length: 2, PageTimeoutSeconds: 5 }, "layering combines the section member by member");
var resolved = AgentSettingsSections.Resolve<BrowserSettings>(config, layered);
Check(resolved.Headless && resolved.PageTimeoutSeconds == 5, "Resolve layers the run over the definition");
var reset = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = ["/browser/pageTimeoutSeconds"] });
Check(AgentSettingsSections.Resolve<BrowserSettings>(config, reset).PageTimeoutSeconds is null, "a reset returns the member to the definition");

Check(Throws<AgentRunConfigurationException>(() => AgentRunConfig.Layer(run, new AgentRunConfig().WithBrowser(b => b with { BlockedHosts = ["c.test"] }))).Code == "override_narrow_violation",
    "a narrowing member cannot drop an item");
Check(Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "viewportWidth": 1 } }""")).Code == "override_not_overridable",
    "a run cannot set a definition-only member");
Check(Throws<JsonException>(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "recipes": {} }""")).Message.Contains("unknown section 'recipes'", StringComparison.Ordinal),
    "an unregistered section is a strict error");

var local = new AgentConfig().WithBrowser(b => b with { DriverFactory = new object() });
Check(Throws<AgentRunConfigurationException>(() => local.ToPortable()).Code == "RuntimeOnlyProviderConfiguration", "ToPortable refuses a process-local member");
Check(local.Clone().Browser.DriverFactory is not null, "Clone keeps a process-local member");

Console.WriteLine("External settings AOT smoke passed.");
