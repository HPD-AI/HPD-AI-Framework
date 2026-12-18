using System.Reflection;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Serialization;

public sealed class NonPortableRunConfigTests
{
    /// <summary>Every process-local settings member a run can carry, with how to set it. The walk over the settings sections refuses each; this list is checked against the members the records declare.</summary>
    private static readonly Dictionary<string, Action<AgentRunConfig>> SettingsMembers = new(StringComparer.Ordinal)
    {
        ["tools.mode"] = static run => run.Tools = new AgentToolsSettings { Mode = ChatToolMode.RequireAny },
        ["tools.additional"] = static run => run.Tools = new AgentToolsSettings { Additional = [AIFunctionFactory.Create(() => "x", "X")] },
        ["tools.clientAppProviders"] = static run => run.Tools = new AgentToolsSettings { ClientAppProviders = [new HPD.Agent.ClientTools.ClientAppProviderReference { Name = "app" }] },
        ["context.sharedProperties"] = static run => run.Context = new AgentContextSettings { SharedProperties = new HashSet<string> { "x" } },
        ["streaming.callback"] = static run => run.Streaming = new StreamingSettings { Callback = static _ => Task.CompletedTask },
    };

    // Client families are refused by the process-local walk; every other [JsonIgnore] member must be listed, and every process-local member
    // a settings section declares is refused by the walk over the sections.
    [Fact]
    public void EveryIgnoredPublicRunConfigMember_IsRefusedBySerialize()
    {
        var ignored = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var property in PublicProperties(typeof(AgentRunConfig)))
            if (IsIgnored(property))
                ignored.Add(Camel(property.Name));
        foreach (var property in typeof(SubAgentRunConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            if (IsIgnored(property))
                ignored.Add(Camel(property.Name));

        var refused = new SortedSet<string>(
            AgentInputCodec.NonPortableRunConfigMembers.Select(static member => member.Path),
            StringComparer.Ordinal);

        Assert.Equal(ignored, refused);
    }

    [Fact]
    public void EveryProcessLocalSettingsMember_OfARunSection_HasACaseHere()
    {
        var declared = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var property in PublicProperties(typeof(AgentRunConfig)))
        {
            var type = property.PropertyType;
            if (!type.IsClass || type.GetCustomAttribute<AgentConfigAttribute>() is null || type == typeof(ClientsSettings))
                continue;
            foreach (var nested in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                if (nested.GetCustomAttribute<ProcessLocalAttribute>() is { OutOfBand: false })
                    declared.Add($"{Camel(property.Name)}.{Camel(nested.Name)}");
        }

        Assert.Equal(declared, new SortedSet<string>(SettingsMembers.Keys, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("tools.mode")]
    [InlineData("tools.additional")]
    [InlineData("tools.clientAppProviders")]
    [InlineData("context.sharedProperties")]
    [InlineData("streaming.callback")]
    public void Serialize_RefusesEachProcessLocalSettingsMember_WithItsPath(string member)
    {
        var run = new AgentRunConfig();
        SettingsMembers[member](run);
        var codec = new AgentInputCodec(ProviderComposition.Create([]));
        var input = new UserMessagesInputEvent { Messages = [new ChatMessage(ChatRole.User, "hi")], RunConfig = run };

        var error = Assert.Throws<AgentRunConfigurationException>(() => codec.Serialize(input));

        Assert.Equal("runConfig." + member, error.Path);
    }

    [Fact]
    public void Serialize_RefusesRunConfigWithNonPortableMember()
    {
        var codec = new AgentInputCodec(ProviderComposition.Create([]));
        var input = new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hi")],
            RunConfig = new AgentRunConfig
            {
                Streaming = new StreamingSettings { Callback = static _ => Task.CompletedTask }
            }
        };

        var error = Assert.Throws<AgentRunConfigurationException>(() => codec.Serialize(input));

        Assert.Equal("runConfig.streaming.callback", error.Path);
    }

    [Fact]
    public void Serialize_RefusesSubAgentRunConfigWithNonPortableMember()
    {
        var codec = new AgentInputCodec(ProviderComposition.Create([]));
        var input = new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hi")],
            SubAgentRunConfigs =
            [
                new SubAgentRunConfig
                {
                    Target = SubAgentTarget.All,
                    Context = new AgentContextSettings { SharedProperties = new HashSet<string> { "x" } }
                }
            ]
        };

        var error = Assert.Throws<AgentRunConfigurationException>(() => codec.Serialize(input));

        Assert.Equal("subAgentRunConfigs[0].context.sharedProperties", error.Path);
    }

    [Fact]
    public void Serialize_AcceptsPortableRunConfig()
    {
        var codec = new AgentInputCodec(ProviderComposition.Create([]));
        var input = new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hi")],
            RunConfig = new AgentRunConfig { Streaming = new StreamingSettings() }
        };

        Assert.Contains("\"runConfig\"", codec.Serialize(input));
    }

    private static IEnumerable<PropertyInfo> PublicProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static property => property.GetMethod?.IsPublic == true);

    private static bool IsIgnored(PropertyInfo property) =>
        property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always };

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
