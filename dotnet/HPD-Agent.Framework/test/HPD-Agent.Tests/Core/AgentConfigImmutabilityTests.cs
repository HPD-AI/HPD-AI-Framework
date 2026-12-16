using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.TestToolHarnesses;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>An <see cref="AgentConfig"/> is a value: builders return a new one, and the one they were called on never changes.</summary>
public sealed class AgentConfigImmutabilityTests
{
    private static AgentConfig Assistant() => new()
    {
        Name = "assistant",
        SystemInstructions = "Be brief.",
        MaxAgenticIterations = 5,
        Collapsing = new CollapsingConfig { NeverCollapse = ["Kept"] }
    };

    [Fact]
    public void Builders_ReturnANewConfig_AndLeaveTheOriginalUnchanged()
    {
        var original = Assistant();
        var before = HpdAgentConfigSerializer.Serialize(original);

        var built = original
            .WithName("renamed")
            .WithInstructions("Be thorough.")
            .WithMaxFunctionCallTurns(9)
            .WithToolHarness<NamedWeatherToolHarness>()
            .RequirePermissionFor("Delete")
            .WithCompaction(compaction => compaction with { Automatic = null })
            .WithChatClient(new FakeChatClient());

        Assert.NotSame(original, built);
        Assert.Equal(before, HpdAgentConfigSerializer.Serialize(original));
        Assert.Equal("assistant", original.Name);
        Assert.Empty(original.ToolHarnesses);
        Assert.Null(original.Permissions);
        Assert.Null(original.Clients.Chat);
        Assert.Equal("renamed", built.Name);
        Assert.Single(built.ToolHarnesses);
        Assert.Single(built.Permissions!.Overrides);
        Assert.NotNull(built.Clients.Chat?.Override);
    }

    [Fact]
    public void AMiddleBuilder_DoesNotChangeWhatAnEarlierStepReturned()
    {
        var first = new AgentConfig { Name = "a" }.RequirePermissionFor("One");
        var second = first.RequirePermissionFor("Two");

        Assert.Single(first.Permissions!.Overrides);
        Assert.Equal(2, second.Permissions!.Overrides.Length);
    }

    [Fact]
    public void WithExpressions_CopyTheDefinition_AndShareTheSectionsTheyDoNotChange()
    {
        var assistant = Assistant();

        var variant = assistant with { Name = "variant", MaxAgenticIterations = 2 };

        Assert.Equal("assistant", assistant.Name);
        Assert.Equal(5, assistant.MaxAgenticIterations);
        Assert.Equal("variant", variant.Name);
        Assert.Same(assistant.Collapsing, variant.Collapsing);
        Assert.Equal(assistant, assistant with { });
        Assert.Equal(variant, assistant with { Name = "variant", MaxAgenticIterations = 2 });
    }

    [Fact]
    public void ANestedWith_ChangesOnlyTheCopy()
    {
        var assistant = Assistant();

        var variant = assistant with { Collapsing = assistant.Collapsing! with { NeverCollapse = assistant.Collapsing.NeverCollapse.Add("More") } };

        Assert.Equal(["Kept"], assistant.Collapsing!.NeverCollapse.ToArray());
        Assert.Equal(["Kept", "More"], variant.Collapsing!.NeverCollapse.ToArray());
    }

    [Fact]
    public void ACollectionOfADefinition_CannotBeChangedInPlace()
    {
        var config = Assistant().WithToolHarness<NamedWeatherToolHarness>();

        Assert.False(config.ToolHarnesses.IsDefault);
        var harnesses = config.ToolHarnesses;
        var more = harnesses.Add(new ToolHarnessReference { Name = "Other" });

        Assert.Single(config.ToolHarnesses);
        Assert.Equal(2, more.Length);
    }

    [Fact]
    public void AChildBuiltWithWith_HasTheParentsDefinitionExceptWhatTheChildChanges()
    {
        var parent = Assistant().WithToolHarness<NamedWeatherToolHarness>().RequirePermissionFor("Delete");
        var parentBefore = HpdAgentConfigSerializer.Serialize(parent);

        // How a subagent's definition is made from its parent's: the parent with the members the child sets.
        var child = parent with { EnableParentCommunication = parent.EnableParentCommunication ?? true };

        Assert.Equal(parentBefore, HpdAgentConfigSerializer.Serialize(parent));
        Assert.Null(parent.EnableParentCommunication);
        Assert.True(child.EnableParentCommunication);
        Assert.Equal(parent with { EnableParentCommunication = true }, child);
        Assert.Same(parent.Permissions, child.Permissions);
        Assert.Equal(parent.ToolHarnesses.ToArray(), child.ToolHarnesses.ToArray());
    }
}
