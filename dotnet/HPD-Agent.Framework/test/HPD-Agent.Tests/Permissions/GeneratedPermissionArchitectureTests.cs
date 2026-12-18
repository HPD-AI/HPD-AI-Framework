using System.Text.Json;
using HPD.Agent.Permissions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Permissions;

public sealed class GeneratedPermissionArchitectureTests
{
    [Fact]
    public void Composition_fingerprint_changes_with_permission_authority()
    {
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""");
        var first = CreateFunction("authority/one");
        var second = CreateFunction("authority/two");

        Assert.NotEqual(first.ContractDescriptor!.CanonicalSchemaFingerprint,
            second.ContractDescriptor!.CanonicalSchemaFingerprint);

        HPDAIFunctionFactory.HPDAIFunction CreateFunction(string authority) =>
            (HPDAIFunctionFactory.HPDAIFunction)HPDAIFunctionFactory.Create(
                static (_, _, _) => Task.FromResult<object?>(null),
                new HPDAIFunctionFactoryOptions
                {
                    Name = "secured",
                    SchemaProvider = () => schema.RootElement,
                    FunctionPermission = new AIFunctionPermissionDeclaration
                    {
                        RequiresPermission = true,
                        Authority = authority,
                        Source = PermissionDeclarationSource.FunctionAttribute
                    }
                });
    }

    [Fact]
    public void Verified_composition_fingerprint_includes_action_permission_declaration()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"request":{"oneOf":[{"type":"object","properties":{"action":{"type":"string","const":"read"}},"required":["action"],"additionalProperties":false}]}},"required":["request"],"additionalProperties":false}
            """);
        var first = Create("authority/one");
        var second = Create("authority/two");
        Assert.NotEqual(first.CompositionFingerprint, second.CompositionFingerprint);

        VerifiedAIFunctionActionComposition Create(string authority) => new(
            schema.RootElement,
            new AIFunctionOperationContract
            {
                ActionArgumentName = "request",
                Discriminator = "action",
                Actions = new Dictionary<string, AIFunctionActionPolicy>
                {
                    ["read"] = new()
                    {
                        InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
                        InvocationModeHandling = AgentInvocationModeHandling.Runtime,
                        Permission = new AIFunctionPermissionDeclaration
                        {
                            RequiresPermission = true,
                            Authority = authority,
                            PolicyDescriptorId = "policy",
                            Source = PermissionDeclarationSource.ActionOverride
                        }
                    }
                }
            });
    }

    [Fact]
    public void Function_snapshots_permission_options_at_creation()
    {
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""");
        var options = new HPDAIFunctionFactoryOptions
        {
            Name = "secured",
            SchemaProvider = () => schema.RootElement,
            FunctionPermission = new AIFunctionPermissionDeclaration
            {
                RequiresPermission = true,
                Authority = "authority/original",
                Source = PermissionDeclarationSource.FunctionAttribute
            }
        };
        var function = (HPDAIFunctionFactory.HPDAIFunction)HPDAIFunctionFactory.Create(
            static (_, _, _) => Task.FromResult<object?>(null), options);

        options.FunctionPermission = options.FunctionPermission with { Authority = "authority/mutated" };

        Assert.Equal("authority/original", function.PermissionDeclaration!.Authority);
        Assert.Null(typeof(HPDAIFunctionFactory.HPDAIFunction).GetProperty("HPDOptions"));
    }

    [Fact]
    public void Verified_action_composition_defers_author_clr_binding()
    {
        var binderCalls = 0;
        using var schemaDocument = JsonDocument.Parse("""
            {
              "type":"object",
              "properties":{
                "request":{
                  "oneOf":[
                    {
                      "type":"object",
                      "properties":{"action":{"type":"string","const":"read"}},
                      "required":["action"],
                      "additionalProperties":false
                    }
                  ]
                }
              },
              "required":["request"],
              "additionalProperties":false
            }
            """);
        var composition = new VerifiedAIFunctionActionComposition(
            schemaDocument.RootElement,
            new AIFunctionOperationContract
            {
                ActionArgumentName = "request",
                Discriminator = "action",
                Actions = new Dictionary<string, AIFunctionActionPolicy>(StringComparer.Ordinal)
                {
                    ["read"] = new()
                    {
                        InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
                        InvocationModeHandling = AgentInvocationModeHandling.Runtime,
                        Permission = new AIFunctionPermissionDeclaration
                        {
                            RequiresPermission = true,
                            Authority = "function/Test/action/read",
                            Source = PermissionDeclarationSource.ActionOverride
                        }
                    }
                }
            },
            json =>
            {
                binderCalls++;
                return AIFunctionBindingResult.Success(new object(), json);
            });

        using var arguments = JsonDocument.Parse("""{"request":{"action":"read"}}""");
        var validation = composition.InputContract.Bind(arguments.RootElement);

        Assert.Empty(validation.Errors);
        Assert.Equal(0, binderCalls);
        Assert.NotNull(composition.FinalArgumentBinder);
        composition.FinalArgumentBinder!(validation.EffectiveJson);
        Assert.Equal(1, binderCalls);
    }

    [Fact]
    public void Permission_override_registry_prefers_exact_typed_selector()
    {
        var permissions = new AgentSecuritySettings()
            .WithPermission(new PermissionOverrideSelector("Portfolio"), false)
            .WithPermission(
                new PermissionOverrideSelector(
                    "Portfolio",
                    "submit",
                    "function/Portfolio/action/submit"),
                true);

        Assert.True(PermissionOverrideRegistry.Resolve(permissions.PermissionOverrides, new PermissionOverrideSelector(
            "Portfolio", "submit", "function/Portfolio/action/submit")));
        Assert.False(PermissionOverrideRegistry.Resolve(permissions.PermissionOverrides, new PermissionOverrideSelector(
            "Portfolio", "snapshot", "function/Portfolio/action/snapshot")));
    }

    [Fact]
    public void Validated_permission_input_reads_canonical_values_without_author_dto()
    {
        using var arguments = JsonDocument.Parse("""{"path":"/tmp/demo","recursive":true}""");
        var input = new PreparedPermissionInput(
            arguments.RootElement,
            new ResolvedFunctionInvocation
            {
                Mode = AgentInvocationMode.Synchronous,
                Policy = AgentInvocationModePolicy.SynchronousOnly,
                Handling = AgentInvocationModeHandling.Runtime
            });

        Assert.Equal("/tmp/demo", input.GetRequiredString("path"));
        Assert.True(input.GetBoolean("recursive"));
        Assert.Throws<InvalidOperationException>(() => input.RequireAction());
    }

    [Fact]
    public void Session_decisions_have_stable_agent_and_policy_scoped_identity()
    {
        var first = new PermissionDecisionKey("agent-1", "files/write", null, "write.v1")
        {
            Scope = new("source", "function/write", "schema-1", "1", AgentInvocationMode.Synchronous,
                FunctionInputContractKind.HpdOwned, PermissionInputValidation.HpdCanonical,
                FunctionArgumentIngressProvenance.Original)
        };
        var second = first with { AgentId = "agent-2" };
        Assert.NotEqual(PermissionRecordIdentity.Create(first, PermissionPersistenceKind.Session),
            PermissionRecordIdentity.Create(second, PermissionPersistenceKind.Session));
    }
}
