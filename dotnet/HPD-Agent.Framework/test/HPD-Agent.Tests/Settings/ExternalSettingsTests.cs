using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.ExternalSettings.Fixture;
using HPD.Agent.Serialization;
using HPD.Agent.Workflows;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

// Records that claim a section name someone else owns. They are not marked AgentSection, so nothing registers them until a test does.
[AgentConfig(Section = "browser")] public sealed partial record ImpostorBrowser { public partial bool Headless { get; init; } }
[AgentConfig(Section = "voice")] public sealed partial record ImpostorVoice { public partial bool On { get; init; } }
[AgentConfig(Section = "Not Valid")] public sealed partial record BadName { public partial bool On { get; init; } }

/// <summary>
/// Proposal 059, a setting declared in a library outside core. <see cref="BrowserSettings"/> and <see cref="StorageSettings"/> live in
/// HPD-Agent.ExternalSettings.Fixture, a project that references core and the source generator only; nothing in core names them. The tests
/// prove what a library author gets from one <c>[AgentConfig(Section = ..., AgentSection = true)]</c> record: <c>config.Browser</c>,
/// <c>config.WithBrowser(...)</c>, the same on a run, the wire, layering, process-local refusal and the registry.
/// </summary>
public class ExternalSettingsTests
{
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);
    private static AgentRunConfigurationException Fails<T>(Func<T> read) => Assert.Throws<AgentRunConfigurationException>(() => { read(); });

    private static AgentRunConfig Run(Func<BrowserSettings, BrowserSettings> configure) => new AgentRunConfig().WithBrowser(configure);

    // --- the library author's and the user's code ----------------------------------------------------------------------------------

    [Fact]
    public void Definition_ReadsDefaultsWhenUnset_AndWithBrowserSetsIt()
    {
        var config = new AgentConfig();
        Assert.Equal(new BrowserSettings(), config.Browser);
        Assert.False(config.Browser.Headless);
        Assert.Equal(1280, config.Browser.ViewportWidth);
        Assert.False(Settings.IsSet(config.Browser, "headless"));

        Assert.Same(config, config.WithBrowser(b => b with { Headless = true, ViewportWidth = 800 }));
        Assert.True(config.Browser.Headless);
        Assert.Equal(800, config.Browser.ViewportWidth);
        Assert.True(Settings.IsSet(config.Browser, "headless"));
        Assert.False(Settings.IsSet(config.Browser, "pageTimeoutSeconds"));

        config.WithBrowser(new BrowserSettings { PageTimeoutSeconds = 30 });
        Assert.Equal(30, config.Browser.PageTimeoutSeconds);
        Assert.False(config.Browser.Headless);   // the value replaces the section
        Assert.Same(config, config.WithBrowser());
        Assert.Equal(30, config.Browser.PageTimeoutSeconds);
        Assert.Throws<InvalidOperationException>(() => config.WithBrowser(static _ => null!));
        Assert.Throws<ArgumentNullException>(() => config.WithBrowser((BrowserSettings)null!));
    }

    [Fact]
    public void Run_ReadsNullWhenUnset_AndWithBrowserSetsOnlyWhatItNames()
    {
        var run = new AgentRunConfig();
        Assert.Null(run.Browser);
        run.WithBrowser(b => b with { Headless = true });
        Assert.True(run.Browser!.Headless);
        Assert.False(Settings.IsSet(run.Browser!, "pageTimeoutSeconds"));
        run.WithBrowser(b => b with { PageTimeoutSeconds = 5 });
        Assert.True(run.Browser!.Headless);   // the callback saw what the run already set
        Assert.Equal(5, run.Browser.PageTimeoutSeconds);
        run.WithBrowser(new BrowserSettings { Headless = false });
        Assert.Null(run.Browser!.PageTimeoutSeconds);
        Assert.Throws<InvalidOperationException>(() => run.WithBrowser(static _ => null!));
    }

    [Fact]
    public void ASectionWithNoRunMember_HasNoRunSide()
    {
        Assert.Equal("downloads", new AgentConfig().Storage.Folder);
        Assert.Equal("/mnt", new AgentConfig().WithStorage(s => s with { Folder = "/mnt" }).Storage.Folder);
        Assert.Throws<InvalidOperationException>(() => AgentSettingsSections.Set(new AgentRunConfig(), new StorageSettings()));
        Assert.DoesNotContain(RunSections.All, static section => section.Name == "storage");
        Assert.Contains(RunSections.All, static section => section.Name == "browser");
        // The generator wrote a run extension for browser and none for storage.
        Assert.Contains(typeof(BrowserSettingsAgentSection).GetMethods(), static m => m.Name == "get_Browser" && m.GetParameters().Single().ParameterType == typeof(AgentRunConfig));
        Assert.DoesNotContain(typeof(StorageSettingsAgentSection).GetMethods(), static m => m.GetParameters().Any(p => p.ParameterType == typeof(AgentRunConfig)));
    }

    [Fact]
    public void Resolve_LayersTheDefinitionWithTheRun()
    {
        var config = new AgentConfig().WithBrowser(b => b with { Headless = true, PageTimeoutSeconds = 10 });
        Assert.Equal(config.Browser, AgentSettingsSections.Resolve<BrowserSettings>(config, null));
        var run = Run(b => b with { PageTimeoutSeconds = 3 });
        var resolved = AgentSettingsSections.Resolve<BrowserSettings>(config, run);
        Assert.True(resolved.Headless);
        Assert.Equal(3, resolved.PageTimeoutSeconds);
        var reset = new AgentRunConfig { Resets = ["/browser/pageTimeoutSeconds"] };
        Assert.Equal(10, AgentSettingsSections.Resolve<BrowserSettings>(config, AgentRunConfig.Layer(run, reset)).PageTimeoutSeconds);
        Assert.Equal(new StorageSettings(), AgentSettingsSections.Resolve<StorageSettings>(new AgentConfig(), new AgentRunConfig()));
    }

    // --- the wire ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void DefinitionJson_RoundTripsTheSectionBesideCoreSections()
    {
        var config = new AgentConfig { Name = "web" }
            .WithBrowser(b => b with { Headless = true, BlockedHosts = ["evil.test"], ViewportWidth = 900 })
            .WithStorage(s => s with { Folder = "/tmp/d" });
        config.Streaming = new StreamingSettings { CoalesceDeltas = true };
        var json = HpdAgentConfigSerializer.Serialize(config);
        using var document = JsonDocument.Parse(json);
        var browser = document.RootElement.GetProperty("browser");
        Assert.True(browser.GetProperty("headless").GetBoolean());
        Assert.Equal(900, browser.GetProperty("viewportWidth").GetInt32());
        Assert.Equal("evil.test", browser.GetProperty("blockedHosts")[0].GetString());
        Assert.False(browser.TryGetProperty("pageTimeoutSeconds", out _));   // only set members are written
        Assert.Equal("/tmp/d", document.RootElement.GetProperty("storage").GetProperty("folder").GetString());
        Assert.True(document.RootElement.GetProperty("streaming").GetProperty("coalesceDeltas").GetBoolean());

        var back = HpdAgentConfigSerializer.Deserialize(json)!;
        Assert.Equal(config.Browser, back.Browser);
        Assert.Equal(config.Storage, back.Storage);
        Assert.Equal(json, HpdAgentConfigSerializer.Serialize(back));
    }

    [Fact]
    public void RunJson_RoundTripsTheSection_AndAnUnsetSectionIsNotWritten()
    {
        Assert.DoesNotContain("browser", HpdAgentConfigSerializer.Serialize(new AgentRunConfig()));
        var run = Run(b => b with { Headless = true, BlockedHosts = ["a.test"] });
        var json = HpdAgentConfigSerializer.Serialize(run);
        using (var document = JsonDocument.Parse(json))
        {
            var browser = document.RootElement.GetProperty("browser");
            Assert.True(browser.GetProperty("headless").GetBoolean());
            Assert.Equal("a.test", browser.GetProperty("blockedHosts")[0].GetString());
            Assert.Equal(2, browser.EnumerateObject().Count());
        }
        var back = HpdAgentConfigSerializer.DeserializeRunConfig(json)!;
        Assert.Equal(run.Browser, back.Browser);
        Assert.Equal(json, HpdAgentConfigSerializer.Serialize(back));
    }

    [Fact]
    public void Read_IsStrict_WithThePathOfTheMember()
    {
        string Code(string run, bool definition = false) => (definition
            ? Fails(() => HpdAgentConfigSerializer.Deserialize(run)!)
            : Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig(run)!)).Code;

        var unknown = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "headles": true } }""")!);
        Assert.Equal("override_unknown_member", unknown.Code);
        Assert.Contains("browser.headles", unknown.Message);
        Assert.Equal("override_invalid_value", Code("""{ "browser": { "headless": "yes" } }"""));
        Assert.Equal("override_invalid_type", Code("""{ "browser": 3 }"""));
        Assert.Equal("override_invalid_type", Code("""{ "browser": null }"""));
        Assert.Equal("override_null_not_allowed", Code("""{ "browser": { "headless": null } }"""));
        // The document reader refuses a repeated name before the section is read; a section read straight from JSON refuses it too.
        Assert.Contains("Duplicate", Assert.Throws<JsonException>(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "headless": true, "headless": false } }""")).Message);
        Assert.Equal("override_duplicate_member", Fails(() => JsonSerializer.Deserialize("""{ "browser": { "headless": true }, "browser": {} }""", HPDJsonContext.Default.AgentRunConfig)).Code);
        Assert.Equal("override_invalid_type", Code("""{ "browser": { "viewportWidth": 800 }, "storage": 1 }""", definition: true));
        Assert.Equal("override_invalid_value", Code("""{ "browser": { "pageTimeoutSeconds": 1.5 } }""", definition: true));
        Assert.Contains("browser.blockedHosts[1]", Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "blockedHosts": ["a", 2] } }""")!).Message);
        // Names are case-sensitive: 'Browser' is not the section.
        Assert.Contains("'Browser' could not be mapped", Assert.Throws<JsonException>(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "Browser": {} }""")).Message);
    }

    [Fact]
    public void Read_ARunRefusesWhatOnlyTheDefinitionMaySet_ButTheDefinitionAcceptsIt()
    {
        var run = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "viewportWidth": 800 } }""")!);
        Assert.Equal("override_not_overridable", run.Code);
        Assert.Contains("browser.viewportWidth", run.Message);
        // A process-local member has no wire name at all.
        Assert.Equal("override_unknown_member", Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "browser": { "driverFactory": 1 } }""")!).Code);
        Assert.Equal(800, HpdAgentConfigSerializer.Deserialize("""{ "browser": { "viewportWidth": 800 } }""")!.Browser.ViewportWidth);

        var section = Fails(() => HpdAgentConfigSerializer.DeserializeRunConfig("""{ "storage": {} }""")!);
        Assert.Equal("override_section_not_run_settable", section.Code);
        Assert.Equal("storage", section.Path);
    }

    [Fact]
    public void Read_ASectionNoLoadedLibraryRegistersIsAnError_NotSilentLoss()
    {
        foreach (var json in new[] { """{ "recipes": { "max": 3 } }""" })
        {
            var run = Assert.Throws<JsonException>(() => HpdAgentConfigSerializer.DeserializeRunConfig(json));
            Assert.Contains("unknown section 'recipes'", run.Message);
            Assert.Contains("'recipes' could not be mapped", run.Message);
            Assert.Contains("unknown section 'recipes'", Assert.Throws<JsonException>(() => HpdAgentConfigSerializer.Deserialize(json)).Message);
            Assert.Contains("unknown section 'recipes'", Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.SubAgentRunDefaults)).Message);
            Assert.Contains("unknown section 'recipes'", Assert.ThrowsAny<Exception>(() => WorkflowRunConfig.Read(JsonDocument.Parse($$"""[{ "run": {{json}} }]""").RootElement)).Message);
        }
    }

    [Fact]
    public void Wire_NamesCoreUsesAreReserved_SoTheyAgreeWithTheJsonContracts()
    {
        var names = HPDJsonContext.Default.AgentConfig.Properties.Where(static p => !p.IsExtensionData).Select(static p => p.Name)
            .Concat(HPDJsonContext.Default.AgentRunConfig.Properties.Where(static p => !p.IsExtensionData).Select(static p => p.Name))
            .Concat(AgentEventJsonContext.Default.SubAgentRunDefaults.Properties.Where(static p => !p.IsExtensionData).Select(static p => p.Name))
            .Concat(RunSections.All.Where(static s => s.Name != "browser").Select(static s => s.Name));
        Assert.All(names, name => Assert.Contains(name, ExtensionSections.Reserved));
        Assert.DoesNotContain("browser", ExtensionSections.Reserved);
    }

    // --- layering ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Layer_ReplaceAndNarrow_BehaveAsInCore()
    {
        var layered = AgentRunConfig.Layer(
            Run(b => b with { Headless = true, BlockedHosts = ["a.test"] }),
            Run(b => b with { PageTimeoutSeconds = 9, BlockedHosts = ["a.test", "b.test"] }),
            Run(b => b with { Headless = false }));
        var browser = layered.Browser!;
        Assert.False(browser.Headless);                                     // Replace: the last layer wins
        Assert.Equal(9, browser.PageTimeoutSeconds);                        // a member the later layer leaves unset is kept
        Assert.Equal(["a.test", "b.test"], browser.BlockedHosts.ToArray()); // Narrow: a later layer keeps every item and may add

        var dropped = Fails(() => AgentRunConfig.Layer(Run(b => b with { BlockedHosts = ["a.test"] }), Run(b => b with { BlockedHosts = ["b.test"] })));
        Assert.Equal("override_narrow_violation", dropped.Code);
        Assert.Contains("browser.blockedHosts", dropped.Message);
        Assert.Equal("run.browser.blockedHosts", dropped.Path);
    }

    [Fact]
    public void Resolve_SubsetKeepsARunInsideWhatTheDefinitionAllows()
    {
        var config = new AgentConfig().WithBrowser(b => b with { AllowedSchemes = ["https", "http"] });
        Assert.Equal(["https"], AgentSettingsSections.Resolve<BrowserSettings>(config, Run(b => b with { AllowedSchemes = ["https"] })).AllowedSchemes.ToArray());
        var widened = Fails(() => AgentSettingsSections.Resolve<BrowserSettings>(config, Run(b => b with { AllowedSchemes = ["https", "ftp"] })));
        Assert.Equal("override_subset_violation", widened.Code);
        Assert.Contains("browser.allowedSchemes", widened.Message);
    }

    [Fact]
    public void Layer_SubsetOverAnUnsetLowerRun_IsUnrestricted_AndAnExplicitEmptyListAllowsNothing()
    {
        var first = AgentRunConfig.Layer(new AgentRunConfig(), Run(b => b with { AllowedSchemes = ["https", "http"] }));
        Assert.Equal(["https", "http"], first.Browser!.AllowedSchemes.ToArray());

        var narrowed = AgentRunConfig.Layer(Run(b => b with { AllowedSchemes = ["https", "http"] }), Run(b => b with { AllowedSchemes = ["https"] }));
        Assert.Equal(["https"], narrowed.Browser!.AllowedSchemes.ToArray());
        Assert.Equal("override_subset_violation", Fails(() => AgentRunConfig.Layer(
            Run(b => b with { AllowedSchemes = ["https"] }), Run(b => b with { AllowedSchemes = ["https", "ftp"] }))).Code);

        // An unset definition places no bound on a run, an empty one allows nothing.
        var open = new AgentConfig();
        Assert.Equal(["ftp"], AgentSettingsSections.Resolve<BrowserSettings>(open, Run(b => b with { AllowedSchemes = ["ftp"] })).AllowedSchemes.ToArray());
        var closed = new AgentConfig().WithBrowser(b => b with { AllowedSchemes = [] });
        Assert.Equal("override_subset_violation", Fails(() => AgentSettingsSections.Resolve<BrowserSettings>(closed, Run(b => b with { AllowedSchemes = ["https"] }))).Code);
    }

    [Fact]
    public void Layer_ANarrowedMemberCannotBeResetByAHigherLayer_AnUnrelatedResetIsKept()
    {
        var narrowed = Run(b => b with { BlockedHosts = ["a.test"], Headless = true });
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(narrowed, new AgentRunConfig { Resets = ["/browser/blockedHosts"] })).Code);
        var kept = AgentRunConfig.Layer(narrowed, new AgentRunConfig { Resets = ["/browser/headless"] });
        Assert.Equal(["a.test"], kept.Browser!.BlockedHosts.ToArray());
        Assert.Equal(["/browser/headless"], kept.Resets);
        Assert.Equal("override_reset_unknown", Fails(() => AgentRunConfig.Layer(narrowed, new AgentRunConfig { Resets = ["/browser/nope"] })).Code);
        Assert.Equal("override_reset_invalid", Fails(() => AgentRunConfig.Layer(narrowed, new AgentRunConfig { Resets = ["/browser"] })).Code);
        // viewportWidth is definition-only, so a run cannot reset it either.
        Assert.Equal("override_not_overridable", Fails(() => AgentRunConfig.Layer(narrowed, new AgentRunConfig { Resets = ["/browser/viewportWidth"] })).Code);
    }

    [Fact]
    public void Resets_ReturnAMemberToTheDefinition_AndSurviveTheWire()
    {
        var run = AgentRunConfig.Layer(Run(b => b with { Headless = true }), new AgentRunConfig { Resets = ["/browser/headless"] });
        var config = new AgentConfig().WithBrowser(b => b with { Headless = false });
        Assert.False(AgentSettingsSections.Resolve<BrowserSettings>(config, run).Headless);
        var json = HpdAgentConfigSerializer.Serialize(run);
        Assert.Contains("\"/browser/headless\"", json);
        Assert.Equal(["/browser/headless"], HpdAgentConfigSerializer.DeserializeRunConfig(json)!.Resets);
        Assert.Equal("override_reset_conflict", Fails(() => AgentRunConfig.Layer(new AgentRunConfig
        {
            Resets = ["/browser/headless"]
        }.WithBrowser(b => b with { Headless = true }))).Code);
    }

    [Fact]
    public void SubAgentDefaults_CarryTheSection_ThroughMergeAndTheWire()
    {
        var defaults = new SubAgentRunDefaults();
        RunSections.ToDefaults(Run(b => b with { Headless = true, BlockedHosts = ["a.test"] }), defaults);
        Assert.True(defaults.ExtensionSettings.Contains("browser"));
        var json = JsonSerializer.Serialize(defaults, AgentEventJsonContext.Default.SubAgentRunDefaults);
        Assert.Contains("\"browser\":{\"headless\":true,\"blockedHosts\":[\"a.test\"]}", json);
        var back = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.SubAgentRunDefaults)!;
        Assert.Equal(defaults.ExtensionSettings, back.ExtensionSettings);
        Assert.Equal("override_not_overridable", Fails(() => JsonSerializer.Deserialize("""{ "browser": { "viewportWidth": 1 } }""", AgentEventJsonContext.Default.SubAgentRunDefaults)).Code);
        Assert.Equal("override_section_not_run_settable", Fails(() => JsonSerializer.Deserialize("""{ "storage": {} }""", AgentEventJsonContext.Default.SubAgentRunDefaults)).Code);

        var higher = new SubAgentRunDefaults();
        RunSections.ToDefaults(Run(b => b with { BlockedHosts = ["a.test", "b.test"], PageTimeoutSeconds = 4 }), higher);
        var child = defaults.Layer(higher).CreateRun();
        Assert.Equal(["a.test", "b.test"], child.Browser!.BlockedHosts.ToArray());
        Assert.True(child.Browser.Headless);
        Assert.Equal(4, child.Browser.PageTimeoutSeconds);

        var viaEntries = SubAgentRunConfigurations.Merge(
            new SubAgentRunConfig { DescendantDefaults = defaults }, new SubAgentRunConfig { DescendantDefaults = higher }, composition: null);
        Assert.Equal(["a.test", "b.test"], viaEntries.DescendantDefaults!.CreateRun().Browser!.BlockedHosts.ToArray());

        var resetDefaults = new SubAgentRunDefaults { Resets = ["/browser/headless"] };
        Assert.Equal(["/browser/headless"], defaults.Layer(resetDefaults).CreateRun().Resets);
        var narrowResets = new SubAgentRunDefaults { Resets = ["/browser/blockedHosts"] };
        Assert.Equal("override_narrow_violation", Fails(() => defaults.Layer(narrowResets)).Code);
    }

    [Fact]
    public void SubAgentEntries_AndTheWorkflowStack_LayerTheSection()
    {
        var shared = AgentRunConfigSnapshot.Promote(Run(b => b with { PageTimeoutSeconds = 1, BlockedHosts = ["a.test"] }));
        var exact = AgentRunConfigSnapshot.Promote(Run(b => b with { BlockedHosts = ["a.test", "b.test"] }));
        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);
        Assert.Equal(1, merged.Browser!.PageTimeoutSeconds);
        Assert.Equal(["a.test", "b.test"], merged.Browser.BlockedHosts.ToArray());

        // The workflow's own settings, the node's, then the entry for every node and the entry for the node: each later layer wins.
        var stack = AgentRunConfig.Layer(
            Run(b => b with { PageTimeoutSeconds = 1 }),
            Run(b => b with { PageTimeoutSeconds = 2 }),
            AgentRunConfig.Layer(Run(b => b with { PageTimeoutSeconds = 3 }), Run(b => b with { Headless = true })));
        Assert.Equal(3, stack.Browser!.PageTimeoutSeconds);
        Assert.True(stack.Browser.Headless);
    }

    [Fact]
    public void WorkflowEntryJson_ReadsTheSectionStrictly_AndANodeLayersIt()
    {
        var read = WorkflowRunConfig.Read(JsonDocument.Parse("""
            [{ "run": { "browser": { "headless": true, "blockedHosts": ["a.test"] } } },
             { "node": "n", "run": { "browser": { "blockedHosts": ["a.test", "b.test"] }, "resets": ["/browser/headless"] } }]
            """).RootElement);
        Assert.True(read[0].Browser!.Headless);
        var node = AgentRunConfig.Layer(read[0], read[1]);
        Assert.Equal(["a.test", "b.test"], node.Browser!.BlockedHosts.ToArray());
        Assert.Equal(["/browser/headless"], node.Resets);
        Assert.False(AgentSettingsSections.Resolve<BrowserSettings>(new AgentConfig(), node).Headless);

        var bad = Assert.ThrowsAny<Exception>(() => WorkflowRunConfig.Read(JsonDocument.Parse("""[{ "run": { "browser": { "viewportWidth": 5 } } }]""").RootElement));
        Assert.Contains("browser.viewportWidth", bad.Message);
    }

    // --- copies, snapshots and process-local members ----------------------------------------------------------------------------

    [Fact]
    public void CloneAndSnapshot_CarryTheSection_AndTheCopyIsIndependent()
    {
        var hook = new object();
        var config = new AgentConfig().WithBrowser(b => b with { Headless = true, DriverFactory = hook });
        var clone = config.Clone();
        Assert.Equal(config.Browser, clone.Browser);
        Assert.Same(hook, clone.Browser.DriverFactory);   // a process-local member is kept by reference
        config.WithBrowser(b => b with { Headless = false });
        Assert.True(clone.Browser.Headless);

        var run = Run(b => b with { Headless = true, PageHook = hook });
        var captured = AgentRunConfigSnapshot.Capture(run, composition: null)!;
        Assert.Equal(run.Browser, captured.Browser);
        Assert.Same(hook, captured.Browser!.PageHook);
        run.WithBrowser(b => b with { Headless = false });
        Assert.True(captured.Browser.Headless);
        Assert.True(AgentRunConfig.Layer(captured).Browser!.Headless);
    }

    [Fact]
    public void ProcessLocalMembers_AreDescribedAndRefusedAsInCore()
    {
        var factory = new Func<int>(static () => 1);
        var config = new AgentConfig().WithBrowser(b => b with { Headless = true, DriverFactory = factory });

        var part = Assert.Single(AgentConfigCopies.ProcessLocalParts(config));
        Assert.Equal("browser.driverFactory", part.Path);
        var refused = Fails(() => config.ToPortable());
        Assert.Equal("RuntimeOnlyProviderConfiguration", refused.Code);
        Assert.Equal("browser.driverFactory", refused.Path);
        Assert.Equal("RuntimeOnlyProviderConfiguration", Fails(() => HpdAgentConfigSerializer.Serialize(config)).Code);

        var portable = AgentConfigCopies.PortablePart(config);
        Assert.True(portable.Browser.Headless);
        Assert.Null(portable.Browser.DriverFactory);
        Assert.Empty(AgentConfigCopies.ProcessLocalParts(portable));
        Assert.Same(factory, config.Browser.DriverFactory);   // the source keeps its factory
        Assert.NotNull(HpdAgentConfigSerializer.Serialize(config.WithBrowser(b => b with { DriverFactory = null })));
    }

    [Fact]
    public void ProcessLocalMembers_OfARun_AreListedAndCannotTravelInDefaults()
    {
        var run = Run(b => b with { PageHook = new object() });
        var section = RunSections.All.Single(static s => s.Name == "browser");
        Assert.Equal("browser.pageHook", Assert.Single(section.LocalSet(run)).Path);

        var defaults = new SubAgentRunDefaults();
        RunSections.ToDefaults(run, defaults);
        var refused = Fails(() => defaults.Snapshot());
        Assert.Equal("override_not_portable", refused.Code);
        Assert.Equal("descendantDefaults.browser.PageHook", refused.Path);
        // And the run wire form has no member for it.
        Assert.DoesNotContain("pageHook", HpdAgentConfigSerializer.Serialize(run));
    }

    // --- the registry --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Register_IsIdempotent_AndRefusesANameAnotherTypeOrCoreOwns()
    {
        AgentSettingsSections.Register<BrowserSettings>();
        AgentSettingsSections.Register<BrowserSettings>();
        Assert.Single(RunSections.All, static s => s.Name == "browser");

        var taken = Assert.Throws<InvalidOperationException>(AgentSettingsSections.Register<ImpostorBrowser>);
        Assert.Contains("'browser'", taken.Message);
        Assert.Contains(nameof(BrowserSettings), taken.Message);
        Assert.Contains(nameof(ImpostorBrowser), taken.Message);

        var core = Assert.Throws<InvalidOperationException>(AgentSettingsSections.Register<ImpostorVoice>);
        Assert.Contains("'voice'", core.Message);
        Assert.Contains("core already uses", core.Message);
        Assert.Throws<InvalidOperationException>(AgentSettingsSections.Register<BadName>);
        Assert.Single(RunSections.All, static s => s.Name == "browser");
        Assert.DoesNotContain(RunSections.All, static s => s.Name is "voice" && s.GetType().GenericTypeArguments[0] == typeof(ImpostorVoice));
    }

    [Fact]
    public void Describe_ListsRegisteredSectionsWithTheirSchemas_ForTheOpenApiDocument()
    {
        AgentSettingsSections.Register<BrowserSettings>();
        AgentSettingsSections.Register<StorageSettings>();
        var browser = AgentSettingsSections.Describe().Single(static d => d.Name == "browser");
        Assert.True(browser.RunSettable);
        Assert.Equal(typeof(BrowserSettings).FullName, browser.TypeName);
        var properties = browser.Schema["properties"]!.AsObject();
        Assert.True(properties["headless"]!["x-runSettable"]!.GetValue<bool>());
        Assert.False(properties["viewportWidth"]!["x-runSettable"]!.GetValue<bool>());
        Assert.Null(properties["driverFactory"]);   // a process-local member is not on the wire
        Assert.False(AgentSettingsSections.Describe().Single(static d => d.Name == "storage").RunSettable);
        Assert.Equal(AgentSettingsSections.Describe().Select(static d => d.Name).Order(StringComparer.Ordinal), AgentSettingsSections.Describe().Select(static d => d.Name));
    }

    [Fact]
    public void Equality_OfSubAgentDefaults_ComparesTheSections()
    {
        SubAgentRunDefaults Make(bool headless)
        {
            var defaults = new SubAgentRunDefaults();
            RunSections.ToDefaults(Run(b => b with { Headless = headless }), defaults);
            return defaults;
        }
        Assert.Equal(Make(true).ExtensionSettings, Make(true).ExtensionSettings);
        Assert.NotEqual(Make(true).ExtensionSettings, Make(false).ExtensionSettings);
    }
}
