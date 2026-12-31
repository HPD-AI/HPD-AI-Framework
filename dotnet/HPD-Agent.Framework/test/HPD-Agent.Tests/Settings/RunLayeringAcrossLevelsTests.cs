using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.ClientTools;
using HPD.Agent.Goals;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using HPD.Agent.Workflows;
using HPD.Environment.Contracts;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>
/// Every section registered in <see cref="RunSections.All"/> layers the same way at every level: the agent
/// definition, then sub-agent defaults, the parent run, the workflow's settings, the node's settings and the invocation. One table row per
/// section drives each test, so a section added to the registry without a row fails <see cref="Table_CoversEveryRegisteredSection"/>.
/// </summary>
public class RunLayeringAcrossLevelsTests
{
    // A layer's value is a number: the definition is 0 and each higher layer a larger one. Two-valued members (a bool, an enum of two)
    // cannot count, so their code is the layer's parity.
    private sealed class Row
    {
        public required RunSection Section { get; init; }
        public required Action<AgentRunConfig, int> Apply { get; init; }
        public required Func<AgentRunConfig, int?> Effective { get; init; }
        public required Func<int, int> Code { get; init; }
        public required string Pointer { get; init; }
        /// <summary>A section of limits (Combine.Limit) has no member a reset can lift.</summary>
        public bool Resettable { get; init; } = true;
        public string Name => Section.Name;
        public override string ToString() => Name;

        public AgentRunConfig Run(int layer) { var run = new AgentRunConfig(); Apply(run, layer); return run; }
        public SubAgentRunConfig SubAgent(int layer) { var run = new SubAgentRunConfig(); Apply(run, layer); return run; }
        public AgentRunConfig Reset() => new() { Resets = [Pointer] };
        public SubAgentRunDefaults Defaults(int layer) { var defaults = new SubAgentRunDefaults(); RunSections.ToDefaults(Run(layer), defaults); return defaults; }
        public SubAgentRunDefaults ResetDefaults() { var defaults = new SubAgentRunDefaults(); RunSections.ToDefaults(Reset(), defaults); return defaults; }
    }

    private static Row Make<T>(RunSection<T> section, Func<int, T> value, Func<T, int?> read, string pointer, Func<int, int>? code = null, bool resettable = true)
        where T : class, ISettings<T>, new() => new()
    {
        Section = section,
        Apply = (run, layer) => section.Set(run, value(layer)),
        Effective = run => read(section.Resolve(value(0), run)),
        Code = code ?? (static layer => layer),
        Pointer = pointer,
        Resettable = resettable
    };

    private static int Parity(int layer) => layer % 2;
    private static int Number(object? value) => value switch { JsonElement json => json.GetInt32(), int number => number, _ => Convert.ToInt32(value) };

    private static AutomaticCompactionPolicy Policy(int turns) => new()
    {
        Trigger = new TurnCountCompactionTrigger(turns),
        Compaction = new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() }
    };

    private static readonly Row[] Rows =
    [
        Make(RunSections.ToolOutputs, static layer => new ToolOutputSettings { MaxInlineResultBytes = 100 + layer }, static value => (int?)value.MaxInlineResultBytes - 100, "/toolOutputs/maxInlineResultBytes"),
        Make(RunSections.ToolInputs, static layer => new ToolInputSettings { Default = layer % 2 == 1 ? InputSchemaMode.Compact : InputSchemaMode.Full }, static value => value.Default == InputSchemaMode.Compact ? 1 : 0, "/toolInputs/default", Parity),
        Make(RunSections.Voice, static layer => new VoiceSettings { Turn = new VoiceTurnSettings { CompleteThreshold = layer / 10.0 } }, static value => (int?)Math.Round(value.Turn.CompleteThreshold * 10), "/voice/turn/completeThreshold"),
        Make(RunSections.Compaction, static layer => new CompactionSettings { Automatic = Policy(10 + layer) }, static value => (value.Automatic?.Trigger as TurnCountCompactionTrigger)?.Turns - 10, "/compaction/automatic"),
        Make(RunSections.Collapsing, static layer => new CollapsingSettings { EnableErrorRecovery = layer % 2 == 1 }, static value => value.EnableErrorRecovery ? 1 : 0, "/collapsing/enableErrorRecovery", Parity),
        Make(RunSections.Clients, static layer => new ClientsSettings { Chat = new ChatClientSettings { Temperature = layer / 10.0 } }, static value => (int?)Math.Round((double)value.Chat.Temperature! * 10), "/clients/chat/temperature"),
        Make(RunSections.SystemInstructions, static layer => new SystemInstructionsSettings { Append = $"l{layer}" }, static value => int.Parse(value.Append![1..]), "/systemInstructions/append"),
        Make(RunSections.Tools, static layer => new AgentToolsSettings { ClientInput = new AgentClientInput { ExpandedContainers = new HashSet<string> { $"c{layer}" } } }, static value => int.Parse(value.ClientInput!.ExpandedContainers!.Single()[1..]), "/tools/clientInput"),
        Make(RunSections.Context, static layer => new AgentContextSettings { Properties = ImmutableDictionary<string, object>.Empty.Add("layer", layer) }, static value => Number(value.Properties!["layer"]), "/context/properties"),
        Make(RunSections.Streaming, static layer => new StreamingSettings { CoalesceDeltas = layer % 2 == 1 }, static value => value.CoalesceDeltas ? 1 : 0, "/streaming/coalesceDeltas", Parity),
        Make(RunSections.Security, static layer => new AgentSecuritySettings { Approval = layer % 2 == 1 ? AgentApprovalPolicy.AutoApprove : AgentApprovalPolicy.ReviewProtectedActions }, static value => value.Approval == AgentApprovalPolicy.AutoApprove ? 1 : 0, "/security/approval", Parity),
        Make(RunSections.Goals, static layer => new GoalSettings { Policies = new GoalPolicySettings { Completion = $"p{layer}" } }, static value => int.Parse(value.Policies.Completion[1..]), "/goals/policies/completion"),
        Make(RunSections.ToolGraph, static layer => new ToolGraphSettings { MaxSteps = 10 + layer }, static value => value.MaxSteps - 10, "/toolGraph/maxSteps"),
        // Each layer grants one folder fewer than the layer below: the lesser wins, so the highest layer still decides.
        Make(RunSections.Environment, static layer => new EnvironmentSettings { Files = AgentFileAccess.For(Enumerable.Range(layer, 10 - layer).Select(static folder => KeyValuePair.Create($"f{folder}", FolderAccess.ReadOnly))) },
            static value => 10 - value.Files!.Folders.Count, "/environment/files", resettable: false),
        // A section declared in a library outside core (HPD-Agent.ExternalSettings.Fixture) is in the registry beside the core ones and layers at every level the same way.
        Make(ExtensionSections.Register<HPD.Agent.ExternalSettings.Fixture.BrowserSettings>().Run!, static layer => new HPD.Agent.ExternalSettings.Fixture.BrowserSettings { PageTimeoutSeconds = layer },
            static value => value.PageTimeoutSeconds, "/browser/pageTimeoutSeconds"),
    ];

    public static IEnumerable<object[]> Sections => Rows.Select(static row => new object[] { row.Name });
    public static IEnumerable<object[]> DefaultsSections => Rows.Where(static row => row.Section.InDefaults).Select(static row => new object[] { row.Name });

    public static IEnumerable<object[]> ResettableSections => Rows.Where(static row => row.Resettable).Select(static row => new object[] { row.Name });
    public static IEnumerable<object[]> ResettableDefaultsSections => Rows.Where(static row => row.Resettable && row.Section.InDefaults).Select(static row => new object[] { row.Name });

    private static Row RowOf(string name) => Rows.Single(row => row.Name == name);
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);
    private static List<string> R(params string[] items) => [.. items];

    [Fact]
    public void Table_CoversEveryRegisteredSection()
    {
        Assert.Equal(RunSections.All.Select(static section => section.Name).Order(StringComparer.Ordinal), Rows.Select(static row => row.Name).Order(StringComparer.Ordinal));
        // Descendant defaults carry every section but the provider clients, which propagation scopes and client inheritance decide.
        Assert.Equal(["clients"], RunSections.All.Where(static section => !section.InDefaults).Select(static section => section.Name));
    }

    [Theory, MemberData(nameof(Sections))]
    public void Definition_IsWhatAnEmptyRunResolvesTo(string name)
    {
        var row = RowOf(name);
        Assert.Equal(row.Code(0), row.Effective(new AgentRunConfig()));
    }

    // --- sub-agent defaults -------------------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(DefaultsSections))]
    public void DescendantDefaults_SharedThenExact_ReachTheChildRunAboveTheDefinition(string name)
    {
        var row = RowOf(name);
        SubAgentRunConfig Entry(SubAgentRunDefaults? defaults) => new() { DescendantDefaults = defaults };
        int? Child(SubAgentRunDefaults? shared, SubAgentRunDefaults? exact)
        {
            var merged = SubAgentRunConfigurations.Merge(Entry(shared), Entry(exact), composition: null).DescendantDefaults;
            return merged is null ? row.Effective(new AgentRunConfig()) : row.Effective(merged.CreateRun());
        }

        Assert.Equal(row.Code(0), Child(null, null));
        Assert.Equal(row.Code(1), Child(row.Defaults(1), null));
        Assert.Equal(row.Code(2), Child(null, row.Defaults(2)));
        Assert.Equal(row.Code(3), Child(row.Defaults(1), row.Defaults(3)));
        Assert.Equal(row.Code(4), Child(row.Defaults(3), row.Defaults(4)));
    }

    [Theory, MemberData(nameof(DefaultsSections))]
    public void DescendantDefaults_LayerLikeRunLayers_AndKeepWhatTheyDoNotSet(string name)
    {
        var row = RowOf(name);
        var shared = row.Defaults(1);
        shared.AllowUserQuestions = true;
        var layered = shared.Layer(new SubAgentRunDefaults());
        Assert.True(layered.AllowUserQuestions);
        Assert.Equal(row.Code(1), row.Effective(layered.CreateRun()));
        Assert.Equal(row.Code(2), row.Effective(new SubAgentRunDefaults().Layer(row.Defaults(2)).CreateRun()));
    }

    [Fact]
    public void DescendantDefaults_ReachTheGrandchildOfTheChild()
    {
        var row = RowOf("voice");
        var childRun = SubAgentRunConfigurations.Merge(new SubAgentRunConfig { DescendantDefaults = row.Defaults(3) }, null, composition: null);
        var grandchild = SubAgentRuntime.CreateDescendantRunConfig(childRun)!;
        Assert.Equal(row.Code(3), row.Effective(grandchild));
        Assert.NotNull(grandchild.DescendantDefaults);   // and on to the next level
        Assert.Equal(row.Code(3), row.Effective(SubAgentRuntime.CreateDescendantRunConfig(grandchild)!));
    }

    // --- sub-agent run configurations ---------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Sections))]
    public void SubAgentEntries_ExactOverlaysShared(string name)
    {
        var row = RowOf(name);
        int? Child(SubAgentRunConfig? shared, SubAgentRunConfig? exact) => row.Effective(SubAgentRunConfigurations.Merge(shared, exact, composition: null));

        Assert.Equal(row.Code(0), Child(new SubAgentRunConfig(), new SubAgentRunConfig()));
        Assert.Equal(row.Code(1), Child(row.SubAgent(1), new SubAgentRunConfig()));
        Assert.Equal(row.Code(2), Child(new SubAgentRunConfig(), row.SubAgent(2)));
        Assert.Equal(row.Code(4), Child(row.SubAgent(3), row.SubAgent(4)));
    }

    [Theory, MemberData(nameof(Sections))]
    public void ParentRun_OnlyItsSecurityAndEnvironmentReachTheChild_BeneathTheChildsOwn(string name)
    {
        var row = RowOf(name);
        int? Child(AgentRunConfig? parent, AgentRunConfig child)
        {
            SubAgentRuntime.InheritControllerBoundary(child, parent);
            return row.Effective(child);
        }

        var inherits = name is "security" or "environment" ? 1 : 0;
        Assert.Equal(row.Code(inherits), Child(row.Run(1), new AgentRunConfig()));
        Assert.Equal(row.Code(2), Child(row.Run(1), row.Run(2)));
        Assert.Equal(row.Code(0), Child(null, new AgentRunConfig()));
    }

    // --- workflow, node and invocation --------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(Sections))]
    public void WorkflowStack_EachLaterLayerWins(string name)
    {
        var row = RowOf(name);
        // The workflow's settings, the node's, then the entries for every node and for the node, as a workflow run layers them.
        AgentRunConfig Stack(params AgentRunConfig?[] layers) => AgentRunConfig.Layer(layers[0], layers[1], AgentRunConfig.Layer(layers[2], layers[3]));

        Assert.Equal(row.Code(0), row.Effective(Stack(null, null, null, null)));
        Assert.Equal(row.Code(1), row.Effective(Stack(row.Run(1), null, null, null)));
        Assert.Equal(row.Code(2), row.Effective(Stack(row.Run(1), row.Run(2), null, null)));
        Assert.Equal(row.Code(3), row.Effective(Stack(row.Run(1), row.Run(2), row.Run(3), null)));
        Assert.Equal(row.Code(4), row.Effective(Stack(row.Run(1), row.Run(2), row.Run(3), row.Run(4))));
        Assert.Equal(row.Code(4), row.Effective(Stack(null, null, null, row.Run(4))));
    }

    [Theory, MemberData(nameof(Sections))]
    public void WorkflowEntryJson_ReadsEverySectionWithTheStrictReaders(string name)
    {
        var row = RowOf(name);
        var run = HpdAgentConfigSerializer.Serialize(row.Run(3));
        var read = WorkflowRunConfig.Read(JsonDocument.Parse($$"""[{ "node": "n", "run": {{run}} }]""").RootElement);
        Assert.Equal("n", read.Single().Target.NodeId);
        Assert.Equal(row.Code(3), row.Effective(read.Single()));

        // A member the section does not have, a stale section field and a definition-only member are refused, with the path.
        var section = name;
        var unknown = Assert.ThrowsAny<Exception>(() => WorkflowRunConfig.Read(JsonDocument.Parse($$"""[{ "run": { "{{section}}": { "noSuchMember": 1 } } }]""").RootElement));
        Assert.Contains("noSuchMember", unknown.Message);
        Assert.ThrowsAny<Exception>(() => WorkflowRunConfig.Read(JsonDocument.Parse("""[{ "run": {}, "toolOutputs": {} }]""").RootElement));
    }

    // --- resets ---------------------------------------------------------------------------------------------------------------------

    [Theory, MemberData(nameof(ResettableDefaultsSections))]
    public void Reset_InDescendantDefaults_ReturnsTheMemberToTheDefinition(string name)
    {
        var row = RowOf(name);
        var merged = SubAgentRunConfigurations.Merge(
            new SubAgentRunConfig { DescendantDefaults = row.Defaults(1) },
            new SubAgentRunConfig { DescendantDefaults = row.ResetDefaults() }, composition: null).DescendantDefaults!;
        Assert.Equal([row.Pointer], merged.Resets);
        var child = merged.CreateRun();
        Assert.Equal([row.Pointer], child.Resets);
        Assert.Equal(row.Code(0), row.Effective(child));

        // A value above the reset wins again, and the reset it supersedes is not kept.
        var restored = SubAgentRunConfigurations.Merge(
            new SubAgentRunConfig { DescendantDefaults = merged },
            new SubAgentRunConfig { DescendantDefaults = row.Defaults(3) }, composition: null).DescendantDefaults!;
        Assert.Null(restored.Resets);
        Assert.Equal(row.Code(3), row.Effective(restored.CreateRun()));
    }

    [Theory, MemberData(nameof(ResettableSections))]
    public void Reset_InSubAgentEntries_ReturnsTheMemberToTheDefinition(string name)
    {
        var row = RowOf(name);
        var exact = new SubAgentRunConfig { Resets = [row.Pointer] };
        var merged = SubAgentRunConfigurations.Merge(row.SubAgent(1), exact, composition: null);
        Assert.Equal([row.Pointer], merged.Resets);
        Assert.Equal(row.Code(0), row.Effective(merged));
        // A reset below a value and a value above it: the value wins and no reset is left.
        var again = SubAgentRunConfigurations.Merge(merged, row.SubAgent(2), composition: null);
        Assert.Null(again.Resets);
        Assert.Equal(row.Code(2), row.Effective(again));
    }

    [Theory, MemberData(nameof(ResettableSections))]
    public void Reset_InAWorkflowStack_ReturnsTheMemberToTheDefinition_AndAHigherValueWinsAgain(string name)
    {
        var row = RowOf(name);
        var reset = AgentRunConfig.Layer(row.Run(1), row.Run(2), row.Reset());
        Assert.Equal([row.Pointer], reset.Resets);
        Assert.Equal(row.Code(0), row.Effective(reset));

        var entries = AgentRunConfig.Layer(row.Reset(), row.Run(4));
        Assert.Null(entries.Resets);
        Assert.Equal(row.Code(4), row.Effective(AgentRunConfig.Layer(row.Run(1), row.Run(2), entries)));

        // A reset in an entry that a deeper layer then sets again, kept apart from the lower layers as a workflow keeps entries.
        Assert.Equal(row.Code(0), row.Effective(AgentRunConfig.Layer(row.Run(1), AgentRunConfig.Layer(row.Run(2), row.Reset()))));
        Assert.Equal(row.Code(3), row.Effective(AgentRunConfig.Layer(row.Run(1), AgentRunConfig.Layer(row.Reset(), row.Run(3)))));
    }

    [Theory, MemberData(nameof(ResettableSections))]
    public void Reset_AcrossTheWholeChain_SurvivesTheWireAtEveryLevel(string name)
    {
        var row = RowOf(name);
        var json = HpdAgentConfigSerializer.Serialize(row.Reset());
        var read = WorkflowRunConfig.Read(JsonDocument.Parse($$"""[{ "node": "n", "run": {{json}} }]""").RootElement).Single();
        Assert.Equal([row.Pointer], read.Resets);
        Assert.Equal(row.Code(0), row.Effective(AgentRunConfig.Layer(row.Run(1), row.Run(2), read)));
    }

    // --- narrowing survives a reset -------------------------------------------------------------------------------------------------

    private sealed record NarrowCase(string Name, Func<AgentRunConfig> Narrowed, string Pointer, string UnrelatedPointer, Func<AgentRunConfig, bool> Holds)
    {
        public override string ToString() => Name;
    }

    private static readonly NarrowCase[] Narrow =
    [
        new("security.permissionOverrides", static () => new AgentRunConfig { Security = new AgentSecuritySettings { PermissionOverrides = [new(new PermissionOverrideSelector("Delete"), true)] } },
            "/security/permissionOverrides", "/security/approval", static run => run.Security!.PermissionOverrides.Length == 1),
        new("security.sandbox.escape", static () => new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } },
            "/security/sandbox/escape", "/security/approval", static run => run.Security!.Sandbox.Escape == AgentSandboxEscapePolicy.Deny),
        new("security.sandbox", static () => new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } },
            "/security/sandbox", "/security/approval", static run => run.Security!.Sandbox.Escape == AgentSandboxEscapePolicy.Deny),
        new("goals.toolAccess", static () => new AgentRunConfig { Goals = new GoalSettings { Policies = new GoalPolicySettings(), ToolAccess = GoalToolAccess.ReadOnly } },
            "/goals/toolAccess", "/goals/policies/completion", static run => run.Goals!.ToolAccess == GoalToolAccess.ReadOnly),
        new("toolGraph.excludedTools", static () => new AgentRunConfig { ToolGraph = new ToolGraphSettings { ExcludedTools = ["x"] } },
            "/toolGraph/excludedTools", "/toolGraph/maxSteps", static run => run.ToolGraph!.ExcludedTools.SequenceEqual(["x"])),
        new("environment.commands", static () => new AgentRunConfig { Environment = new EnvironmentSettings { Commands = false } },
            "/environment/commands", "/toolGraph/maxSteps", static run => run.Environment!.Commands == false),
    ];

    public static IEnumerable<object[]> NarrowCases => Narrow.Select(static item => new object[] { item.Name });
    private static NarrowCase NarrowOf(string name) => Narrow.Single(item => item.Name == name);

    [Theory, MemberData(nameof(NarrowCases))]
    public void Narrowing_ALowerLayerMade_IsNotLostToAHigherLayersReset_InAWorkflowStack(string name)
    {
        var item = NarrowOf(name);
        var reset = new AgentRunConfig { Resets = [item.Pointer] };
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(item.Narrowed(), reset)).Code);
        // Nor when entries are stacked first, as a workflow stacks them.
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(AgentRunConfig.Layer(item.Narrowed(), new AgentRunConfig()), reset)).Code);

        // A reset of another member leaves the narrowing in place.
        var kept = AgentRunConfig.Layer(item.Narrowed(), new AgentRunConfig { Resets = [item.UnrelatedPointer] });
        Assert.True(item.Holds(kept));
        Assert.Equal([item.UnrelatedPointer], kept.Resets);
    }

    [Theory, MemberData(nameof(NarrowCases))]
    public void Narrowing_ALowerLayerMade_IsNotLostToAHigherLayersReset_InSubAgentEntriesAndDefaults(string name)
    {
        var item = NarrowOf(name);
        var narrowed = AgentRunConfigSnapshot.Promote(item.Narrowed());
        var reset = new SubAgentRunConfig { Resets = [item.Pointer] };
        Assert.Equal("override_narrow_violation", Fails(() => SubAgentRunConfigurations.Merge(narrowed, reset, composition: null)).Code);

        var lowerDefaults = new SubAgentRunDefaults();
        RunSections.ToDefaults(item.Narrowed(), lowerDefaults);
        var resetDefaults = new SubAgentRunDefaults { Resets = [item.Pointer] };
        Assert.Equal("override_narrow_violation", Fails(() => lowerDefaults.Layer(resetDefaults)).Code);
        Assert.Equal("override_narrow_violation", Fails(() => SubAgentRunConfigurations.Merge(
            new SubAgentRunConfig { DescendantDefaults = lowerDefaults }, new SubAgentRunConfig { DescendantDefaults = resetDefaults }, composition: null)).Code);

        var kept = lowerDefaults.Layer(new SubAgentRunDefaults { Resets = [item.UnrelatedPointer] }).CreateRun();
        Assert.True(item.Holds(kept));
    }

    [Theory, MemberData(nameof(NarrowCases))]
    public void Narrowing_TheParentMade_IsNotLostToTheChildsReset(string name)
    {
        var item = NarrowOf(name);
        if (!name.StartsWith("security", StringComparison.Ordinal) && !name.StartsWith("environment", StringComparison.Ordinal)) return;   // nothing else reaches a child
        var child = new AgentRunConfig { Resets = [item.Pointer] };
        Assert.Equal("override_narrow_violation", Fails(() => SubAgentRuntime.InheritControllerBoundary(child, item.Narrowed())).Code);

        var other = new AgentRunConfig { Resets = [item.UnrelatedPointer] };
        SubAgentRuntime.InheritControllerBoundary(other, item.Narrowed());
        Assert.True(item.Holds(other));
    }

    [Theory, MemberData(nameof(NarrowCases))]
    public void Narrowing_TheDefinitionMade_SurvivesAReset(string name)
    {
        var item = NarrowOf(name);
        var run = new AgentRunConfig { Resets = [item.Pointer] };
        // A reset returns the member to the definition's value, which is itself the narrowed one.
        switch (name)
        {
            case "goals.toolAccess": Assert.Equal(GoalToolAccess.ReadOnly, RunSections.Goals.Resolve(item.Narrowed().Goals, run).ToolAccess); break;
            case "environment.commands": Assert.False(RunSections.Environment.Resolve(item.Narrowed().Environment, run).Commands); break;
            case "toolGraph.excludedTools": Assert.Equal(["x"], RunSections.ToolGraph.Resolve(item.Narrowed().ToolGraph, run).ExcludedTools.ToArray()); break;
            default: Assert.True(item.Holds(new AgentRunConfig { Security = RunSections.Security.Resolve(item.Narrowed().Security, run) })); break;
        }
    }

    [Fact]
    public void Narrowing_AMultiSegmentResetIsParsedAtEveryLevel_AndANarrowedGroupRefusesItsWholeReset()
    {
        var lower = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } };
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(lower, new AgentRunConfig { Resets = ["/security/sandbox"] })).Code);
        // A reset of the group where nothing narrowed is kept as given.
        var plain = AgentRunConfig.Layer(new AgentRunConfig { Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove } }, new AgentRunConfig { Resets = ["/security/sandbox"] });
        Assert.Equal(["/security/sandbox"], plain.Resets);
        Assert.Equal("override_reset_unknown", Fails(() => AgentRunConfig.Layer(lower, new AgentRunConfig { Resets = ["/security/sandbox/nope"] })).Code);
    }

    // --- defaults are validated like a run ------------------------------------------------------------------------------------------

    [Fact]
    public void Defaults_RefuseWhatARunRefuses_AndWhatTheyCannotCarry()
    {
        Assert.Equal("override_reset_unknown", Fails(() => new SubAgentRunDefaults { Resets = ["/clients/chat/temperature"] }.Snapshot()).Code);
        Assert.Equal("override_reset_unknown", Fails(() => new SubAgentRunDefaults { Resets = ["/nope/x"] }.Snapshot()).Code);
        Assert.Equal("override_reset_invalid", Fails(() => new SubAgentRunDefaults { Resets = ["/toolOutputs"] }.Snapshot()).Code);
        Assert.Equal("override_not_overridable", Fails(() => new SubAgentRunDefaults { Collapsing = new CollapsingSettings { Enabled = false } }.Snapshot()).Code);
        // A layer that both sets and resets a member is refused when it is layered, as a run's is.
        Assert.Equal("override_reset_conflict", Fails(() => new SubAgentRunDefaults().Layer(new SubAgentRunDefaults
        {
            ToolOutputs = new ToolOutputSettings { MaxInlineResultBytes = 5 },
            Resets = ["/toolOutputs/maxInlineResultBytes"]
        })).Code);
        // A process-local member has no wire form, so it cannot travel with defaults.
        Assert.Equal("override_not_portable", Fails(() => new SubAgentRunDefaults { Streaming = new StreamingSettings { Callback = static _ => Task.CompletedTask } }.Snapshot()).Code);
    }

    [Fact]
    public void Defaults_WireFormat_IsStrictAndRoundTripsEverySectionAndTheResets()
    {
        var defaults = new SubAgentRunDefaults();
        foreach (var row in Rows.Where(static row => row.Section.InDefaults))
        {
            var run = row.Run(2);
            RunSections.ToDefaults(AgentRunConfig.Layer(RunSections.FromDefaults(defaults), run), defaults);
        }
        defaults.Resets = ["/voice/turn/completeSilence"];
        var json = JsonSerializer.Serialize(defaults, HPD.Agent.Serialization.AgentEventJsonContext.Default.SubAgentRunDefaults);
        var back = JsonSerializer.Deserialize(json, HPD.Agent.Serialization.AgentEventJsonContext.Default.SubAgentRunDefaults)!;
        Assert.Equal(["/voice/turn/completeSilence"], back.Resets);
        foreach (var row in Rows.Where(static row => row.Section.InDefaults))
            Assert.Equal(row.Code(2), row.Effective(RunSections.FromDefaults(back)));

        var unknown = Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize("""{ "voice": { "noSuchMember": 1 } }""", HPD.Agent.Serialization.AgentEventJsonContext.Default.SubAgentRunDefaults));
        Assert.Contains("noSuchMember", unknown.Message);
        Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize("""{ "voice": { "greeting": "hi" } }""", HPD.Agent.Serialization.AgentEventJsonContext.Default.SubAgentRunDefaults));
    }

    [Fact]
    public void ACapturedRun_KeepsEverySectionAndItsResets()
    {
        var run = new AgentRunConfig();
        foreach (var row in Rows) row.Apply(run, 2);
        run.Resets = [];
        var captured = AgentRunConfigSnapshot.Capture(run, composition: null)!;
        var promoted = AgentRunConfigSnapshot.Promote(captured);
        foreach (var row in Rows)
        {
            Assert.Equal(row.Code(2), row.Effective(captured));
            Assert.Equal(row.Code(2), row.Effective(promoted));
        }
        Assert.Equal(R("/toolOutputs/maxInlineResultBytes"), AgentRunConfigSnapshot.Promote(new AgentRunConfig { Resets = R("/toolOutputs/maxInlineResultBytes") }).Resets);
    }
}
