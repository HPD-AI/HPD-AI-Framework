using HPD.Environment.Sandboxing.Platforms.Windows;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Xunit;

namespace HPD.Environment.HostProcess.Tests.Workspaces;

public sealed class HostProcessSandboxTests
{
    [SkippableFact]
    public async Task Windows_commands_and_file_tools_share_the_live_workspace()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        var project = Directory.CreateTempSubdirectory("hpd-project-");
        var reference = Directory.CreateTempSubdirectory("hpd-reference-");
        try
        {
            string original = Path.Combine(project.FullName, "project.txt");
            File.WriteAllText(original, "original");
            string referenceFile = Path.Combine(reference.FullName, "reference.txt");
            File.WriteAllText(referenceFile, "reference");
            string[] ReadAceIdentities() => System.IO.FileSystemAclExtensions.GetAccessControl(
                    project, System.Security.AccessControl.AccessControlSections.Access)
                .GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference.Value)
                .Order(StringComparer.Ordinal)
                .ToArray();
            string[] originalAces = ReadAceIdentities();
            await using var unit = await new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(ObservationOnlyOptions() with
            {
                Workspaces = [
                    SandboxWorkspaceRequest.HostDirectory(project.FullName),
                    SandboxWorkspaceRequest.HostDirectory(reference.FullName, AccessMode.ReadOnly, rootId: "reference"),
                ],
            });
            // A container sees a folder without a change to who else may use it.
            if (WindowsContainer.IsAvailable)
                ReadAceIdentities().Should().Equal(originalAces);
            else
                ReadAceIdentities().Should().NotEqual(originalAces);
            var session = unit.Sandbox;
            var path = new WorkspacePath(new WorkspaceRootId("workspace"), "project.txt");
            string cwd = session.Workspace!.Paths.ToExecutionPath(session.Workspace!.WorkingDirectory).Value;
            async Task<ProcessInvocationResult> RunAsync(string command, string? directory = null) =>
                await session.Processes.RunAsync(new ProcessInvocationSpec
                {
                    Target = session.Target,
                    Isolation = session.Isolation,
                    Command = new ProcessCommandSpec
                    {
                        FileName = Path.Combine(System.Environment.SystemDirectory, "cmd.exe"),
                        Arguments = ["/d", "/c", command],
                        WorkingDirectory = directory ?? cwd,
                    },
                });

            (await RunAsync("echo edited>project.txt")).ExitCode.Should().Be(0);
            (await session.Workspace!.Files.ReadTextAsync(path, new WorkspaceTextReadOptions()))!
                .Content.Trim().Should().Be("edited");
            var second = await RunAsync("type project.txt");
            second.ExitCode.Should().Be(0);
            System.Text.Encoding.UTF8.GetString(second.Output.Stdout.CapturedBytes.Span).Trim().Should().Be("edited");
            File.ReadAllText(original).Trim().Should().Be("edited");
            var readOnly = await RunAsync("type reference.txt", reference.FullName);
            readOnly.ExitCode.Should().Be(0);
            System.Text.Encoding.UTF8.GetString(readOnly.Output.Stdout.CapturedBytes.Span).Should().Contain("reference");
            await RunAsync("echo overwritten>reference.txt", reference.FullName);
            await RunAsync("del /q reference.txt", reference.FullName);
            File.ReadAllText(referenceFile).Should().Be("reference");
            await unit.DisposeAsync();
            ReadAceIdentities().Should().Equal(originalAces);
            cwd.Should().Be(project.FullName);
            Directory.Exists(cwd).Should().BeTrue();
        }
        finally
        {
            project.Delete(recursive: true);
            reference.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task Windows_admits_a_supported_policy_without_workspace_bindings()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        await using var unit = await new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(ObservationOnlyOptions());
        unit.Sandbox.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task Composed_session_shares_one_workspace_between_files_and_processes()
    {
        Skip.If(OperatingSystem.IsWindows(), "Host Process workspace projection currently requires a POSIX execution path.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");

        string root = Path.Combine(
            Path.GetTempPath(),
            "hpd-agent-host-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var factory =
                new ProvisionedSandboxFactory(
                    new EnvironmentSandboxBackendDefinition
                    {
                        Module = new HostProcessProviderModule(),
                        EnforcementLocation =
                            SandboxEnforcementLocation.Host,
                        HostSpecFactory = _ =>
                            new RuntimeHostSpec
                            {
                                PreferredProvider =
                                    HostProcessProviderDescriptor.ProviderId,
                                Platform =
                                    HostProcessProviderDescriptor.CurrentPlatform(),
                            },
                    });
            var rootId = new WorkspaceRootId("workspace");
            var commandPolicy = new ProcessIsolationPolicy
            {
                Mode = ProcessIsolationMode.Disabled,
                Network = new NetworkEgressPolicy
                {
                    Mode = NetworkEgressMode.Unrestricted,
                    RequireProxyMediation = false,
                },
                Interactive =
                    ProcessInteractivePolicy.Default with
                    {
                        AllowStdin = false,
                    },
                Environment = new EnvironmentAccessPolicy
                {
                    StripUnlistedVariables = false,
                },
                Violations = ProcessViolationPolicy.Default with
                {
                    Action = ProcessViolationAction.ObserveOnly,
                },
            };
            await using ProvisionedSandbox session =
                await factory.CreateSessionAsync(
                    new SandboxSessionRequest
                    {
                        Isolation = commandPolicy,
                        Workspaces =
                        [
                            new SandboxWorkspaceRequest
                            {
                                Source = new ContentSelector
                                {
                                    Kind = ContentSelectorKind.HostPath,
                                    HostPath = new HostPathSelection(
                                        new HostPath(root),
                                        HostPathKind.Directory),
                                },
                                Root = new WorkspaceRootBinding
                                {
                                    Id = rootId,
                                    DisplayName = "Workspace",
                                    Access = AccessMode.ReadWrite,
                                    DefaultExecutionPath =
                                        new WorkspacePath(
                                            rootId,
                                            string.Empty),
                                    Content =
                                        new WorkspaceContentIdentity(
                                            "workspace-content"),
                                    PathSemantics =
                                        new WorkspacePathSemantics(
                                            OperatingSystem.IsLinux(),
                                            SymlinkEvaluationPolicy.DenySymlinks),
                                },
                                ExecutionPath =
                                    new WorkspaceExecutionPath(root),
                                SecurityPolicy =
                                    ContentProjectionSecurityPolicy.Default with
                                    {
                                        AllowHostPathSource = true,
                                        AllowDirectSourceMutation = true,
                                    },
                            },
                        ],
                    });
            var logicalPath = new WorkspacePath(
                rootId,
                "shared.txt");

            WorkspaceMutationResult write =
                await session.Workspace!.Files.WriteTextAsync(
                    logicalPath,
                    "shared-content\n",
                    WorkspaceWriteCondition.RequireCreate);

            write.Outcome.Should().Be(
                WorkspaceMutationOutcome.Succeeded);
            session.Workspace!.Roots.Should().ContainSingle();
            session.Workspace!.Paths.ToExecutionPath(logicalPath)
                .Value.Should().Be(
                    Path.Combine(root, "shared.txt"));

            ProcessInvocationResult process =
                await session.Processes.RunAsync(new ProcessInvocationSpec
                    {
                        Target =
                            session.Target,
                        Command = new ProcessCommandSpec
                        {
                            FileName = "/bin/sh",
                            Arguments =
                            [
                                "-c",
                                "cat shared.txt",
                            ],
                            WorkingDirectory = root,
                        },
                        Isolation = commandPolicy,
                    });
            process.ExitCode.Should().Be(0);
            System.Text.Encoding.UTF8.GetString(
                    process.Output.Stdout.CapturedBytes.Span)
                .Should().Be("shared-content\n");
            (await session.Workspace!.Files.ReadTextAsync(
                logicalPath,
                new WorkspaceTextReadOptions()))!
                .Content.Should().Be("shared-content\n");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_sandbox_names_the_provider_that_runs_its_processes()
    {
        Skip.If(OperatingSystem.IsWindows(), "Host Process sandboxing is unavailable on Windows.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");

        await using var unit = await new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(ObservationOnlyOptions());

        var sandbox = unit.Sandbox;
        sandbox.ProviderId.Should().Be(HostProcessProviderDescriptor.ProviderId);
        sandbox.Processes.ProviderId.Should().Be(HostProcessProviderDescriptor.ProviderId);
        sandbox.Target.Route.ProviderId.Should().Be(HostProcessProviderDescriptor.ProviderId);
        sandbox.Target.Route.Segments.Should().ContainSingle(segment => segment.Kind == TargetRouteSegmentKind.ExecutionUnit);
    }

    [SkippableFact]
    public async Task Closing_releases_the_unit_and_the_host()
    {
        Skip.If(OperatingSystem.IsWindows(), "Host Process sandboxing is unavailable on Windows.");
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");

        var unit = await new ProvisionedPlace(() => new HostProcessProviderModule()).OpenAsync(ObservationOnlyOptions());
        InMemoryEnvironmentRuntime runtime =
            (InMemoryEnvironmentRuntime)unit.Sandbox.Runtime;

        await unit.DisposeAsync();

        (await runtime.ListExecutionUnitsAsync()).Should().BeEmpty();
    }

    private static SandboxSessionRequest ObservationOnlyOptions() =>
        new()
        {
            Isolation = ProcessIsolationPolicy.Default with
            {
                Violations = ProcessViolationPolicy.Default with
                {
                    Action = ProcessViolationAction.ObserveOnly,
                },
            },
        };
}
