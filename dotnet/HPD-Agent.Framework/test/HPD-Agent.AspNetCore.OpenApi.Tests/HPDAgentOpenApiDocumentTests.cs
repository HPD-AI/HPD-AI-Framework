using System.Net.Http.Json;
using HPD.Agent;
using HPD.Agent.AspNetCore.OpenApi;
using HPD.Agent.AspNetCore.Evaluations;
using HPD.Agent.EventComposition.AotFixture;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace HPD.Agent.AspNetCore.OpenApi.Tests;

public sealed class HPDAgentOpenApiDocumentTests
{
    private static OpenApiSchema OverridesOf(OpenApiDocument document, string member)
    {
        var agentRunConfig = Assert.IsType<OpenApiSchema>(document.Components!.Schemas!["AgentRunConfig"]);
        var property = agentRunConfig.Properties![member];
        IOpenApiSchema Resolve(IOpenApiSchema schema) => schema is OpenApiSchemaReference reference ? document.Components.Schemas[reference.Reference.Id!] : schema;
        var resolved = Resolve(property);
        if (resolved is OpenApiSchema { AnyOf: { } branches })
            resolved = branches.Select(Resolve).Single(static branch => branch is OpenApiSchema { Properties.Count: > 0 });
        return Assert.IsType<OpenApiSchema>(resolved);
    }

    [Fact]
    public async Task RunConfigVoiceCompactionAndCollapsing_DescribeTheGeneratedOverrides()
    {
        using var server = CreateServer();
        var provider = server.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(HPDAgentOpenApiExtensions.DefaultDocumentName);
        var document = await provider.GetOpenApiDocumentAsync();

        var voice = OverridesOf(document, "voice");
        Assert.Equal(["approvals", "bargeIn", "enabled", "output", "readAloud", "recording", "resets", "turn", "uploads"],
            voice.Properties!.Keys.OrderBy(static key => key, StringComparer.Ordinal));
        Assert.Contains("commits", ((OpenApiSchema)voice.Properties["turn"]).Properties!.Keys);
        Assert.Equal(["always", "off", "whenInputWasAudio"], ((OpenApiSchema)voice.Properties["readAloud"]).Enum!.Select(static item => item!.GetValue<string>()).Order(StringComparer.Ordinal));

        var compaction = OverridesOf(document, "compaction");
        Assert.Equal(["automatic", "resets"], compaction.Properties!.Keys.OrderBy(static key => key, StringComparer.Ordinal));
        var automatic = Assert.IsType<OpenApiSchema>(compaction.Properties["automatic"]);
        var policy = automatic.AnyOf!.Single(static branch => branch is not OpenApiSchema { Type: JsonSchemaType.Null });
        var policySchema = Assert.IsType<OpenApiSchema>(policy is OpenApiSchemaReference policyReference ? document.Components!.Schemas![policyReference.Reference.Id!] : policy);
        Assert.Contains("trigger", policySchema.Properties!.Keys);

        var collapsing = OverridesOf(document, "collapsing");
        Assert.Equal(["clientToolsInstructions", "enableErrorRecovery", "hideToolHarnessInteractionsWithinTurn", "mcpServerInstructions",
            "neverCollapseFunctions", "persistSystemPromptInjections", "recoveryHistoryMode", "resets"],
            collapsing.Properties!.Keys.OrderBy(static key => key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DescendantDefaultsHarnesses_AreTypedAsHarnessRunOverrides_AndRunConfigsCarryResets()
    {
        using var server = CreateServer();
        var provider = server.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(HPDAgentOpenApiExtensions.DefaultDocumentName);
        var document = await provider.GetOpenApiDocumentAsync();
        IOpenApiSchema Resolve(IOpenApiSchema schema) => schema is OpenApiSchemaReference reference ? document.Components!.Schemas![reference.Reference.Id!] : schema;

        var entry = Assert.IsType<OpenApiSchema>(Resolve(Assert.IsType<OpenApiSchema>(document.Components!.Schemas!["SubAgentRunConfigCollection"]).Items!));
        var defaults = Assert.IsType<OpenApiSchema>(Resolve(entry.Properties!["descendantDefaults"]) is OpenApiSchema { AnyOf: { } branches }
            ? branches.Select(Resolve).Single(static branch => branch is OpenApiSchema { Properties.Count: > 0 })
            : Resolve(entry.Properties["descendantDefaults"]));
        var harnesses = Assert.IsType<OpenApiSchema>(Resolve(defaults.Properties!["harnesses"]));
        var item = Assert.IsType<OpenApiSchema>(Resolve(Assert.IsAssignableFrom<IOpenApiSchema>(harnesses.Items)));

        Assert.Equal(["config", "name", "resets"], item.Properties!.Keys.OrderBy(static key => key, StringComparer.Ordinal));

        var runConfig = Assert.IsType<OpenApiSchema>(document.Components.Schemas["AgentRunConfig"]);
        var resets = Assert.IsType<OpenApiSchema>(Resolve(runConfig.Properties!["resets"]));
        Assert.True(resets.Type!.Value.HasFlag(JsonSchemaType.Array));
        Assert.True(Assert.IsType<OpenApiSchema>(Resolve(resets.Items!)).Type!.Value.HasFlag(JsonSchemaType.String));
    }

    [Fact]
    public async Task RunConfigToolOutputs_DescribesTheGeneratedOverrides()
    {
        using var server = CreateServer();
        var provider = server.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(HPDAgentOpenApiExtensions.DefaultDocumentName);
        var document = await provider.GetOpenApiDocumentAsync();

        var agentRunConfig = Assert.IsType<OpenApiSchema>(document.Components!.Schemas!["AgentRunConfig"]);
        var toolOutputs = agentRunConfig.Properties!["toolOutputs"];
        var overrides = Assert.IsType<OpenApiSchema>(toolOutputs is OpenApiSchemaReference reference
            ? document.Components.Schemas[reference.Reference.Id!]
            : toolOutputs is OpenApiSchema { AnyOf: { } branches } ? branches.OfType<OpenApiSchemaReference>().Select(r => document.Components.Schemas[r.Reference.Id!]).Single() : toolOutputs);

        Assert.Equal(
            ["contentRetrievalEnabled", "enabled", "failureMode", "maxInlineResultBytes", "resets", "retrievalLimits", "showResultShape"],
            overrides.Properties!.Keys.OrderBy(static key => key, StringComparer.Ordinal));
        Assert.True(overrides.Properties["maxInlineResultBytes"] is OpenApiSchema { Type: { } type } && type.HasFlag(JsonSchemaType.Integer) && type.HasFlag(JsonSchemaType.Null));
        Assert.True(overrides.Properties["enabled"] is OpenApiSchema { Type: JsonSchemaType.Boolean });
        Assert.Contains("maxReadBytesPerCall", ((OpenApiSchema)overrides.Properties["retrievalLimits"]).Properties!.Keys);
    }

    [Fact]
    public async Task CanonicalDocument_DescribesHttpUploadSseAndStableOperationIds()
    {
        using var server = CreateServer();

        var provider = server.Services
            .GetRequiredKeyedService<IOpenApiDocumentProvider>(
                HPDAgentOpenApiExtensions.DefaultDocumentName);
        Assert.Equal(
            "HPD.Agent.AspNetCore.OpenApi.HPDAgentOpenApiDocumentProvider",
            provider.GetType().FullName);
        var document = await provider
            .GetOpenApiDocumentAsync();

        Assert.Equal("HPD Agent API", document.Info.Title);
        // Build metadata ("+<commit>") would change the contract on every commit.
        Assert.DoesNotContain('+', document.Info.Version);
        Assert.False(string.IsNullOrWhiteSpace(document.Info.Version));
        Assert.Contains(
            "GetSession",
            document.Paths["/sessions/{sessionId}"].Operations.Values.Select(operation => operation.OperationId));
        Assert.Contains(
            "GetCompositionEvents",
            document.Paths["/composition/events"].Operations.Values.Select(operation => operation.OperationId));
        Assert.Contains(
            "Composition",
            document.Paths["/composition/events"].Operations.Values.SelectMany(operation => operation.Tags!).Select(tag => tag.Name));

        var stream = document.Paths[
            "/sessions/{sessionId}/threads/{threadId}/events"]
            .Operations[HttpMethod.Get];
        Assert.Contains("text/event-stream", stream.Responses["200"].Content.Keys);
        Assert.Contains(stream.Parameters!, parameter =>
            parameter.Name == "after" && parameter.In == ParameterLocation.Query);
        Assert.Contains(stream.Parameters!, parameter =>
            parameter.Name == "Last-Event-ID" && parameter.In == ParameterLocation.Header);
        var deliverySchema = Assert.IsType<OpenApiSchema>(
            Assert.IsType<OpenApiSchema>(
                stream.Responses["200"].Content["text/event-stream"].Schema)
            .Properties!["data"]);
        var eventUnion = Assert.IsType<OpenApiSchema>(
            Assert.IsType<OpenApiSchema>(deliverySchema.Properties!["event"]));
        var eventComponentNames = eventUnion.OneOf!
            .OfType<OpenApiSchemaReference>()
            .Select(static reference => reference.Reference.Id)
            .ToArray();
        Assert.Contains(typeof(AotFixtureEvent).FullName, eventComponentNames);

        var input = document.Paths[
            "/sessions/{sessionId}/threads/{threadId}/inputs"]
            .Operations[HttpMethod.Post];
        Assert.Contains("202", input.Responses.Keys);
        Assert.Contains("400", input.Responses.Keys);
        Assert.Contains("409", input.Responses.Keys);
        Assert.Contains("application/json", input.RequestBody!.Content!.Keys);
        var inputUnion = Assert.IsType<OpenApiSchema>(
            input.RequestBody.Content["application/json"].Schema).OneOf!;
        Assert.Equal(7, inputUnion.Count);
        Assert.Contains(
            typeof(HPD.Agent.CancelInputEvent).FullName,
            inputUnion.OfType<OpenApiSchemaReference>().Select(static reference => reference.Reference.Id));
        Assert.Contains("AgentRunConfig", document.Components!.Schemas!.Keys);

        var runtimeState = document.Paths[
            "/sessions/{sessionId}/threads/{threadId}/state"]
            .Operations[HttpMethod.Get];
        var runtimeStateSchema = Assert.IsType<OpenApiSchema>(
            runtimeState.Responses["200"].Content["application/json"].Schema);
        var activeExecution = Assert.IsType<OpenApiSchema>(
            runtimeStateSchema.Properties!["activeExecution"]);
        Assert.True(activeExecution.Type!.Value.HasFlag(JsonSchemaType.Null));
        Assert.DoesNotContain("activeExecution", runtimeStateSchema.Required!);
        var pendingRequests = Assert.IsType<OpenApiSchema>(
            runtimeStateSchema.Properties["pendingRequests"]);
        var pendingRequest = Assert.IsType<OpenApiSchema>(pendingRequests.Items);
        var requestUnion = Assert.IsType<OpenApiSchema>(
            pendingRequest.Properties!["request"]);
        Assert.Equal(4, requestUnion.OneOf!.Count);
        Assert.Contains("thread", pendingRequest.Properties.Keys);
        var stateHierarchy = Assert.Single(runtimeState.Parameters!, static parameter => parameter.Name == "hierarchy");
        Assert.Equal(ParameterLocation.Query, stateHierarchy.In);
        Assert.False(stateHierarchy.Required);
        Assert.Contains("400", runtimeState.Responses.Keys);

        var permissionRequest = Assert.IsType<OpenApiSchema>(
            document.Components!.Schemas!["HPD.Agent.PermissionRequestEvent"]);
        Assert.DoesNotContain("risk", permissionRequest.Required!);
        Assert.Contains("choices", permissionRequest.Required);

        // A JsonElement? exports as any-JSON with no type. The codec omits it when
        // null, so a state entry without a serialized value must still validate.
        var middlewareSnapshot = Assert.IsType<OpenApiSchema>(
            document.Components!.Schemas!["HPD.Agent.MiddlewareStateSnapshotEvent"]);
        var stateEntries = Assert.IsType<OpenApiSchema>(middlewareSnapshot.Properties!["states"]);
        var stateEntry = Assert.IsType<OpenApiSchema>(stateEntries.Items);
        Assert.Contains("json", stateEntry.Properties!.Keys);
        Assert.DoesNotContain("json", stateEntry.Required!);
        Assert.Contains("redacted", stateEntry.Required);
        var invocation = Assert.IsType<OpenApiSchema>(permissionRequest.Properties!["invocation"]);
        var permissionMode = Assert.IsType<OpenApiSchema>(invocation.Properties!["mode"]);
        Assert.Equal(JsonSchemaType.String, permissionMode.Type);
        Assert.Equal(["synchronous", "background"], permissionMode.Enum!.Select(value => value!.GetValue<string>()));

        var clientRequest = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["HPD.Agent.ClientTools.ClientToolInvokeRequestEvent"]);
        var clientMode = Assert.IsType<OpenApiSchema>(clientRequest.Properties!["resolvedInvocationMode"]);
        Assert.Equal(JsonSchemaType.String, clientMode.Type);
        Assert.Equal(["synchronous", "background"], clientMode.Enum!.Select(value => value!.GetValue<string>()));

        var upload = document.Paths["/sessions/{sessionId}/threads/{threadId}/content"]
            .Operations[HttpMethod.Post];
        Assert.Contains("multipart/form-data", upload.RequestBody!.Content!.Keys);

        var download = document.Paths["/sessions/{sessionId}/threads/{threadId}/content/{contentId}"]
            .Operations[HttpMethod.Get];
        Assert.Contains("application/octet-stream", download.Responses["200"].Content.Keys);

    }

    [Fact]
    public async Task MappedDocument_IsAvailableAtRuntimeAsOpenApi31()
    {
        using var server = CreateServer();
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/openapi/hpd-agent-v1.json");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();

        Assert.StartsWith("3.1.", json.GetProperty("openapi").GetString());
        Assert.Equal("hpd-agent-v1", json.GetProperty("x-hpd-document-name").GetString());
        Assert.True(json.GetProperty("paths").TryGetProperty(
            "/sessions/{sessionId}/threads/{threadId}/events",
            out _));
        var serializedSchemas = json.GetProperty("components").GetProperty("schemas");
        Assert.True(serializedSchemas.TryGetProperty("ToolHarnessReference", out _));
        Assert.True(serializedSchemas.TryGetProperty("MiddlewareReference", out _));
        Assert.True(serializedSchemas.TryGetProperty("ToolHarnessReferences", out _));
        Assert.True(serializedSchemas.TryGetProperty("MiddlewareReferences", out _));
    }

    [Fact]
    public async Task FullFeatureDocument_IncludesEvaluationsAndProviderProtocol()
    {
        using var server = CreateFullFeatureServer();

        var provider = server.Services
            .GetRequiredKeyedService<IOpenApiDocumentProvider>(
                HPDAgentOpenApiExtensions.DefaultDocumentName);
        Assert.Equal(
            "HPD.Agent.AspNetCore.OpenApi.HPDAgentOpenApiDocumentProvider",
            provider.GetType().FullName);
        var document = await provider
            .GetOpenApiDocumentAsync();

        Assert.Contains("GetScores", document.Paths["/evals/scores"].Operations.Values
            .Select(static operation => operation.OperationId));
        Assert.Contains("ListEvaluationDatasets", document.Paths["/evals/datasets"].Operations.Values
            .Select(static operation => operation.OperationId));
        Assert.Contains("full-feature.ListClientToolProviders", document.Paths["/client-tool-providers"].Operations.Values
            .Select(static operation => operation.OperationId));
        var connect = document.Paths["/client-tool-providers/connect"].Operations[HttpMethod.Get];
        Assert.Contains("101", connect.Responses.Keys);
        Assert.True(connect.Extensions!.ContainsKey("x-hpd-websocket-protocol"));

        var cancel = document.Paths[
            "/sessions/{sessionId}/threads/{threadId}/executions/{threadExecutionId}/cancel"]
            .Operations[HttpMethod.Post];
        Assert.Contains("409", cancel.Responses.Keys);

        Assert.DoesNotContain(document.Paths.Keys, static path => path.Contains("/queue/", StringComparison.Ordinal));

        Assert.DoesNotContain("/storage", document.Paths.Keys);
        Assert.DoesNotContain(document.Paths.Keys, static path =>
            path.Contains("{sid}", StringComparison.Ordinal) ||
            path.Contains("{bid}", StringComparison.Ordinal));

        var createAgent = document.Paths["/agents"].Operations[HttpMethod.Post];
        Assert.Contains("409", createAgent.Responses.Keys);
        Assert.Contains("400", createAgent.Responses.Keys);
        Assert.Contains("409", document.Paths["/agents/{agentId}"].Operations[HttpMethod.Patch].Responses.Keys);
        Assert.Contains("409", document.Paths["/agents/{agentId}"].Operations[HttpMethod.Delete].Responses.Keys);
        var agentDefinition = Assert.IsType<OpenApiSchema>(document.Components.Schemas["AgentDefinitionDto"]);
        foreach (var property in new[] { "id", "source", "config", "processLocal", "isDefault", "isEditable", "owner", "createdAt", "updatedAt", "metadata" })
            Assert.Contains(property, agentDefinition.Properties!.Keys);
        Assert.Equal("AgentConfig", Assert.IsType<OpenApiSchemaReference>(agentDefinition.Properties["config"]).Reference.Id);
        Assert.True(document.Components.Schemas.ContainsKey("ProcessLocalPartDto"));
        Assert.DoesNotContain("AgentSummaryDto", document.Components.Schemas.Keys);
        Assert.DoesNotContain("StoredAgentDto", document.Components.Schemas.Keys);
        Assert.DoesNotContain("/event-catalog", document.Paths.Keys);
        Assert.DoesNotContain("/input-catalog", document.Paths.Keys);
        Assert.Contains("/runtime-extension-catalog", document.Paths.Keys);

        foreach (var (path, operationId) in new[]
                 {
                     ("/composition/providers", "ListCompositionProviders"),
                     ("/composition/harnesses", "ListCompositionHarnesses"),
                     ("/composition/middleware", "ListCompositionMiddleware"),
                     ("/composition/events", "GetCompositionEvents"),
                     ("/composition/inputs", "GetCompositionInputs")
                 })
        {
            var operation = document.Paths[path].Operations[HttpMethod.Get];
            Assert.Equal($"full-feature.{operationId}", operation.OperationId);
            Assert.Equal("Composition", Assert.Single(operation.Tags!).Name);
            Assert.Contains("application/json", operation.Responses["200"].Content.Keys);
        }
        Assert.Contains(document.Tags!, static tag => tag.Name == "Composition");
        foreach (var schema in new[]
                 {
                     "ProviderDescriptorDto", "ProviderModelDescriptorDto", "ToolHarnessDescriptorDto",
                     "ToolHarnessFunctionDescriptorDto", "MiddlewareDescriptorDto", "EventCatalogDto",
                     "EventCatalogEntryDto", "InputCatalogDto", "InputCatalogEntryDto"
                 })
            Assert.True(document.Components.Schemas.ContainsKey(schema), schema);

        var execution = Assert.IsType<OpenApiSchema>(document.Components.Schemas["ThreadExecutionDto"]);
        Assert.Contains("models", execution.Required!);
        Assert.True(document.Components.Schemas.ContainsKey("ThreadExecutionModelDto"));
        var createAgentSchema = document.Components.Schemas["CreateAgentRequest"];
        Assert.Contains("agentId", createAgentSchema.Required);
        var updateAgent = document.Paths["/agents/{agentId}"].Operations[HttpMethod.Patch];
        Assert.Contains("200", updateAgent.Responses.Keys);
        var updateAgentSchema = document.Components.Schemas["UpdateAgentRequest"];
        Assert.Empty(updateAgentSchema.Required ?? new HashSet<string>());
        Assert.True(document.Components.Schemas.ContainsKey("AgentConfigUpdate"));
        Assert.IsType<OpenApiSchemaReference>(updateAgentSchema.Properties["config"]);
        Assert.IsType<OpenApiSchemaReference>(
            document.Components.Schemas["AgentConfigUpdate"].Properties["validation"]);

        var agentConfig = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["AgentConfig"]);
        var configuredToolHarnesses = Assert.IsType<OpenApiSchemaReference>(
            agentConfig.Properties["toolHarnesses"]);
        Assert.Equal("ToolHarnessReferences", configuredToolHarnesses.Reference.Id);

        var toolHarnessCollection = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["ToolHarnessReferences"]);
        var toolHarnessReference = Assert.IsType<OpenApiSchemaReference>(
            toolHarnessCollection.Items);
        Assert.Equal("ToolHarnessReference", toolHarnessReference.Reference.Id);
        var middlewareCollection = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["MiddlewareReferences"]);
        var middlewareReference = Assert.IsType<OpenApiSchemaReference>(
            middlewareCollection.Items);
        Assert.Equal("MiddlewareReference", middlewareReference.Reference.Id);

        var toolHarnessContract = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["ToolHarnessReference"]);
        Assert.Contains(
            toolHarnessContract.OneOf!.OfType<OpenApiSchema>(),
            static schema => schema.Type == JsonSchemaType.String);
        var toolHarnessObject = toolHarnessContract.OneOf!
            .OfType<OpenApiSchema>()
            .Single(static schema =>
                schema.Type?.HasFlag(JsonSchemaType.Object) == true);
        Assert.Contains("name", toolHarnessObject.Required!);
        Assert.Contains("functions", toolHarnessObject.Properties!.Keys);
        Assert.Contains("config", toolHarnessObject.Properties.Keys);
        Assert.Contains("metadata", toolHarnessObject.Properties.Keys);
        Assert.DoesNotContain("middlewareConfigs", toolHarnessObject.Properties.Keys);

        var middlewareContract = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["MiddlewareReference"]);
        var middlewareObject = middlewareContract.OneOf!
            .OfType<OpenApiSchema>()
            .Single(static schema =>
                schema.Type?.HasFlag(JsonSchemaType.Object) == true);
        Assert.Contains("name", middlewareObject.Required!);
        Assert.Contains("config", middlewareObject.Properties!.Keys);

        var agentRunConfig = Assert.IsType<OpenApiSchema>(
            document.Components.Schemas["AgentRunConfig"]);
        var runClients = Assert.IsType<OpenApiSchemaReference>(
            agentRunConfig.Properties["clients"]);
        Assert.Equal("AgentClientsConfigOverrides", runClients.Reference.Id);
        Assert.DoesNotContain(document.Components.Schemas.Keys, static key =>
            key.StartsWith("Inline_AgentRunConfig_clients", StringComparison.Ordinal));

        foreach (var authentication in new[]
                 {
                     "ProviderAuthenticationApiKeyProviderAuthentication",
                     "ProviderAuthenticationOAuthProviderAuthentication",
                     "ProviderAuthenticationExternalIdentityProviderAuthentication",
                     "ProviderAuthenticationAnonymousProviderAuthentication"
                 })
        {
            var authenticationSchema = Assert.IsType<OpenApiSchema>(
                document.Components.Schemas[authentication]);
            Assert.Contains("type", authenticationSchema.Required!);
            Assert.Single(authenticationSchema.Properties!["type"].Enum!);
        }

        using var client = server.CreateClient();
        var json = await client.GetStringAsync("/openapi/hpd-agent-v1.json");
        using var serializedDocument = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(
            "#/components/schemas/ToolHarnessReferences",
            serializedDocument.RootElement
                .GetProperty("components")
                .GetProperty("schemas")
                .GetProperty("AgentConfig")
                .GetProperty("properties")
                .GetProperty("toolHarnesses")
                .GetProperty("$ref")
                .GetString());
        Assert.Equal(
            "#/components/schemas/MiddlewareReferences",
            serializedDocument.RootElement
                .GetProperty("components")
                .GetProperty("schemas")
                .GetProperty("AgentConfig")
                .GetProperty("properties")
                .GetProperty("middlewares")
                .GetProperty("$ref")
                .GetString());
    }

    [Fact]
    public async Task ResponseUnion_LabelsEachResponseEventWithItsWireName()
    {
        // Mapped alone, the respond operation is the first to describe the response events, so the schemas keep the
        // discriminators it gives them.
        using var server = CreateServer(static endpoints => endpoints.MapPost(
                "/sessions/{sessionId}/threads/{threadId}/responses",
                () => TypedResults.Ok())
            .WithName("RespondToAgentRequest"));
        var document = await server.Services
            .GetRequiredKeyedService<IOpenApiDocumentProvider>(HPDAgentOpenApiExtensions.DefaultDocumentName)
            .GetOpenApiDocumentAsync();

        var respond = document.Paths["/sessions/{sessionId}/threads/{threadId}/responses"]
            .Operations![HttpMethod.Post];
        var union = Assert.IsType<OpenApiSchema>(respond.RequestBody!.Content!["application/json"].Schema).OneOf!;
        var labels = union
            .OfType<OpenApiSchemaReference>()
            .Select(reference =>
            {
                var component = Assert.IsType<OpenApiSchema>(document.Components!.Schemas![reference.Reference.Id!]);
                var type = Assert.IsType<OpenApiSchema>(component.Properties!["type"]);
                return $"{reference.Reference.Id}={Assert.Single(type.Enum!)!.GetValue<string>()}";
            })
            .ToArray();

        Assert.Equal(
            [
                $"{typeof(PermissionResponseEvent).FullName}={EventTypes.Permission.PERMISSION_RESPONSE}",
                $"{typeof(QuestionResponseEvent).FullName}=QUESTION_RESPONSE",
                $"{typeof(HPD.Agent.ClientTools.ClientToolInvokeOutcomeEvent).FullName}={EventTypes.ClientTool.CLIENT_TOOL_INVOKE_OUTCOME}"
            ],
            labels);
    }

    [Fact]
    public async Task WriteFullFeatureContractWhenRequested()
    {
        var output = System.Environment.GetEnvironmentVariable("HPD_FULL_FEATURE_OPENAPI_OUTPUT");
        if (string.IsNullOrWhiteSpace(output))
            return;

        using var server = CreateFullFeatureServer();
        using var client = server.CreateClient();
        var json = await client.GetStringAsync("/openapi/hpd-agent-v1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, json);
    }

    private static TestServer CreateServer(Action<IEndpointRouteBuilder>? mapEndpoints = null)
    {
        _ = typeof(AotFixtureEvent);
        var builder = new WebHostBuilder()
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddHPDAgentOpenApi();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapHPDAgentOpenApi();
                    (mapEndpoints ?? MapDocumentProbeEndpoints)(endpoints);
                });
            });

        return new TestServer(builder);
    }

    private static TestServer CreateFullFeatureServer()
    {
        _ = typeof(AotFixtureEvent);
        var builder = new WebHostBuilder()
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddHPDAgentOpenApi();
                services.AddHPD(hpd =>
                    hpd.UseProviderComposition(ProviderComposition.Create([])));
                services.AddHPDAgentEvaluations();
                services.AddHPDAgentRuntime(
                    "full-feature",
                    runtime => runtime.AddAgent("full-feature", new AgentConfig { Name = "full-feature" }));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapHPDAgentOpenApi();
                    endpoints.MapGroup("").MapHPDAgent("full-feature", options => options.MapProviderAccounts = true);
                    endpoints.MapHPDAgentEvaluationApi();
                });
            });
        return new TestServer(builder);
    }

    private static void MapDocumentProbeEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/sessions/{sessionId}",
                (string sessionId) => TypedResults.Ok(
                    new SessionDto(
                        sessionId,
                        DateTime.UnixEpoch,
                        DateTime.UnixEpoch,
                        new Dictionary<string, object>())))
            .WithName("GetSession")
            .WithSummary("Get session metadata by ID")
            .Produces<SessionDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapGet(
                "/composition/events",
                () => TypedResults.Ok(new EventCatalogDto([], "sha256:probe")))
            .WithName("GetCompositionEvents")
            .WithSummary("Get the events the runtime's agents emit and their compatibility digest");

        endpoints.MapGet(
                "/sessions/{sessionId}/threads/{threadId}/events",
                () => TypedResults.Empty)
            .WithName("ObserveLiveEventsWithSse")
            .WithSummary("Replay durable thread events and observe all live runtime events using SSE");

        endpoints.MapPost(
                "/sessions/{sessionId}/threads/{threadId}/inputs",
                (System.Text.Json.JsonElement input) =>
                    TypedResults.Accepted(string.Empty, new InputSubmissionDto(new HPD.Agent.AgentAdmission.NoExecution())))
            .WithName("SubmitAgentInput")
            .WithSummary("Submit an agent input event to the runtime");

        endpoints.MapGet(
                "/sessions/{sessionId}/threads/{threadId}/state",
                () => TypedResults.Ok(
                    new ThreadRuntimeStateDto(
                        new HPD.Agent.ThreadJournalCursor(0),
                        null,
                        [])))
            .WithName("GetAgentThreadRuntimeState")
            .WithSummary("Get one authoritative thread history and active-run snapshot");

        endpoints.MapPost(
                "/sessions/{sessionId}/threads/{threadId}/content",
                () => TypedResults.Created(
                    "/sessions/s/threads/t/content/c",
                    new ContentDto("c", "v1", "text/plain", 1, DateTimeOffset.UnixEpoch.ToString("O"))))
            .WithName("UploadContent")
            .WithSummary("Upload content (multipart/form-data)");

        endpoints.MapGet(
                "/sessions/{sessionId}/threads/{threadId}/content/{contentId}",
                () => TypedResults.File([1], "application/octet-stream", "file.bin"))
            .WithName("DownloadContent")
            .WithSummary("Download content (returns binary content)");
    }
}
