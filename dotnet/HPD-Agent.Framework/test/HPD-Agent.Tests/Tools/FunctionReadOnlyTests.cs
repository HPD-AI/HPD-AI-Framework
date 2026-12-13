using System.Collections.ObjectModel;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.TestToolHarnesses;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Tools;

public class FunctionReadOnlyTests
{
    private static HPDAIFunctionFactory.HPDAIFunction Create(
        bool readOnly = false,
        ReplayPolicy replay = ReplayPolicy.Never,
        AIFunctionOperationContract? contract = null) =>
        Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("ok"),
            new HPDAIFunctionFactoryOptions
            {
                Name = "f",
                ReadOnly = readOnly,
                Replay = replay,
                OperationContract = contract,
                SchemaProvider = contract is null ? null : () => ActionSchema
            }));

    private static readonly System.Text.Json.JsonElement ActionSchema = System.Text.Json.JsonDocument.Parse(
        """
        {"type":"object","properties":{"request":{"oneOf":[
          {"type":"object","properties":{"action":{"type":"string","const":"read"}},"required":["action"]},
          {"type":"object","properties":{"action":{"type":"string","const":"write"}},"required":["action"]}
        ]}},"required":["request"]}
        """).RootElement.Clone();

    [Fact]
    public void Undeclared_IsFalse()
    {
        Assert.False(new HPDAIFunctionFactoryOptions().ReadOnly);
        Assert.False(FunctionReadOnly.Resolve(Create()));
    }

    [Fact]
    public void Idempotent_DoesNotEstablishReadOnly()
    {
        Assert.False(FunctionReadOnly.Resolve(Create(replay: ReplayPolicy.Idempotent)));
    }

    [Fact]
    public void Declared_IsTrue_AndSurvivesMetadataProjection()
    {
        var function = Create(readOnly: true);
        Assert.True(FunctionReadOnly.Resolve(function));
        Assert.True(FunctionReadOnly.Resolve(function.ProjectMetadata(new Dictionary<string, object?>())));
    }

    [Fact]
    public void ExternalFunction_IsFalse()
    {
        var external = AIFunctionFactory.Create(() => "x", "ext");
        Assert.False(FunctionReadOnly.Resolve(external));
    }

    [Fact]
    public void ActionOverride_WinsOverFunctionDeclaration()
    {
        static AIFunctionActionPolicy Policy(bool readOnly) => new()
        {
            InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
            InvocationModeHandling = AgentInvocationModeHandling.Runtime,
            Permission = AIFunctionPermissionDeclaration.Required("f"),
            ReadOnly = readOnly
        };
        var contract = new AIFunctionOperationContract
        {
            ActionArgumentName = "request",
            Discriminator = "action",
            Actions = new ReadOnlyDictionary<string, AIFunctionActionPolicy>(
                new Dictionary<string, AIFunctionActionPolicy>
                {
                    ["read"] = Policy(true),
                    ["write"] = Policy(false)
                })
        };
        var function = Create(readOnly: false, contract: contract);

        Assert.True(FunctionReadOnly.Resolve(function, "read"));
        Assert.False(FunctionReadOnly.Resolve(function, "write"));
        Assert.False(FunctionReadOnly.Resolve(function));
    }

    [Fact]
    public void GeneratedRegistration_PropagatesReadOnly_AndDefaultsFalse()
    {
        var factory = Assert.Single(TestInstanceBuilds.SelectedHarnesses(
            new AgentConfig().WithToolHarness<NamedWeatherToolHarness>()));
        var functions = factory.CreateFunctions(new NamedWeatherToolHarness(), null, null);

        Assert.True(FunctionReadOnly.Resolve(Assert.Single(functions, f => f.Name == "get_forecast")));
        Assert.False(FunctionReadOnly.Resolve(Assert.Single(functions, f => f.Name == "get_weather")));
    }
}
