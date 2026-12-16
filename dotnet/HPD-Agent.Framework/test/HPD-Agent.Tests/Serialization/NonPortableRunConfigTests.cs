using System.Reflection;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Events;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Serialization;

public sealed class NonPortableRunConfigTests
{
    // Client families are refused by the process-local walk; every other [JsonIgnore] member must be listed.
    [Fact]
    public void EveryIgnoredPublicRunConfigMember_IsRefusedBySerialize()
    {
        var ignored = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var property in PublicProperties(typeof(AgentRunConfig)))
        {
            if (IsIgnored(property))
                ignored.Add(Camel(property.Name));
            else if (property.PropertyType.Name.EndsWith("SettingsOverrides", StringComparison.Ordinal)
                     && property.PropertyType.Assembly.GetType(
                         property.PropertyType.Namespace + "." + property.PropertyType.Name[..^"Overrides".Length]) is { } settings)
            {
                // A run-only concern is declared once, on its settings record; the process-local members are marked there.
                foreach (var nested in PublicProperties(settings))
                    if (IsIgnored(nested))
                        ignored.Add($"{Camel(property.Name)}.{Camel(nested.Name)}");
            }
        }
        foreach (var property in typeof(SubAgentRunConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            if (IsIgnored(property))
                ignored.Add(Camel(property.Name));

        var refused = new SortedSet<string>(
            AgentInputCodec.NonPortableRunConfigMembers.Select(static member => member.Path),
            StringComparer.Ordinal);

        Assert.Equal(ignored, refused);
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
                Streaming = new StreamingSettingsOverrides { Callback = (Func<AgentEvent, Task>)(static _ => Task.CompletedTask) }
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
                    Context = new AgentContextSettingsOverrides { SharedProperties = new HashSet<string> { "x" } }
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
            RunConfig = new AgentRunConfig { Streaming = new StreamingSettingsOverrides() }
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
