using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Security;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPD.Agent.ToolHarness.Coding.Debugging.Adapters;
using HPD.Agent.ToolHarness.Coding.Debugging.Protocol;
using HPD.Environment.Contracts;
using HPD.Events;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Coding.Tests;

public sealed class DebugRuntimeBindingTests
{
    [Fact]
    public void Capture_retains_only_runtime_owned_services_and_opaque_scope()
    {
        var process = new ProbeProcessProvider();
        var manager = new DebugSessionManager(new DebugTerminalRecordStore(new DebugTerminalRecordStoreOptions()));
        var context = CreateContext(manager, Execution(process));

        var binding = DebugRuntimeBinding.Capture(context, requireProcessExecution: true);

        binding.AgentRuntimeRegistrationId.Should().Be(manager.RuntimeId);
        binding.SessionId.Should().Be("session-1");
        binding.ThreadId.Should().Be("thread-1");
        binding.ProcessExecution!.Commands.Processes.Should().BeSameAs(process);
        binding.ProcessSandbox.Mode.Should().Be(ProcessIsolationMode.Isolated, "nobody set any limits");
        binding.State.IsAvailable.Should().BeTrue();
        binding.State.Invalidate("ENVIRONMENT_LOST").Should().BeTrue();
        binding.State.Invalidate("SECOND_REASON").Should().BeFalse();
        binding.State.ReasonCode.Should().Be("ENVIRONMENT_LOST");
    }

    [Fact]
    public void Capture_fails_closed_without_an_authorized_execution_target()
    {
        var context = CreateContext(new DebugSessionManager(new DebugTerminalRecordStore(new DebugTerminalRecordStoreOptions())), processExecution: null);

        var action = () => DebugRuntimeBinding.Capture(context, requireProcessExecution: true);

        action.Should().Throw<InvalidOperationException>().WithMessage("*authorized process execution binding*");
    }

    [Fact]
    public void Capture_translates_every_workspace_root_into_explicit_sandbox_grants()
    {
        var container = Path.Combine(
            Path.GetTempPath(),
            "hpd-runtime-roots-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(container, "a");
        var second = Path.Combine(container, "b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var workspace = TestRuntimeWorkspace.Create(
            SandboxFolderRequest.HostDirectory(first, rootId: "a"),
            SandboxFolderRequest.HostDirectory(second, rootId: "b"));
        var isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };
        var execution = Execution(new ProbeProcessProvider());
        var context = CreateContext(
            new DebugSessionManager(new DebugTerminalRecordStore(
                new DebugTerminalRecordStoreOptions())),
            execution with { Commands = execution.Commands with { Isolation = isolation } },
            TestRuntimeWorkspace.RunConfig(workspace));

        var binding = DebugRuntimeBinding.Capture(context, requireProcessExecution: true);

        binding.ProcessSandbox.Should().BeSameAs(isolation);
    }

    [Fact]
    public async Task Environment_tool_probe_is_direct_bounded_shell_free_and_trust_gated()
    {
        var process = new ProbeProcessProvider();
        var resolver = new EnvironmentDebugAdapterToolResolver();
        var descriptor = Descriptor();
        var denied = Resolution(Execution(process), DebugAdapterTrustLevel.Denied);

        var deniedResult = await resolver.ResolveAsync(descriptor, denied);
        var trustedResult = await resolver.ResolveAsync(descriptor, Resolution(Execution(process), DebugAdapterTrustLevel.Trusted));

        deniedResult.SafeReasonCode.Should().Be("ADAPTER_PACKAGE_NOT_TRUSTED");
        process.RunCount.Should().Be(1);
        trustedResult.Available.Should().BeTrue();
        trustedResult.Version.Should().Be("fixture 1.2.3");
        trustedResult.SearchScope.Should().Be(DebugAdapterToolSearchScope.GlobalCommand);
        trustedResult.ProcessProviderId.Should().Be("test.process");
        process.LastSpec!.Command.FileName.Should().Be("fixture-adapter");
        process.LastSpec.Command.Arguments.Should().Equal("--version");
        process.LastSpec.Policy.Timeout.Should().Be(TimeSpan.FromSeconds(15), "the first start from a cold disk is slow");
        process.LastSpec.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        process.LastSpec.Io.StandardInput.Kind.Should().Be(ProcessInputKind.None);
    }

    [Fact]
    public async Task Debugpy_probe_imports_the_adapter_instead_of_assuming_version_switch_support()
    {
        var process = new ProbeProcessProvider();
        var (descriptor, factory) = Declared("debugpy");

        var result = await factory.ProbeAsync(descriptor, Resolution(Execution(process), DebugAdapterTrustLevel.Trusted));

        result.Kind.Should().Be(DebugAdapterAvailabilityKind.Available);
        process.Ran.Should().ContainSingle(static spec => spec.Command.FileName != "sh").Which.Command.Arguments.Should().Equal(
            "-I",
            "-c",
            "import debugpy; import debugpy.adapter; print(debugpy.__version__)");
    }

    [Fact]
    public async Task Environment_policy_violation_is_reported_as_denied_not_missing()
    {
        var process = new ProbeProcessProvider
        {
            Violations = [new ProcessViolation("ExecutableAllowlist", "command denied")]
        };

        var result = await new EnvironmentDebugAdapterToolResolver().ResolveAsync(
            Descriptor(),
            Resolution(Execution(process), DebugAdapterTrustLevel.Trusted));

        result.Available.Should().BeFalse();
        result.SafeReasonCode.Should().Be("ADAPTER_PROBE_DENIED_BY_ENVIRONMENT_POLICY");
    }

    [Fact]
    public async Task A_debugger_that_does_not_answer_in_time_is_not_called_missing()
    {
        var result = await new EnvironmentDebugAdapterToolResolver().ResolveAsync(
            Descriptor(),
            Resolution(Execution(new ProbeProcessProvider { Completion = ProcessCompletionKind.TimedOut }), DebugAdapterTrustLevel.Trusted));

        result.Available.Should().BeFalse();
        result.SafeReasonCode.Should().Be("ADAPTER_DID_NOT_ANSWER");
    }

    [Fact]
    public async Task Standard_factory_builds_owned_authorized_stdio_plans_for_launch_and_attach()
    {
        var process = new ProbeProcessProvider();
        var environment = new Dictionary<string, string?> { ["SAFE"] = "before" };
        var resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted) with
        {
            FilteredEnvironment = environment
        };
        var descriptor = Descriptor() with { ArgumentHints = ["--dap"] };
        var factory = new StandardDebugAdapterFactory(new EnvironmentDebugAdapterToolResolver());
        using var document = JsonDocument.Parse("{\"program\":\"fixture\"}");

        var launch = await factory.CreateLaunchPlanAsync(descriptor, new DebugLaunchContext
        {
            Resolution = resolution,
            Target = "/workspace/fixture",
            WorkingDirectory = "/workspace",
            Configuration = document.RootElement
        });
        var attach = await factory.CreateAttachPlanAsync(descriptor, new DebugAttachContext
        {
            Resolution = resolution,
            ProcessId = "42",
            WorkingDirectory = "/workspace",
            Configuration = document.RootElement
        });
        environment["SAFE"] = "after";
        document.Dispose();

        launch.ResolvedCommand.Should().Be("fixture-adapter");
        launch.CommandArguments.Should().Equal("--dap");
        launch.ToolSearchScope.Should().Be(DebugAdapterToolSearchScope.GlobalCommand);
        launch.ProcessProviderId.Should().Be("test.process");
        launch.ProcessExecution.Should().BeSameAs(resolution.ProcessExecution);
        launch.ExecutionTarget.Should().Be(resolution.ProcessExecution!.Commands.Target);
        launch.PackageProvenance.PackageId.Should().Be("fixture");
        launch.TrustDecision.Should().BeSameAs(resolution.TrustDecision);
        launch.AuthorizationScope.Should().Be("debug.adapter.launch");
        launch.CanonicalWorkingDirectory.Should().Be("/workspace");
        launch.ToolProvenance.LocationIdentity.Should().Be("fixture-adapter");
        launch.FilteredEnvironment["SAFE"].Should().Be("before");
        launch.Arguments.GetProperty("program").GetString().Should().Be("fixture");
        attach.AdapterId.Should().Be("fixture");
        attach.Arguments.GetProperty("program").GetString().Should().Be("fixture");
    }

    [Fact]
    public async Task Transport_factory_starts_directly_through_the_captured_provider_and_target()
    {
        var process = new ProbeProcessProvider();
        var resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted);
        using var document = JsonDocument.Parse("{}");
        var plan = await new StandardDebugAdapterFactory(new EnvironmentDebugAdapterToolResolver())
            .CreateLaunchPlanAsync(Descriptor(), new DebugLaunchContext
            {
                Resolution = resolution,
                Target = "/workspace/fixture",
                WorkingDirectory = "/workspace",
                Configuration = document.RootElement
            });

        await using var transport = await new DebugProtocolTransportFactory().CreateAsync(plan);

        process.StartCount.Should().Be(1);
        process.StartOutputSink.Should().BeNull();
        process.LastSpec!.Target.Should().Be(resolution.ProcessExecution!.Commands.Target);
        process.LastSpec.Command.FileName.Should().Be("fixture-adapter");
        process.LastSpec.Command.WorkingDirectory.Should().Be("/workspace");
        process.LastSpec.Io.StandardInput.Kind.Should().Be(ProcessInputKind.Stream);
        process.LastSpec.Io.StandardOutput.Capture.Should().BeFalse();
        process.LastSpec.Io.StandardOutput.Stream.Should().BeTrue();
        process.LastSpec.Isolation.Network.Mode.Should().Be(NetworkEgressMode.Blocked);
        process.LastSpec.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
    }

    [Theory]
    [InlineData(false, "initialize", "launch", "setBreakpoints", "configurationDone")]
    [InlineData(true, "initialize", "setBreakpoints", "launch", "configurationDone")]
    public async Task Breakpoints_wait_until_the_debugger_can_take_them(bool startsAtOnce, params string[] asked)
    {
        EagerDebugger? debugger = null;
        var process = new ProbeProcessProvider { Started = spec => debugger = new EagerDebugger(spec) };
        using var document = JsonDocument.Parse("{}");
        var plan = await new StandardDebugAdapterFactory(new EnvironmentDebugAdapterToolResolver()).CreateLaunchPlanAsync(Descriptor(), new()
        {
            Resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted),
            Target = "/workspace/fixture",
            WorkingDirectory = "/workspace",
            Configuration = document.RootElement
        });
        plan = plan with { StartsAtOnce = startsAtOnce };
        await using var manager = new DebugSessionManager(new DebugTerminalRecordStore(new DebugTerminalRecordStoreOptions()));
        var runtime = DebugRuntimeBinding.Capture(CreateContext(manager, Execution(process)), requireProcessExecution: true);
        var ownership = new DebugTreeOwnership(manager.RuntimeId, "session-1", "thread-1", "tree", plan.EnvironmentId);
        await using var tree = new DebugSessionTree
        {
            Ownership = ownership,
            RootSessionId = "root",
            RuntimeBinding = runtime,
            Authorization = DebugTreeAuthorization.Create(runtime, ownership, plan, DebugSemanticStartKind.DirectLaunch, "test", new()),
            Artifacts = new DebugArtifactWriter(null, ContentScope.Create("debug:test"), new Dictionary<string, string>()),
            EventPublisher = null
        };

        await new DebugProtocolSessionStarter(new DebugProtocolTransportFactory(), new DebugInitializePolicy()).StartAsync(
            tree, "root", null, plan, null,
            new() { Source = [new("/workspace/fixture", 1)] }, DebugInitialBreakpointPolicy.AllowPending,
            new() { Runtime = runtime, ExecutionPlan = null!, Permission = null!, ExecutionContext = null!, InitializeFeatures = new() },
            CancellationToken.None,
            static (session, _, coordinator, _) => session.HandlerRegistrations.Add(session.Protocol.OnEvent(
                HPD.Agent.ToolHarness.Coding.Debugging.Protocol.Generated.DebugProtocolDescriptors.InitializedEvent,
                _ =>
                {
                    coordinator.ObserveInitialized();
                    return ValueTask.CompletedTask;
                })),
            static (_, _) => null!, static (_, _) => null!,
            new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);

        debugger!.Asked.Should().Equal(asked);
    }

    [Fact]
    public async Task Attach_transport_remains_fail_closed_isolated()
    {
        var process = new ProbeProcessProvider();
        var resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted);
        using var document = JsonDocument.Parse("{}");
        var plan = await new StandardDebugAdapterFactory(
                new EnvironmentDebugAdapterToolResolver())
            .CreateAttachPlanAsync(Descriptor(), new DebugAttachContext
            {
                Resolution = resolution,
                ProcessId = "42",
                WorkingDirectory = "/workspace",
                Configuration = document.RootElement
            });

        await using var transport =
            await new DebugProtocolTransportFactory().CreateAsync(plan);

        process.StartCount.Should().Be(1);
        process.LastSpec!.Isolation.Mode.Should().Be(ProcessIsolationMode.Isolated);
    }

    [Fact]
    public async Task Full_access_policy_disables_launch_adapter_process_isolation()
    {
        var process = new ProbeProcessProvider();
        var resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted) with
        {
            ProcessSandbox = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled }
        };
        using var document = JsonDocument.Parse("{}");
        var plan = await new StandardDebugAdapterFactory(
                new EnvironmentDebugAdapterToolResolver())
            .CreateLaunchPlanAsync(Descriptor(), new DebugLaunchContext
            {
                Resolution = resolution,
                Target = "/workspace/fixture",
                WorkingDirectory = "/workspace",
                Configuration = document.RootElement
            });

        await using var transport =
            await new DebugProtocolTransportFactory().CreateAsync(plan);

        process.LastSpec!.Isolation.Mode.Should().Be(ProcessIsolationMode.Disabled);
    }

    [Fact]
    public async Task Resolver_executes_only_host_approved_candidates_and_preserves_their_scope()
    {
        var process = new ProbeProcessProvider();
        var resolver = new EnvironmentDebugAdapterToolResolver(new FixedSearchPolicy(new DebugAdapterToolCandidate
        {
            Command = "/workspace/.tools/fixture-adapter",
            ProbeArguments = ["probe"],
            SearchScope = DebugAdapterToolSearchScope.WorkspaceLocal,
            LocationIdentity = "workspace:.tools/fixture-adapter",
            ContentDigest = "sha256:test",
            LaunchArguments = ["qualified-launch"]
        }));

        var result = await resolver.ResolveAsync(
            Descriptor(),
            Resolution(Execution(process), DebugAdapterTrustLevel.Trusted));

        process.LastSpec!.Command.FileName.Should().Be("/workspace/.tools/fixture-adapter");
        process.LastSpec.Command.Arguments.Should().Equal("probe");
        result.SearchScope.Should().Be(DebugAdapterToolSearchScope.WorkspaceLocal);
        result.LocationIdentity.Should().Be("workspace:.tools/fixture-adapter");
        result.ContentDigest.Should().Be("sha256:test");
        result.LaunchArguments.Should().Equal("qualified-launch");
    }

    [Fact]
    public void Configured_search_policy_rejects_unbounded_or_unsafe_locations()
    {
        var action = () => new ConfiguredDebugAdapterToolSearchPolicy([new()
        {
            AdapterId = "fixture",
            Command = "fixture\0adapter",
            ProbeArguments = ["--version"],
            SearchScope = DebugAdapterToolSearchScope.PackageManaged,
            LocationIdentity = "package:fixture@1"
        }]);

        action.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(DebugAdapterToolSearchScope.WorkspaceLocal)]
    [InlineData(DebugAdapterToolSearchScope.PackageManaged)]
    [InlineData(DebugAdapterToolSearchScope.ManagedAssembly)]
    [InlineData(DebugAdapterToolSearchScope.GlobalCommand)]
    public async Task Configured_search_policy_materializes_every_approved_scope_immutably(DebugAdapterToolSearchScope scope)
    {
        var launchArguments = new[] { "before" };
        var policy = new ConfiguredDebugAdapterToolSearchPolicy([new()
        {
            AdapterId = "fixture",
            Command = "approved-adapter",
            ProbeArguments = ["probe"],
            LaunchArguments = launchArguments,
            SearchScope = scope,
            LocationIdentity = $"{scope}:fixture"
        }]);
        launchArguments[0] = "after";

        var candidate = (await policy.GetApprovedCandidatesAsync(Descriptor(),
            Resolution(Execution(new ProbeProcessProvider()), DebugAdapterTrustLevel.Trusted))).Single();

        candidate.SearchScope.Should().Be(scope);
        candidate.LaunchArguments.Should().Equal("before");
        candidate.LaunchArguments.Should().NotBeOfType<string[]>();
    }

    [Fact]
    public async Task The_declaration_says_how_each_debugger_is_checked_and_started()
    {
        var delve = await PlanAsync("delve", "{}");
        var codeLldb = await PlanAsync("codelldb", "{}");
        var javaScript = await PlanAsync("javascript", "{}");
        var ruby = await PlanAsync("rdbg", """{ "program": "/workspace/app.rb", "args": ["one"] }""");

        delve.Checked.Should().Equal("version");
        delve.Transport.Command.Should().Be("sh", "its port can only be reached where it runs");
        delve.Transport.Arguments.Should().EndWith(["dlv", "dap", "--listen=127.0.0.1:0"]);
        codeLldb.Checked.Should().Equal("--help");
        codeLldb.Transport.Command.Should().Be("codelldb", "it speaks over its input and output");
        javaScript.Transport.Command.Should().Be("node");
        javaScript.Transport.Arguments.Should().EndWith(["js-debug-adapter", "0", "127.0.0.1"]);
        ruby.Transport.Command.Should().Be("ruby");
        ruby.Transport.Arguments.Should().EndWith(["rdbg", "--open", "--port", "0", "--", "/workspace/app.rb", "one"]);

        static async Task<(IReadOnlyList<string> Checked, DebugAdapterTransportPlan Transport)> PlanAsync(string debugger, string configuration)
        {
            var process = new ProbeProcessProvider();
            var (descriptor, factory) = Declared(debugger);
            using var arguments = JsonDocument.Parse(configuration);
            var plan = await factory.CreateLaunchPlanAsync(descriptor, new()
            {
                Resolution = Resolution(Execution(process), DebugAdapterTrustLevel.Trusted),
                Target = "/workspace",
                WorkingDirectory = "/workspace",
                Configuration = arguments.RootElement
            });
            return (process.Ran[0].Command.Arguments, plan.Transport);
        }
    }

    [Theory]
    [InlineData("rdbg", true, true, null)]
    [InlineData("rdbg", false, false, null)]
    [InlineData("delve", true, false, "main.main")]
    [InlineData("delve", false, false, null)]
    [InlineData("codelldb", true, false, null)]
    public async Task A_debugger_that_does_not_stop_well_at_the_start_is_asked_in_another_way(
        string debugger, bool stops, bool attaches, string? entryFunction)
    {
        var (descriptor, factory) = Declared(debugger);
        using var arguments = JsonDocument.Parse($$"""{ "program": "/workspace/app", "stopOnEntry": {{(stops ? "true" : "false")}} }""");

        var plan = await factory.CreateLaunchPlanAsync(descriptor, new()
        {
            Resolution = Resolution(Execution(new ProbeProcessProvider()), DebugAdapterTrustLevel.Trusted),
            Target = "/workspace/app",
            WorkingDirectory = "/workspace",
            Configuration = arguments.RootElement
        });

        plan.Method.Should().Be(DebugAdapterStartMethod.Launch);
        plan.AttachesToStart.Should().Be(attaches);
        plan.EntryFunction.Should().Be(entryFunction);
        plan.Arguments.GetProperty("stopOnEntry").GetBoolean().Should().Be(stops && entryFunction is null);
    }

    [Theory]
    [InlineData("gdb", "/unseen", "ADAPTER_CANNOT_SEE_PROCESSES")]
    [InlineData("netcoredbg", "/unseen", "ADAPTER_CANNOT_SEE_PROCESSES")]
    [InlineData("codelldb", "/unseen", "ADAPTER_CANNOT_SEE_PROCESSES")]
    [InlineData("lldb-dap", "/unseen", "ADAPTER_CANNOT_SEE_PROCESSES")]
    [InlineData("delve", "/unseen", "ADAPTER_CANNOT_SEE_PROCESSES")]
    [InlineData("javascript", "/forbidden", "ADAPTER_CANNOT_USE_SOCKETS")]
    [InlineData("debugpy", "/forbidden", "ADAPTER_CANNOT_OPEN_PORTS")]
    public async Task A_debugger_is_refused_where_what_it_needs_is_missing(string debugger, string answer, string reason)
    {
        var (descriptor, factory) = Declared(debugger);

        var works = await factory.ProbeAsync(descriptor, Resolution(Execution(new ProbeProcessProvider()), DebugAdapterTrustLevel.Trusted));
        var refused = await factory.ProbeAsync(descriptor, Resolution(Execution(new ProbeProcessProvider { ShellSays = answer }), DebugAdapterTrustLevel.Trusted));

        works.Kind.Should().Be(DebugAdapterAvailabilityKind.Available);
        refused.Kind.Should().Be(DebugAdapterAvailabilityKind.Unavailable);
        refused.SafeReasonCode.Should().Be(reason);
    }

    public static TheoryData<string> Listening => [.. BuiltInDebugAdapterCatalog.Entries.Where(static entry => entry.Descriptor.Port is not null).Select(static entry => entry.Descriptor.Id)];

    [Theory]
    [MemberData(nameof(Listening))]
    public async Task A_debugger_that_listens_on_a_port_is_refused_where_others_could_connect(string debugger)
    {
        var (descriptor, factory) = Declared(debugger);
        var alone = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };
        var shared = alone with { Network = new NetworkEgressPolicy { Mode = NetworkEgressMode.Unrestricted } };
        DebugAdapterResolutionContext Place(string provider, ProcessIsolationPolicy isolation) =>
            Resolution(Execution(new ProbeProcessProvider { ProviderId = new(provider) }), DebugAdapterTrustLevel.Trusted) with { ProcessSandbox = isolation };
        async Task<string?> RefusedAsync(string provider, ProcessIsolationPolicy isolation) =>
            (await factory.ProbeAsync(descriptor, Place(provider, isolation))).SafeReasonCode;

        (await RefusedAsync("hpd.execution.host-process", shared)).Should().Be("ADAPTER_PORT_OPEN_TO_OTHERS");
        (await RefusedAsync("hpd.execution.host-process", alone with { Mode = ProcessIsolationMode.Disabled })).Should().Be("ADAPTER_PORT_OPEN_TO_OTHERS");
        (await RefusedAsync("hpd.execution.host-process", alone) == "ADAPTER_PORT_OPEN_TO_OTHERS").Should().Be(!OperatingSystem.IsLinux());
        (await RefusedAsync("hpd.execution.docker-containers", shared)).Should().NotBe("ADAPTER_PORT_OPEN_TO_OTHERS");

        using var configuration = JsonDocument.Parse("{}");
        var plan = async () => await factory.CreateAttachPlanAsync(descriptor, new()
        {
            Resolution = Place("hpd.execution.host-process", shared), WorkingDirectory = "/workspace", Configuration = configuration.RootElement
        });
        await plan.Should().ThrowAsync<InvalidOperationException>("nobody has to ask first").WithMessage("*ADAPTER_PORT_OPEN_TO_OTHERS*");
    }

    private static (DebugAdapterDescriptor Descriptor, IDebugAdapterFactory Factory) Declared(string debugger)
    {
        var catalog = new ServiceCollection().AddHPDCodingDebugging().AddHPDBuiltInDebugAdapters().BuildServiceProvider().GetRequiredService<DebugAdapterCatalog>();
        catalog.TryGet(debugger, out var entry).Should().BeTrue();
        return (entry.Descriptor, catalog.GetFactory(debugger));
    }

    private static DebugAdapterDescriptor Descriptor() => new()
    {
        Id = "fixture",
        Languages = ["fixture"],
        FileExtensions = [".fixture"],
        RootMarkers = [],
        TargetKinds = DebugTargetKind.SourceFile,
        CommandHints = ["fixture-adapter"],
        Provenance = new() { PackageId = "fixture", PackageVersion = "1", AssemblyName = "fixture" }
    };

    private static DebugAdapterResolutionContext Resolution(EnvironmentExecution execution, DebugAdapterTrustLevel trust) => new()
    {
        WorkspaceRoot = "/workspace",
        EnvironmentId = execution.EnvironmentId,
        TargetPlatform = "linux-x64",
        PolicyRevision = 1,
        ProcessExecution = execution,
        TrustDecision = new() { TrustLevel = trust, PolicyRevision = "1", ReasonCode = "TEST" }
    };

    private static EnvironmentExecution Execution(IProcessProvider process) => new()
    {
        EnvironmentId = "test-environment",
        Commands = new EnvironmentCommandAccess
        {
            Processes = process,
            Target = new TargetHandle<ExecutionUnit>(
                new TargetRoute { Kind = new TargetKind("test.execution-unit"), Scope = new ResourceScope("test") },
                TargetHandleLifetime.LiveCapability,
                TargetHandleAuthority.Control | TargetHandleAuthority.Observe),
            Isolation = ProcessIsolationPolicy.Default,
            EnforcementLocation = SandboxEnforcementLocation.Host,
        },
    };

    private static FunctionExecutionContext CreateContext(
        IDebugSessionManager manager,
        EnvironmentExecution? processExecution,
        AgentRunConfig? runConfig = null)
    {
        runConfig ??= new AgentRunConfig();
        var function = AIFunctionFactory.Create(() => "ok", new AIFunctionFactoryOptions { Name = "debug_test", Description = "test" });
        var state = AgentLoopState.InitialSafe([], "run-1", "AgentA");
        var session = new Session("session-1");
        var thread = new Thread("session-1", "test-agent") { Id = "thread-1" };
        var coordinator = new EventCoordinator();
        var agentContext = new AgentContext("AgentA", state, coordinator, session, thread, CancellationToken.None);
        agentContext.RuntimeCapabilities.Set(manager);
        agentContext.RuntimeCapabilities.Set(new DebugRuntimeBindingState());
        var workspace = TestRuntimeWorkspace.FromRunConfig(runConfig);
        agentContext.RuntimeCapabilities.Give(workspace);
        if (processExecution is not null)
            agentContext.RuntimeCapabilities.Give(processExecution);
        var before = agentContext.AsBeforeFunction(function, "call-1", new Dictionary<string, object?>(), runConfig, null, null);
        var request = new FunctionRequest
        {
            Function = function,
            CallId = "call-1",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            RunConfig = runConfig,
            ResultMetadata = new ToolResultMetadata(),
            EventCoordinator = coordinator
        };
        return FunctionExecutionContext.CreateChild(before, request);
    }

    private sealed class ProbeProcessProvider : IProcessProvider
    {
        public ProviderId ProviderId { get; init; } = new("test.process");
        public int RunCount { get; private set; }
        public int StartCount { get; private set; }
        public IProcessOutputSink? StartOutputSink { get; private set; }
        public ProcessInvocationSpec? LastSpec { get; private set; }
        public List<ProcessInvocationSpec> Ran { get; } = [];

        /// <summary>What a script answers here.</summary>
        public string? ShellSays { get; init; }
        public Func<ProcessInvocationSpec, IProcessInvocationHandle>? Started { get; init; }
        public ProcessCompletionKind Completion { get; init; } = ProcessCompletionKind.Exited;
        public IReadOnlyList<ProcessViolation> Violations { get; init; } = [];

        public ValueTask<ProcessInvocationResult> RunAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default)
        {
            RunCount++;
            LastSpec = spec;
            Ran.Add(spec);
            return ValueTask.FromResult(new ProcessInvocationResult
            {
                ExitCode = 0,
                CompletionKind = Completion,
                Violations = Violations,
                Output = new ProcessCapturedOutput
                {
                    Stdout = new ProcessStreamOutput { CapturedBytes = Encoding.UTF8.GetBytes(spec.Command.FileName == "sh" && ShellSays is { } said ? said + "\n" : "fixture 1.2.3\n") },
                    Stderr = new ProcessStreamOutput(),
                    OutputDrainTimeout = TimeSpan.Zero
                }
            });
        }

        public ValueTask<IProcessInvocationHandle> StartAsync(ProcessInvocationSpec spec, IProcessOutputSink? output = null, CancellationToken cancellationToken = default)
        {
            StartCount++;
            LastSpec = spec;
            StartOutputSink = output;
            return ValueTask.FromResult(Started?.Invoke(spec) ?? new EmptyInvocationHandle(spec));
        }
        public ValueTask SignalAsync(TargetHandle<ProcessInvocation> process, ProcessSignal signal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask ResizeTerminalAsync(TargetHandle<ProcessInvocation> process, TerminalSpec size, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ProcessInvocationResult> WaitAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync(TargetHandle<ProcessInvocation> process, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private class EmptyInvocationHandle(ProcessInvocationSpec spec) : IProcessInvocationHandle
    {
        public TargetHandle<ProcessInvocation> Handle { get; } = new(
            new TargetRoute { Kind = new("test.process"), Scope = new("test") },
            TargetHandleLifetime.LiveCapability,
            TargetHandleAuthority.Control | TargetHandleAuthority.Observe);
        public ResourceRef<ProcessInvocation>? Resource => null;
        public ProcessInvocationSpec Spec { get; } = spec;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public virtual ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask CloseStdinAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(ProcessSignal signal, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask StopAsync(ProcessStopRequest request, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeTerminalAsync(TerminalSpec size, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<ProcessInvocationResult> WaitAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new ProcessInvocationResult
        {
            CompletionKind = ProcessCompletionKind.Completed,
            Output = new() { Stdout = new(), Stderr = new(), OutputDrainTimeout = TimeSpan.Zero }
        });
        public virtual async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>It says that it is ready for breakpoints before it answers the first request, and accepts everything.</summary>
    private sealed class EagerDebugger(ProcessInvocationSpec spec) : EmptyInvocationHandle(spec)
    {
        private readonly System.Threading.Channels.Channel<byte[]> _says = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private readonly DebugProtocolFramer _framer = new();

        public List<string> Asked { get; } = [];

        public override async ValueTask WriteStdinAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            foreach (var frame in _framer.Append(bytes.Span))
            {
                using var request = JsonDocument.Parse(frame);
                var command = request.RootElement.GetProperty("command").GetString()!;
                Asked.Add(command);
                if (command == "initialize")
                {
                    Say("""{"seq":1,"type":"event","event":"initialized"}""");
                    await Task.Delay(100, cancellationToken);
                }
                var body = command switch
                {
                    "initialize" => """{"supportsConfigurationDoneRequest":true}""",
                    "setBreakpoints" => """{"breakpoints":[{"id":1,"verified":true}]}""",
                    _ => "{}"
                };
                Say($$"""{"seq":2,"type":"response","request_seq":{{request.RootElement.GetProperty("seq")}},"success":true,"command":"{{command}}","body":{{body}}}""");
            }
        }

        private void Say(string message) => _says.Writer.TryWrite(Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(message)}\r\n\r\n{message}"));

        public override async IAsyncEnumerable<ProcessOutputChunk> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var bytes in _says.Reader.ReadAllAsync(cancellationToken))
                yield return new(Handle, ProcessOutputStream.Stdout, 0, DateTimeOffset.UtcNow, bytes, ProcessOutputChunkFlags.None);
        }
    }

    private sealed class FixedSearchPolicy(params DebugAdapterToolCandidate[] candidates) : IDebugAdapterToolSearchPolicy
    {
        public ValueTask<IReadOnlyList<DebugAdapterToolCandidate>> GetApprovedCandidatesAsync(
            DebugAdapterDescriptor descriptor,
            DebugAdapterResolutionContext context,
            CancellationToken cancellationToken = default) => new(candidates);
    }
}
