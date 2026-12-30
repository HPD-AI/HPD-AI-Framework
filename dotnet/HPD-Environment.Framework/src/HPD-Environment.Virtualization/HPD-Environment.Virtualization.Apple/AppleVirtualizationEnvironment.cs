namespace HPD.Environment.Virtualization.Apple;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Search.Ripgrep;
using HPD.Environment.Sandboxing.Programs;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.Apple.Sandboxing;

/// <summary>
/// A Linux virtual machine on this Mac. Its sandboxes are the operating system's, as on this machine: agents with the same rights share one, and
/// an agent with fewer gets one of its own, in the same guest and over the same folders. The default folder is at <c>/workspace</c> and a named
/// one at <c>/workspaces/{name}</c>.
/// </summary>
public sealed class AppleVirtualizationEnvironment : ProvisionedEnvironment
{
    private readonly Func<AppleVirtualizationProviderOptions> _guest;

    /// <param name="guest">Called for every guest that starts, which is one for each open environment and one to replace a guest that ended. Each needs writable disks of its own.</param>
    /// <param name="folder">The only folder; name several in <see cref="ProvisionedEnvironment.Folders"/> instead.</param>
    public AppleVirtualizationEnvironment(Func<AppleVirtualizationProviderOptions> guest, string? folder = null)
        : base(folder)
    {
        ArgumentNullException.ThrowIfNull(guest);
        _guest = guest;
        RipgrepProgram.AddTo(Programs);
    }

    /// <summary>For tests: starts guests that are not real.</summary>
    internal Func<IAppleVirtualizationHelperClient>? PretendGuest { get; init; }

    /// <summary>For tests whose guest starts nothing: any folder, in place of the sandbox programs.</summary>
    internal string? PretendPrograms { get; init; }

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } =
        [NetworkEgressMode.Blocked, NetworkEgressMode.Filtered, NetworkEgressMode.Unrestricted];

    protected override ProcessIsolationPolicy BaseIsolation { get; } =
        ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };

    protected override string? RejectFolder(string name, FolderDefinition folder) =>
        folder.Copy ? "it is shared with the guest, so it cannot be copied." : null;

    protected override ISandboxProvisioningProvider CreateProvider()
    {
        var options = _guest();
        var architecture = options.GuestImage.Architecture switch
        {
            AppleVirtualizationGuestArchitectureExpectation.Arm64 => Architecture.Arm64,
            AppleVirtualizationGuestArchitectureExpectation.X64 => Architecture.X64,
            _ => RuntimeInformation.ProcessArchitecture,
        };
        return new AppleVirtualizationProviderModule(
            options, PretendGuest?.Invoke(), ledger: null, hostPlatformOverride: PretendGuest is null ? null : new PlatformSpec("macos", "arm64"),
            sandboxes: new SharedSandboxGuestDefinition
            {
                Programs = PretendPrograms ?? SandboxPrograms.Find(architecture),
                Folders = Folders.Select((folder, index) => new SharedSandboxGuestFolder(
                    $"hpd-folder-{index}", folder.Value.Path, ExecutionPath(folder.Key, folder.Value), folder.Value.ReadOnly)).ToArray(),
                // Only folders can be shared with a guest, so a file gets one of its own, without its neighbours.
                ProgramFolders = ProgramsFor(ProgramFiles.Linux(architecture)).Select(static (program, index) => new SharedSandboxGuestFolder(
                    $"hpd-program-{index}", program.Program.IsFolder ? program.Program.Source : ProgramFiles.CopyOf(program.Program.Source, program.Program.Name),
                    program.Folder, ReadOnly: true)).ToArray(),
            });
    }

    protected override string ExecutionPath(string name, FolderDefinition folder) =>
        name == EnvironmentPartNames.Default ? "/workspace" : $"/workspaces/{name}";
}
