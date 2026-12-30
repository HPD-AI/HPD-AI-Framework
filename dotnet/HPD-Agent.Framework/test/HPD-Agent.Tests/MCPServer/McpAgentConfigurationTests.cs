using HPD.Agent.MCP;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Middleware.V2;
using HPD.Events;
using HPD.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Tests.MCPServer;

public sealed class McpAgentConfigurationTests
{
    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void InlineServersAndManifests_RoundTrip(HpdConfigFormat format)
    {
        var input = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.example/mcp"),
                        AllowedTools = ["search", "delete_repository"],
                        Permission = new McpPermissionConfig
                        {
                            Authority = "mcp.inline",
                            Policy = "inline.default",
                            Tools = new Dictionary<string, McpToolPermissionOverride>(StringComparer.Ordinal)
                            {
                                ["search"] = new() { Policy = "inline.read-only" }
                            }
                        }
                    }
                ],
                Manifests =
                [
                    new McpManifestReference
                    {
                        Path = "./mcp.json",
                        SourceName = "shared"
                    }
                ]
            }
        };

        var document = HpdAgentConfigSerializer.Serialize(input, format);
        var output = HpdAgentConfigSerializer.Deserialize(document, format)!;

        var server = Assert.Single(output.Mcp!.Servers);
        Assert.Equal("inline", server.Name);
        Assert.Equal("https://inline.example/mcp", server.Endpoint!.AbsoluteUri);
        Assert.Equal(["search", "delete_repository"], server.AllowedTools);
        Assert.Equal("mcp.inline", server.Permission!.Authority);
        Assert.True(server.Permission.RequiresPermission);
        Assert.Equal("inline.default", server.Permission.Policy);
        Assert.Equal("inline.read-only", server.Permission.Tools["search"].Policy);
        var manifest = Assert.Single(output.Mcp.Manifests);
        Assert.Equal("./mcp.json", manifest.Path);
        Assert.Equal("shared", manifest.SourceName);
    }

    [Fact]
    public async Task Activator_NormalizesInlineAndFileSources()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-normalize-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manifestPath = Path.Combine(directory, "shared-mcp.json");
        File.WriteAllText(
            manifestPath,
            """{"servers":[{"name":"shared","transport":"http","endpoint":"https://shared.example/mcp"}]}""");

        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .BuildAsync();
        try
        {
            var registrations = McpConfigurationActivator.Instance.Create(
                new ResolvedAgentMcpConfig
                {
                    AgentId = "test-agent",
                    Servers =
                    [
                        new McpServerConfig
                        {
                            Name = "inline",
                            Transport = "http",
                            Endpoint = new Uri("https://inline.example/mcp")
                        }
                    ],
                    Manifests =
                    [
                        new ResolvedMcpManifestReference
                        {
                            Path = manifestPath,
                            SourceName = "shared"
                        }
                    ]
                },
                new McpConfigurationActivationContext { Builder = new AgentInstanceBuilder(new AgentConfig(), runtime, "test-agent", null) });

            Assert.Collection(
                registrations,
                registration => Assert.Equal("mcp.inline:test-agent", registration.Factory.Id.Value),
                registration => Assert.Equal($"mcp.file:{manifestPath}", registration.Factory.Id.Value));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StaleYamlFields_FailStrictly()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            HpdAgentConfigSerializer.Deserialize(
                """
                mcp:
                  servers:
                    - name: inline
                      transport: http
                      endpoint: https://inline.example/mcp
                      unsupported: true
                """,
                HpdConfigFormat.Yaml));
    }

    [Fact]
    public void FileBackedConfiguration_CapturesBaseDirectoryAndSourcePath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "agent.yaml");
        File.WriteAllText(
            path,
            """
            mcp:
              manifests:
                - path: ./mcp.json
            """);

        try
        {
            var loaded = HpdAgentConfigSerializer.ReadFileWithSource(path)!;
            var config = loaded.Config;
            Assert.Equal(directory, loaded.SourceDirectory);
            Assert.Equal("mcp.manifests[0]", config.Mcp!.Manifests[0].SourcePath);
            Assert.NotNull(config.Mcp.Manifests[0].SourceLocations);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Runtime_ActivatesInlineMcpConfiguration()
    {
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "disabled-inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.example/mcp"),
                        Enabled = false
                    }
                ]
            }
        };

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .AddAgent(config.Name, config
                .WithChatClient(new MiddlewareTestHelpers.TestChatClient()))
            .BuildAsync();

        var configuredMcp = Assert.IsType<AgentMcpConfig>((await agent.GetAgentAsync()).Config.Mcp);
        Assert.Equal("disabled-inline", Assert.Single(configuredMcp.Servers).Name);
    }

    [Fact]
    public async Task RelativeManifestWithoutSourceDirectory_FailsClosed()
    {
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Manifests = [new McpManifestReference { Path = "./mcp.json" }]
            }
        };
        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new MiddlewareTestHelpers.TestChatClient()))
                .BuildAsync());

        Assert.Equal("McpManifestPathUnresolved", error.Code);
    }

    [Fact]
    public async Task RelativeManifest_WithHostSourceDirectory_Resolves()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-host-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "mcp.json"),
            """
            {
              "servers": [
                {
                  "name": "disabled",
                  "transport": "http",
                  "endpoint": "https://disabled.example/mcp",
                  "enabled": false
                }
              ]
            }
            """);

        try
        {
            var config = new AgentConfig
            {
                Mcp = new AgentMcpConfig
                {
                    Manifests = [new McpManifestReference { Path = "./mcp.json" }]
                }
            };

            await using var agent = await new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, new LoadedAgentConfig(config.WithChatClient(new FakeChatClient()), directory))
                .BuildAsync();

            Assert.Single((await agent.GetAgentAsync()).Config.Mcp!.Manifests);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task MissingManifestPath_FailsWithConfigurationDiagnostic()
    {
        var config = HpdAgentConfigSerializer.Deserialize(
            """
            mcp:
              manifests:
                - sourceName: missing-path
            """,
            HpdConfigFormat.Yaml)!;
        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildAsync());

        Assert.Equal("McpManifestPathRequired", error.Code);
        Assert.Equal("mcp.manifests[0].path", error.Path);
        Assert.NotNull(error.LineNumber);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("file")]
    [InlineData("nested")]
    [InlineData("flat")]
    [InlineData("selectedNested")]
    [InlineData("selectedFlat")]
    public async Task CollapsedSource_PreservesTypedGraphAcrossRefresh(string mode)
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var options = new McpOptions { HttpClientFactory = _ => http };
        const string manifest = """
            {"servers":[{"name":"inline","transport":"http","endpoint":"https://inline.test/mcp","enableCollapsing":true,"permission":{"policy":"test.mcp.policy"}}]}
            """;
        var path = Path.Combine(Path.GetTempPath(), $"hpd-mcp-collapse-{Guid.NewGuid():N}.json");
        var parentId = CapabilityId.Create("generated:Example.RealHarness:harness");
        var nested = mode is "nested" or "selectedNested";
        var owned = nested || mode is "flat" or "selectedFlat";
        var file = mode is "file" or "selectedNested" or "selectedFlat";
        try
        {
            if (file)
                await File.WriteAllTextAsync(path, manifest);
            var factory = mode is "selectedNested" or "selectedFlat"
                ? McpCapabilitySourceFactory.FromManifestServer("mcp.test:selected", path, "inline",
                    "Assembly:Example:DisplayName", nested, permissionOverride: null, options: options, parentCapabilityId: parentId.Value)
                : owned ? McpCapabilitySourceFactory.FromServer("mcp.test:nested", new McpServerConfig
                {
                    Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp"),
                    Permission = new McpPermissionConfig { Policy = "test.mcp.policy" }
                }, "Assembly:Example:DisplayName", nested, permissionOverride: null, options: options,
                    parentCapabilityId: parentId.Value)
                : new McpCapabilitySourceFactory(CapabilitySourceId.Create("mcp.test:collapsed"),
                    mode == "file" ? path : null, mode == "content" ? manifest : null,
                    options, null, null);
            await using var source = await factory.CreateAsync(null, default);
            CapabilityId? firstContainerId = null;
            for (var epoch = 0; epoch < 2; epoch++)
            {
                var loaded = await source.LoadAsync(new CapabilityLoadContext(epoch, null), default);
                await using var owner = loaded.Owner;
                var functions = owner.Snapshot.Functions.ToList();
                var child = functions.Single(function => function.Name == "inline_echo");
                var childMetadata = (HPDCapabilityMetadata)child.AdditionalProperties[HPDCapabilityMetadata.AdditionalPropertiesKey]!;
                Assert.Equal("mcp:inline:tool:inline_echo", childMetadata.Id.Value);
                var declaration = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(child).PermissionDeclaration;
                Assert.NotNull(declaration);
                Assert.Equal("test.mcp.policy", declaration.PolicyDescriptorId);
                Assert.True(declaration.RequiresPermission);
                if (owned && !nested)
                {
                    Assert.Single(functions);
                    Assert.Equal(parentId, Assert.Single(childMetadata.ParentContainerIds));
                }
                else
                {
                    var container = functions.Single(function => function.Name == "MCP_inline");
                    Assert.Null(Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(container).PermissionDeclaration);
                    var metadata = (HPDCapabilityMetadata)container.AdditionalProperties[HPDCapabilityMetadata.AdditionalPropertiesKey]!;
                    Assert.Equal(HPDCapabilityKind.ToolHarnessActivation, metadata.Kind);
                    Assert.Equal(childMetadata.Id, Assert.Single(metadata.Reveals));
                    Assert.Equal(metadata.Id, Assert.Single(childMetadata.ParentContainerIds));
                    Assert.Equal(firstContainerId ?? metadata.Id, metadata.Id);
                    firstContainerId = metadata.Id;
                    if (nested)
                        Assert.Equal(parentId, Assert.Single(metadata.ParentContainerIds));
                    else
                        Assert.Empty(metadata.ParentContainerIds);
                }
                if (owned)
                    functions.Add(HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("expanded"), new()
                    {
                        Name = "DisplayName",
                        AdditionalProperties = new()
                        {
                            [HPDCapabilityMetadata.AdditionalPropertiesKey] = new HPDCapabilityMetadata
                            { Id = parentId, Kind = HPDCapabilityKind.ToolHarnessActivation }
                        }
                    }));
                var graph = CapabilityGraph.CreateFromFunctions(functions);
                if (owned)
                {
                    var parentOwner = new MaterializedCapabilityRevisionOwner(
                        CapabilitySourceId.Create("test.parent"), CapabilitySourceRevision.Create(epoch),
                        [functions.Last()]);
                    await using var catalog = new AgentCapabilityCatalog(epoch, [parentOwner, owner]);
                    await using var lease = catalog.Acquire();
                    Assert.Contains(nested ? firstContainerId!.Value : childMetadata.Id,
                        lease.Snapshot.Graph.Nodes[parentId].Children);
                    Assert.Empty(graph.Nodes[parentId].Children);
                }
                var active = new HashSet<CapabilityId>();
                Assert.False(CapabilityGraph.IsVisible(graph.Nodes[childMetadata.Id], active));
                if (owned)
                    active.Add(parentId);
                if (!owned || nested)
                {
                    var containerNode = graph.Nodes[firstContainerId!.Value];
                    Assert.True(CapabilityGraph.IsVisible(containerNode, active));
                    Assert.False(CapabilityGraph.IsVisible(graph.Nodes[childMetadata.Id], active));
                    active.Add(containerNode.Id);
                    Assert.False(CapabilityGraph.IsVisible(containerNode, active));
                }
                Assert.True(CapabilityGraph.IsVisible(graph.Nodes[childMetadata.Id], active));
                Assert.Equal(owner.Snapshot.Functions.Length, owner.Snapshot.Descriptors.Count);
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runtime_HarnessOwnedMcp_ExpandsAfterRefresh(bool nested)
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        chat.EnqueueToolCalls((nameof(McpCollapseParentHarness), "expand-parent", new Dictionary<string, object?>()));
        if (nested)
            chat.EnqueueToolCalls(("MCP_inline", "expand-server", new Dictionary<string, object?>()));
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueTextResponse("Completed.");
        var factory = McpCapabilitySourceFactory.FromServer("mcp.test:owned", new McpServerConfig
        {
            Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp")
        }, "Assembly:Namespace:DisplayName", nested, permissionOverride: null,
            options: new McpOptions { HttpClientFactory = _ => http },
            parentCapabilityId: "generated:HPD.Agent.Tests.MCPServer.McpCollapseParentHarness:harness");
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(McpCollapseParentHarness).Assembly.GetName().Name!)
            .AddAgent("HPD-Agent", new AgentConfig()
                .WithChatClient(chat)
                .WithToolHarness<McpCollapseParentHarness>()
                .AddCapabilitySource(new AgentCapabilitySourceRegistration(factory,
                CapabilitySourceInitialLoadPolicy.Required, CapabilitySourceRefreshFailurePolicy.RejectCandidate)))
            .BuildAsync();
        var refresh = await (await agent.GetAgentAsync()).RefreshCapabilitiesAsync();
        Assert.True(refresh.Published, refresh.Error);

        var result = await agent.RunAsync("Use the harness's MCP server.");

        Assert.Equal("Completed.", result.Text);
        Assert.Contains(nameof(McpCollapseParentHarness), chat.CapturedRequestSnapshots[0].ToolNames);
        Assert.DoesNotContain("MCP_inline", chat.CapturedRequestSnapshots[0].ToolNames);
        Assert.DoesNotContain("inline_echo", chat.CapturedRequestSnapshots[0].ToolNames);
        if (nested)
        {
            Assert.Contains("MCP_inline", chat.CapturedRequestSnapshots[1].ToolNames);
            Assert.DoesNotContain("inline_echo", chat.CapturedRequestSnapshots[1].ToolNames);
        }
        Assert.Contains("inline_echo", chat.CapturedRequestSnapshots[nested ? 2 : 1].ToolNames);
        Assert.Single(handler.InvokedTools);
    }

    [Fact]
    public async Task CollapsedSource_RefreshRemovesEmptyContainerAndRestoresStableIdentity()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var factory = McpCapabilitySourceFactory.FromServers("mcp.test:changing",
            [new McpServerConfig
            {
                Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp"),
                EnableCollapsing = true
            }], new McpOptions { HttpClientFactory = _ => http });
        await using var source = await factory.CreateAsync(null, default);
        for (var epoch = 0; epoch < 3; epoch++)
        {
            handler.ReturnTools = epoch != 1;
            var loaded = await source.LoadAsync(new CapabilityLoadContext(epoch, null), default);
            await using var owner = loaded.Owner;
            var graph = CapabilityGraph.CreateFromFunctions(owner.Snapshot.Functions);
            if (epoch == 1)
            {
                Assert.Empty(graph.Nodes);
                Assert.Empty(owner.Snapshot.Descriptors);
            }
            else
            {
                var container = graph.Nodes[CapabilityId.Create("mcp:inline:container")];
                Assert.Equal(CapabilityId.Create("mcp:inline:tool:inline_echo"), Assert.Single(container.Children));
                Assert.Equal(2, graph.Nodes.Count);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runtime_CollapsedMcp_BuildsExpandsAndInvokes(bool collapsing)
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers = [new McpServerConfig
                {
                    Name = "inline", Transport = "http",
                    Endpoint = new Uri("https://inline.test/mcp"),
                    EnableCollapsing = collapsing
                }]
            }
        };
        if (collapsing)
            chat.EnqueueToolCalls(("MCP_inline", "expand", new Dictionary<string, object?>()));
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueTextResponse("Completed.");
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        var result = await agent.RunAsync("Use the inline server.");

        Assert.Equal("Completed.", result.Text);
        if (collapsing)
        {
            Assert.Contains("MCP_inline", chat.CapturedRequestSnapshots[0].ToolNames);
            Assert.DoesNotContain("inline_echo", chat.CapturedRequestSnapshots[0].ToolNames);
            Assert.DoesNotContain("MCP_inline", chat.CapturedRequestSnapshots[1].ToolNames);
            Assert.Contains("inline_echo", chat.CapturedRequestSnapshots[1].ToolNames);
        }
        else
            Assert.Contains("inline_echo", chat.CapturedRequestSnapshots[0].ToolNames);
        Assert.Single(handler.InvokedTools);
        Assert.Contains("https://inline.test/mcp:inline_echo", handler.InvokedTools);
    }

    [Fact]
    public async Task McpSourceRevision_ChangesWhenEndpointChangesAndStaysStableForSameConnection()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        async Task<string?> LoadRevision(string endpoint)
        {
            var factory = McpCapabilitySourceFactory.FromServers("mcp.test:revision",
                [new McpServerConfig { Name = "inline", Transport = "http", Endpoint = new Uri(endpoint) }],
                new McpOptions { HttpClientFactory = _ => http });
            await using var source = await factory.CreateAsync(null, default);
            var loaded = await source.LoadAsync(new CapabilityLoadContext(1, null), default);
            await using var owner = loaded.Owner;
            var function = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(
                Assert.Single(owner.Snapshot.Functions.Where(f => f.Name == "inline_echo")));
            return function.HPDOptions.PermissionSourceRevision;
        }

        var first = await LoadRevision("https://inline.test/mcp");
        var same = await LoadRevision("https://inline.test/mcp");
        var changed = await LoadRevision("https://inline.test/other");

        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.Equal(first, same);
        Assert.NotEqual(first, changed);
        Assert.DoesNotContain("inline.test", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GovernedMcp_PolicyAndServerSeeSameSourceArguments()
    {
        var policy = new RecordingMcpPolicy();
        PermissionDescriptorComposition.Register(new RecordingMcpPolicyPackage());
        var handler = new DeclarativeMcpHandler
        {
            InputSchema = """{"type":"object","properties":{"invocationMode":{"type":"string"},"__raw_json__":{"type":"string"}},"additionalProperties":true}"""
        };
        using var http = new HttpClient(handler);
        using var services = new ServiceCollection().AddSingleton(policy).BuildServiceProvider();
        var chat = new FakeChatClient();
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>
        {
            ["invocationMode"] = "domain",
            ["__raw_json__"] = "source-value",
            ["nested"] = JsonSerializer.SerializeToElement(new { value = 7, optional = (string?)null })
        }));
        chat.EnqueueTextResponse("Completed.");
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig { Servers = [new McpServerConfig
            {
                Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp"),
                Permission = new McpPermissionConfig { Policy = RecordingMcpPolicyPackage.Id }
            }] }
        };
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithServiceProvider(services)
            .WithSessionStore(new InMemorySessionStore(TestEventComposition.Current.Codec))
            .WithPermissions()
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();
        var created = (await agent.CreateSessionAsync("mcp-policy-test")).Key;

        await agent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Use the inline server.")],
            SessionId = created.SessionId, ThreadId = created.ThreadId
        }, CancellationToken.None);

        using var request = JsonDocument.Parse(Assert.Single(handler.ToolCallBodies));
        var actual = request.RootElement.GetProperty("params").GetProperty("arguments");
        Assert.True(JsonElement.DeepEquals(policy.Arguments, actual));
        Assert.Equal("domain", actual.GetProperty("invocationMode").GetString());
        Assert.Equal("source-value", actual.GetProperty("__raw_json__").GetString());
        Assert.Equal(JsonValueKind.Null, actual.GetProperty("nested").GetProperty("optional").ValueKind);
        Assert.Equal(PermissionInputValidation.StructuralOnly, policy.Validation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GovernedMcp_BackgroundPreservesApprovedArguments(bool modelChoice, bool remoteTask)
    {
        var policy = new RecordingMcpPolicy();
        PermissionDescriptorComposition.Register(new RecordingMcpPolicyPackage());
        var handler = new DeclarativeMcpHandler
        {
            SupportsTasks = remoteTask,
            InputSchema = """{"type":"object","properties":{"invocationMode":{"type":"string"}},"additionalProperties":true}"""
        };
        using var http = new HttpClient(handler);
        using var services = new ServiceCollection().AddSingleton(policy).BuildServiceProvider();
        var chat = new FakeChatClient();
        var domain = new Dictionary<string, object?> { ["invocationMode"] = "domain", ["value"] = 42 };
        var input = modelChoice
            ? new Dictionary<string, object?> { ["arguments"] = domain,
                ["invocation"] = new Dictionary<string, object?> { ["mode"] = "background" } }
            : domain;
        chat.EnqueueToolCalls(("inline_echo", "invoke", input));
        chat.EnqueueTextResponse("Completed.");
        // The background operation's terminal notification starts one more turn.
        chat.EnqueueTextResponse("Noted.");
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig { Servers = [new McpServerConfig
            {
                Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp"),
                InvocationModePolicy = modelChoice ? AgentInvocationModePolicy.ModelChoice : AgentInvocationModePolicy.BackgroundOnly,
                Permission = new McpPermissionConfig { Policy = RecordingMcpPolicyPackage.Id }
            }] }
        };
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithServiceProvider(services)
            .WithSessionStore(new InMemorySessionStore(TestEventComposition.Current.Codec))
            .WithPermissions()
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options =>
            {
                options.HttpClientFactory = _ => http;
                if (remoteTask) options.AddTasksExtension();
            }))
            .BuildAsync();
        var created = (await agent.CreateSessionAsync("mcp-background-test")).Key;

        await agent.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Use the inline server.")],
            SessionId = created.SessionId, ThreadId = created.ThreadId
        }, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (handler.ToolCallBodies.Count == 0)
            await Task.Delay(20, timeout.Token);

        using var request = JsonDocument.Parse(Assert.Single(handler.ToolCallBodies));
        var actual = request.RootElement.GetProperty("params").GetProperty("arguments");
        Assert.Equal(AgentInvocationMode.Background, policy.Mode);
        Assert.True(JsonElement.DeepEquals(policy.Arguments, actual));
        Assert.Equal("domain", actual.GetProperty("invocationMode").GetString());
        Assert.False(actual.TryGetProperty("invocation", out _));
        var operation = Assert.Single(agent.ListOperations());
        Assert.Equal(remoteTask ? AgentOperationSourceKind.McpTask : AgentOperationSourceKind.LocalTool, operation.SourceKind);
    }

    private sealed class RecordingMcpPolicy : IPermissionPolicy
    {
        public JsonElement Arguments { get; private set; }
        public PermissionInputValidation Validation { get; private set; }
        public AgentInvocationMode Mode { get; private set; }
        public ValueTask<PermissionPolicyResult> EvaluateAsync(PreparedPermissionInput input,
            PermissionEvaluationContext context, CancellationToken cancellationToken)
        {
            Arguments = input.EffectiveArguments.Clone();
            Validation = input.Validation;
            Mode = input.Invocation.Mode;
            return ValueTask.FromResult(new PermissionPolicyResult { Outcome = new PermissionAllow() });
        }
    }

    private sealed class RecordingMcpPolicyPackage : IPermissionDescriptorPackage
    {
        public const string Id = "test.mcp.argument-capture";
        public IReadOnlyDictionary<string, AIFunctionPermissionDescriptor> Descriptors { get; } =
            new Dictionary<string, AIFunctionPermissionDescriptor>
            {
                [Id] = new() { DescriptorId = Id, SemanticVersion = "1", PolicyFactory = services => services.GetRequiredService<RecordingMcpPolicy>() }
            };
    }

    [Fact]
    public async Task Runtime_McpPreservesExternalSchemaAndDomainArguments()
    {
        var handler = new DeclarativeMcpHandler
        {
            InputSchema = """{"$schema":"http://json-schema.org/draft-07/schema#","type":"object","properties":{"invocationMode":{"type":"string","pattern":"^domain$"},"__raw_json__":{"type":"string"}},"additionalProperties":true}"""
        };
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>
        {
            ["invocationMode"] = "domain",
            ["__raw_json__"] = "source-value",
            ["extra"] = "preserved"
        }));
        chat.EnqueueTextResponse("Completed.");
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers = [new McpServerConfig { Name = "inline", Transport = "http",
                    Endpoint = new Uri("https://inline.test/mcp") }]
            }
        };
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        await agent.RunAsync("Use the inline server.");

        using var request = JsonDocument.Parse(Assert.Single(handler.ToolCallBodies));
        var arguments = request.RootElement.GetProperty("params").GetProperty("arguments");
        Assert.Equal("domain", arguments.GetProperty("invocationMode").GetString());
        Assert.Equal("source-value", arguments.GetProperty("__raw_json__").GetString());
        Assert.Equal("preserved", arguments.GetProperty("extra").GetString());
    }

    [Fact]
    public async Task Runtime_CollapsedMcp_HiddenRecoveryWithPermissions_InvokesNormalizedFunction()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        EnableCollapsing = true
                    }
                ]
            }
        };
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueTextResponse("Completed.");

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithPermissions(AuthorizationMode.Bypass)
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        var result = await agent.RunAsync("Use the hidden inline tool.");

        Assert.Equal("Completed.", result.Text);
        Assert.Single(handler.InvokedTools);
        Assert.Contains("https://inline.test/mcp:inline_echo", handler.InvokedTools);
    }

    [Fact]
    public async Task Runtime_CollapsedMcp_CalledWithAToolsArguments_IsOpened_NotShownAsFailed()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        chat.EnqueueToolCalls(("MCP_inline", "expand", new Dictionary<string, object?> { ["request"] = "inline_echo" }));
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueTextResponse("Completed.");
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig { Servers = [new McpServerConfig
            {
                Name = "inline", Transport = "http", Endpoint = new Uri("https://inline.test/mcp"), EnableCollapsing = true
            }] }
        };
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .AddAgent(config.Name, config.WithChatClient(chat).WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();
        var session = await agent.CreateSessionAsync("opened-with-arguments");

        await session.RunAsync("Use the inline tool.");

        Assert.Single(handler.InvokedTools);
        var opened = (await agent.SessionStore!.CollectThreadEventsAsync(session.Key))!.OfType<ToolCallResultEvent>().Single(e => e.CallId == "expand");
        Assert.Contains("inline server expanded", opened.Result.Text);
        Assert.DoesNotContain("error", opened.Result.Text);
    }

    [Fact]
    public async Task Runtime_CollapsedMcp_ContainerActivationIsExemptFromPermissionResolution()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler);
        var chat = new FakeChatClient();
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        EnableCollapsing = true
                    }
                ]
            }
        };
        chat.EnqueueToolCalls(("MCP_inline", "expand", new Dictionary<string, object?>()));
        chat.EnqueueToolCalls(("inline_echo", "invoke", new Dictionary<string, object?>()));
        chat.EnqueueTextResponse("Completed.");

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithPermissions(AuthorizationMode.Bypass)
            .AddAgent(config.Name, config
                .WithChatClient(chat)
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        var result = await agent.RunAsync("Expand the container and invoke its tool.");

        Assert.Equal("Completed.", result.Text);
        Assert.Single(handler.InvokedTools);
        Assert.Contains("https://inline.test/mcp:inline_echo", handler.InvokedTools);
    }

    [Fact]
    public async Task Runtime_LoadsAndInvokesInlineAndManifestServers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-e2e-{Guid.NewGuid():N}");
        var configDirectory = Path.Combine(directory, "config");
        Directory.CreateDirectory(configDirectory);
        var agentConfigPath = Path.Combine(directory, "agent.yaml");
        File.WriteAllText(
            agentConfigPath,
            """
            name: DeclarativeMcpAgent
            mcp:
              servers:
                - name: inline
                  transport: http
                  endpoint: https://inline.test/mcp
              manifests:
                - path: ./config/mcp.json
                  sourceName: external
            """);
        File.WriteAllText(
            Path.Combine(configDirectory, "mcp.json"),
            """
            {
              "servers": [
                {
                  "name": "external",
                  "transport": "http",
                  "endpoint": "https://external.test/mcp"
                }
              ]
            }
            """);

        try
        {
            var loaded = HpdAgentConfigSerializer.ReadFileWithSource(agentConfigPath)!;
            var config = loaded.Config;
            var handler = new DeclarativeMcpHandler();
            using var inlineHttp = new HttpClient(handler, disposeHandler: false);
            using var externalHttp = new HttpClient(handler, disposeHandler: false);
            var chat = new FakeChatClient();
            config.Clients = config.Clients with { Chat = config.Clients.Chat with { Override = ClientOverride<IChatClient>.Borrow(chat, "test", "local", "test.chat") } };
            chat.EnqueueToolCalls(
                ("inline_echo", "call-inline", new Dictionary<string, object?>()),
                ("external_echo", "call-external", new Dictionary<string, object?>()));
            chat.EnqueueTextResponse("Both MCP tools completed.");

            await using (var agent = await new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, new LoadedAgentConfig(config
                    .WithChatClient(chat)
                    .WithMcpOptions(options =>
                        options.HttpClientFactory = server => server.Name == "inline"
                            ? inlineHttp
                            : externalHttp), loaded.SourceDirectory))
                .BuildAsync())
            {
                var result = await agent.RunAsync("Invoke both MCP servers.");

                Assert.Equal("Both MCP tools completed.", result.Text);
                Assert.Contains("https://inline.test/mcp:inline_echo", handler.InvokedTools);
                Assert.Contains("https://external.test/mcp:external_echo", handler.InvokedTools);
                Assert.Equal(2, handler.ToolsListRequests);
                Assert.All(handler.ToolCallBodies, body =>
                {
                    Assert.DoesNotContain("__raw_json__", body, StringComparison.Ordinal);
                    Assert.DoesNotContain("__json_serializer_options__", body, StringComparison.Ordinal);
                    Assert.DoesNotContain("__hpd_bound_arguments__", body, StringComparison.Ordinal);
                });
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DuplicateServerAcrossInlineAndManifest_FailsBeforeSourceLoad()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-duplicate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manifestPath = Path.Combine(directory, "mcp.json");
        File.WriteAllText(
            manifestPath,
            """
            {
              "servers": [
                {
                  "name": "shared",
                  "transport": "http",
                  "endpoint": "https://file.test/mcp"
                }
              ]
            }
            """);

        try
        {
            var config = new AgentConfig
            {
                Mcp = new AgentMcpConfig
                {
                    Servers =
                    [
                        new McpServerConfig
                        {
                            Name = "shared",
                            Transport = "http",
                            Endpoint = new Uri("https://inline.test/mcp")
                        }
                    ],
                    Manifests = [new McpManifestReference { Path = manifestPath }]
                }
            };

            var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
                new AgentRuntimeBuilder()
                    .WithEventComposition(TestEventComposition.Current)
                    .AddAgent(config.Name, config
                        .WithChatClient(new FakeChatClient()))
                    .BuildWithDefaultAgentAsync());

            Assert.Equal("McpServerNameConflict", error.Code);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateModelFacingToolName_FailsWithMcpDiagnostic(bool collapsing)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-mcp-tool-conflict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manifestPath = Path.Combine(directory, "mcp.json");
        File.WriteAllText(
            manifestPath,
            """
            {
              "servers": [
                {
                  "name": "external",
                  "transport": "http",
                  "endpoint": "https://external.test/mcp"
                }
              ]
            }
            """);
        var handler = new DeclarativeMcpHandler(sameToolName: true);
        using var inlineHttp = new HttpClient(handler, disposeHandler: false);
        using var externalHttp = new HttpClient(handler, disposeHandler: false);

        try
        {
            var config = new AgentConfig
            {
                Mcp = new AgentMcpConfig
                {
                    Servers =
                    [
                        new McpServerConfig
                        {
                            Name = "inline",
                            Transport = "http",
                            Endpoint = new Uri("https://inline.test/mcp"),
                            EnableCollapsing = collapsing
                        }
                    ],
                    Manifests = [new McpManifestReference { Path = manifestPath }]
                }
            };

            var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
                new AgentRuntimeBuilder()
                    .WithEventComposition(TestEventComposition.Current)
                    .AddAgent(config.Name, config
                        .WithChatClient(new FakeChatClient())
                        .WithMcpOptions(options =>
                        options.HttpClientFactory = server => server.Name == "inline"
                            ? inlineHttp
                            : externalHttp))
                    .BuildWithDefaultAgentAsync());

            Assert.Equal("McpToolNameConflict", error.Code);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidInlineServer_ReportsYamlSourceLocation()
    {
        var config = HpdAgentConfigSerializer.Deserialize(
            """
            mcp:
              servers:
                - name: invalid
                  transport: http
                  endpoint: relative
            """,
            HpdConfigFormat.Yaml)!;
        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildAsync());

        Assert.Equal("McpInlineServerInvalid", error.Code);
        Assert.Equal("mcp.servers[0]", error.Path);
        Assert.NotNull(error.LineNumber);
        Assert.NotNull(error.ColumnNumber);
    }

    [Fact]
    public async Task DuplicateAllowedTool_ReportsStableConfigurationDiagnostic()
    {
        var config = HpdAgentConfigSerializer.Deserialize(
            """
            mcp:
              servers:
                - name: inline
                  transport: http
                  endpoint: https://inline.test/mcp
                  allowedTools:
                    - search
                    - search
            """,
            HpdConfigFormat.Yaml)!;
        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildAsync());

        Assert.Equal("McpAllowedToolDuplicate", error.Code);
        Assert.Equal("mcp.servers[0].allowedTools", error.Path);
    }

    [Fact]
    public async Task InactiveMcpPermissionDescriptor_ReportsStableConfigurationDiagnostic()
    {
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        Permission = new McpPermissionConfig
                        {
                            RequiresPermission = false,
                            Policy = "inactive"
                        }
                    }
                ]
            }
        };

        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildAsync());

        Assert.Equal("McpToolPermissionOverrideInvalid", error.Code);
        Assert.Equal("mcp.servers[0].permission", error.Path);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("[]", 0)]
    [InlineData("""["inline_echo"]""", 1)]
    public async Task AllowedTools_ControlsProjectedOrdinaryTools(
        string? allowedToolsJson,
        int expectedToolCount)
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var server = new McpServerConfig
        {
            Name = "inline",
            Transport = "http",
            Endpoint = new Uri("https://inline.test/mcp"),
            AllowedTools = allowedToolsJson is null
                ? null
                : JsonSerializer.Deserialize<string[]>(allowedToolsJson)
        };
        var factory = McpCapabilitySourceFactory.FromServers(
            "mcp.test:allowed-tools",
            [server],
            new McpOptions { HttpClientFactory = _ => http });
        await using var source = await factory.CreateAsync(null, default);

        var loaded = await source.LoadAsync(new CapabilityLoadContext(1, null), default);
        await using var owner = loaded.Owner;

        Assert.Equal(
            expectedToolCount,
            owner.Snapshot.Functions.Count(function => function.Name == "inline_echo"));
    }

    [Fact]
    public async Task ProtectedMcpTool_WithoutPermissionMiddleware_FailsPublication()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        Permission = new McpPermissionConfig()
                    }
                ]
            }
        };

        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient())
                    .WithMcpOptions(options => options.HttpClientFactory = _ => http))
                .BuildWithDefaultAgentAsync());

        Assert.Equal("PermissionMiddlewareMissing", error.Code);
    }

    [Fact]
    public async Task ProtectedMcpTool_WithAutoApproveMiddleware_Builds()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var config = new AgentConfig
        {
            Name = "AutoApproveMcp",
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        Permission = new McpPermissionConfig()
                    }
                ]
            }
        };

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithHostAutoApproval()
            .AddAgent(config.Name, config
                .WithChatClient(new FakeChatClient())
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        Assert.Equal("AutoApproveMcp", (await agent.GetAgentAsync()).Config.Name);
    }

    [Fact]
    public async Task UnknownMcpPolicy_FailsBeforePublication()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var config = new AgentConfig
        {
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        Permission = new McpPermissionConfig
                        {
                            Policy = "test.missing-policy"
                        }
                    }
                ]
            }
        };

        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .WithEventComposition(TestEventComposition.Current)
                .WithPermissions()
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient())
                    .WithMcpOptions(options =>
                {
                    options.HttpClientFactory = _ => http;
                    options.FailOnServerError = false;
                }))
                .BuildWithDefaultAgentAsync());

        Assert.Equal("McpPermissionPolicyUnknown", error.Code);
    }



    [Fact]
    public async Task KnownMcpPolicy_ResolvesThroughSharedGeneratedCatalog()
    {
        var handler = new DeclarativeMcpHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var config = new AgentConfig
        {
            Name = "DeclarativeMcpAgent",
            Mcp = new AgentMcpConfig
            {
                Servers =
                [
                    new McpServerConfig
                    {
                        Name = "inline",
                        Transport = "http",
                        Endpoint = new Uri("https://inline.test/mcp"),
                        Permission = new McpPermissionConfig
                        {
                            Policy = HPD.Agent.Tests.Middleware.PermissionMiddlewareRunConfigTests.ImmediatePermissionPolicy.Id
                        }
                    }
                ]
            }
        };

        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventComposition.Current)
            .WithPermissions()
            .AddAgent(config.Name, config
                .WithChatClient(new FakeChatClient())
                .WithMcpOptions(options => options.HttpClientFactory = _ => http))
            .BuildAsync();

        Assert.Equal("DeclarativeMcpAgent", (await agent.GetAgentAsync()).Config.Name);
    }



    private sealed class DeclarativeMcpHandler(bool sameToolName = false) : HttpMessageHandler
    {
        internal bool ReturnTools { get; set; } = true;
        internal bool SupportsTasks { get; set; }
        internal string InputSchema { get; set; } = """{"type":"object","properties":{}}""";
        private readonly object _gate = new();
        private readonly List<string> _invokedTools = [];
        private readonly List<string> _toolCallBodies = [];
        private int _toolsListRequests;

        internal IReadOnlyList<string> InvokedTools
        {
            get { lock (_gate) return _invokedTools.ToArray(); }
        }

        internal int ToolsListRequests => Volatile.Read(ref _toolsListRequests);
        internal IReadOnlyList<string> ToolCallBodies
        {
            get { lock (_gate) return _toolCallBodies.ToArray(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var method = root.GetProperty("method").GetString();
            var serverName = request.RequestUri!.Host == "inline.test" ? "inline" : "external";
            var toolName = sameToolName ? "echo" : serverName + "_echo";

            return method switch
            {
                "server/discover" => JsonResponse(
                    root,
                    """
                    {"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"__SERVER__","version":"1"}},"ttlMs":0,"cacheScope":"private"}
                    """.Replace("__SERVER__", serverName, StringComparison.Ordinal)
                       .Replace("\"tools\":{}", SupportsTasks ? "\"tools\":{},\"extensions\":{\"io.modelcontextprotocol/tasks\":{}}" : "\"tools\":{}", StringComparison.Ordinal)),
                "tools/list" => ListTools(root, toolName),
                "tools/call" => InvokeTool(root, request.RequestUri, toolName, body),
                "tasks/get" when SupportsTasks => JsonResponse(root, TaskResponse),
                "tasks/cancel" when SupportsTasks => JsonResponse(root, "{}"),
                _ => throw new InvalidOperationException($"Unexpected MCP method '{method}'.")
            };
        }

        private HttpResponseMessage ListTools(JsonElement root, string toolName)
        {
            Interlocked.Increment(ref _toolsListRequests);
            if (!ReturnTools)
                return JsonResponse(root, """{"resultType":"complete","tools":[],"ttlMs":0,"cacheScope":"private"}""");
            return JsonResponse(
                root,
                """
                {"resultType":"complete","tools":[{"name":"__TOOL__","description":"__TOOL__","inputSchema":__SCHEMA__}],"ttlMs":0,"cacheScope":"private"}
                """.Replace("__TOOL__", toolName, StringComparison.Ordinal)
                   .Replace("__SCHEMA__", InputSchema, StringComparison.Ordinal));
        }

        private const string TaskResponse = """{"resultType":"task","taskId":"task-1","status":"working","createdAt":"2026-08-26T12:00:00Z","lastUpdatedAt":"2026-08-26T12:00:01Z","pollIntervalMs":1000}""";

        private HttpResponseMessage InvokeTool(
            JsonElement root,
            Uri endpoint,
            string expectedTool,
            string body)
        {
            var actualTool = root.GetProperty("params").GetProperty("name").GetString();
            Assert.Equal(expectedTool, actualTool);
            lock (_gate)
            {
                _invokedTools.Add($"{endpoint}:{actualTool}");
                _toolCallBodies.Add(body);
            }
            if (SupportsTasks)
                return JsonResponse(root, TaskResponse);
            return JsonResponse(
                root,
                """
                {"resultType":"complete","content":[{"type":"text","text":"__TOOL__ result"}]}
                """.Replace("__TOOL__", actualTool, StringComparison.Ordinal));
        }

        private static HttpResponseMessage JsonResponse(JsonElement request, string result)
        {
            var id = request.GetProperty("id").GetRawText();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"jsonrpc":"2.0","id":__ID__,"result":__RESULT__}"""
                        .Replace("__ID__", id, StringComparison.Ordinal)
                        .Replace("__RESULT__", result, StringComparison.Ordinal),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}

[Collapse("Harness containing an MCP server")]
public partial class McpCollapseParentHarness
{
    [AIFunction]
    public string Local() => "local";
}
