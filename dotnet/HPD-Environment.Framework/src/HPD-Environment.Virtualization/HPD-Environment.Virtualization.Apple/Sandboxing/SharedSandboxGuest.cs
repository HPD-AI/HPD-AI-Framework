namespace HPD.Environment.Virtualization.Apple.Sandboxing;

using System.Globalization;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Container;
using HPD.Environment.Sandboxing.Programs;
using HPD.Environment.Virtualization.Apple.GuestAgent;
using HPD.Environment.Virtualization.Apple.Processes;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.Apple.State;

/// <summary>What the guest of an environment's sandboxes holds.</summary>
internal sealed record SharedSandboxGuestDefinition
{
    /// <summary>Every folder of the environment. What a sandbox may do with each is up to its rules.</summary>
    public IReadOnlyList<SharedSandboxGuestFolder> Folders { get; init; } = [];

    /// <summary>The environment's programs, each a folder. A sandbox that does not have one cannot see it.</summary>
    public IReadOnlyList<SharedSandboxGuestFolder> ProgramFolders { get; init; } = [];

    /// <summary>The folder on this Mac with the programs that run sandboxes.</summary>
    public required string Programs { get; init; }

    /// <summary>All that the guest mounts.</summary>
    public IEnumerable<SharedSandboxGuestFolder> Mounts => [new("hpd-sandbox", Programs, SandboxPrograms.Inside, ReadOnly: true), .. Folders, .. ProgramFolders];
}

/// <param name="Tag">What the virtual machine calls it.</param>
/// <param name="Source">The folder on this Mac.</param>
/// <param name="Path">Where it is in the guest.</param>
internal sealed record SharedSandboxGuestFolder(string Tag, string Source, string Path, bool ReadOnly);

/// <summary>
/// The guest in which all sandboxes of an environment run. Before its first sandbox it mounts every folder, because one that is mounted later
/// would appear in the sandboxes that already run, and starts <c>hpd-sandbox-helper</c>, which starts every sandbox.
/// </summary>
internal sealed class SharedSandboxGuest(
    AppleVirtualizationProviderStateLedger ledger, IAppleVirtualizationHelperClient helper, SharedSandboxGuestDefinition definition)
{
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);
    private static readonly ResourceScope Scope = new("sandbox-guest");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (AppleVirtualizationProcessHostRoute Guest, string Socket)? _ready;
    private long _sequence;

    public SharedSandboxGuestDefinition Definition => definition;

    /// <summary>
    /// Opens a sandbox, and starts nothing in it once: where the guest cannot hold it, that must show now and not at the agent's first command.
    /// </summary>
    public async Task OpenAsync(
        AppleVirtualizationProcessHostRoute guest, string sandbox, SandboxIsolationPlan rules, CancellationToken cancellationToken)
    {
        try
        {
            await RequestAsync(guest, new RunInSandbox { Sandbox = sandbox, Process = "check", Rules = rules }, Quick, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { await CloseAsync(guest, sandbox, CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException)
            {
                // What the caller has to know is why it did not open.
            }

            throw;
        }
    }

    /// <summary>Ends all processes of a sandbox. A guest that has ended or started again since has none of them.</summary>
    public async Task CloseAsync(AppleVirtualizationProcessHostRoute guest, string sandbox, CancellationToken cancellationToken)
    {
        if (_ready is { } ready && ready.Guest == guest)
            await RequestAsync(guest, new CloseSandbox { Sandbox = sandbox }, Quick, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Has the sandbox helper do something other than start a command. Throws with its reason when it does not.</summary>
    public async Task RequestAsync(
        AppleVirtualizationProcessHostRoute guest, ContainerSandboxRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string socket = await EnsureAsync(guest, cancellationToken).ConfigureAwait(false);
        string process = await StartAsync(guest, SandboxPrograms.Run, [socket], cancellationToken).ConfigureAwait(false);
        Check(await GuestProcessRequests.SendInputAsync(
            request.ToBytes(), close: true, (bytes, close, token) => SendAsync(guest, AppleVirtualizationHelperOperation.ProcessStdin, process, envelope => envelope with
            {
                ProcessStdinRequest = new AppleVirtualizationProcessStdinRequest { ProcessId = process, Bytes = bytes, CloseAfterWrite = close },
            }, token), cancellationToken).ConfigureAwait(false));

        long started = System.Environment.TickCount64;
        for (var pause = new GuestProcessRequests.Pause(); ; await pause.WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            var status = await StatusAsync(guest, process, cancellationToken).ConfigureAwait(false);
            if (status.Result is { } result)
            {
                if (result.ExitCode is 0)
                    return;
                string reason = Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span).Trim();
                throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported,
                    $"The guest cannot hold a sandbox with these rules: {(reason.Length > 0 ? reason : $"hpd-sandbox-run ended with {result.ExitCode}")}");
            }

            if (System.Environment.TickCount64 - started < timeout.TotalMilliseconds)
                continue;
            await SendAsync(guest, AppleVirtualizationHelperOperation.ProcessStop, process, envelope => envelope with
            {
                ProcessStopRequest = new AppleVirtualizationProcessStopRequest(process, StopKind.Kill),
            }, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException($"The sandbox helper in the guest did not answer within {timeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>The socket of the helper in this guest. Prepares the guest the first time, and again when it has started again.</summary>
    public async Task<string> EnsureAsync(AppleVirtualizationProcessHostRoute guest, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ready is { } ready && ready.Guest == guest)
                return ready.Socket;
            foreach (var folder in definition.Mounts)
                await MountAsync(guest, folder, cancellationToken).ConfigureAwait(false);
            // An earlier helper can have left its socket behind.
            string socket = $"{SandboxPrograms.Socket}-{Guid.NewGuid():N}";
            string process = await StartAsync(guest, SandboxPrograms.Helper, ["serve", socket], cancellationToken).ConfigureAwait(false);
            if ((await StatusAsync(guest, process, cancellationToken).ConfigureAwait(false)).Result is { } ended)
                throw new InvalidOperationException(
                    $"The sandbox helper does not run in the guest: {Encoding.UTF8.GetString(ended.Output.Stderr.CapturedBytes.Span).Trim()}");
            _ready = (guest, socket);
            return socket;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MountAsync(AppleVirtualizationProcessHostRoute guest, SharedSandboxGuestFolder folder, CancellationToken cancellationToken)
    {
        string id = "share-" + folder.Tag;
        var answer = Check(await helper.SendAsync(Envelope(AppleVirtualizationHelperOperation.ProjectionMount, id, AppleVirtualizationHelperProtocol.ProjectionRequestSchema) with
        {
            ResourceKind = new ResourceKind("content-projection"),
            ProjectionMountRequest = new AppleVirtualizationProjectionMountRequest
            {
                ProjectionId = id,
                HostId = guest.HostId,
                HostPath = folder.Source,
                Tag = folder.Tag,
                GuestPath = folder.Path,
                AccessMode = folder.ReadOnly ? AccessMode.ReadOnly : AccessMode.ReadWrite,
                RequestedWriteEffect = folder.ReadOnly ? ProjectionWriteEffect.NoWrites : ProjectionWriteEffect.DirectSourceMutation,
                Generation = Generation(guest, ledger.ProviderGeneration),
            },
        }, cancellationToken).ConfigureAwait(false));
        if (answer.ProjectionStatusResponse is not { ReadyForHpdUse: true } status)
            throw new InvalidOperationException(
                $"'{folder.Source}' is not in the guest at '{folder.Path}': " +
                (answer.ProjectionStatusResponse?.Diagnostics.FirstOrDefault()?.Message ?? "the guest did not mount it."));
    }

    /// <summary>What ties a request about a folder to one start of the guest.</summary>
    public static AppleVirtualizationGuestAgentProjectionGenerationStamp Generation(
        AppleVirtualizationProcessHostRoute guest, ulong providerGeneration, ulong projection = 0) =>
        new(providerGeneration, guest.HostStartGeneration, guest.GuestBootId, guest.GuestBootGeneration, guest.GuestAgentGeneration, projection);

    private async Task<string> StartAsync(
        AppleVirtualizationProcessHostRoute guest, string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        string process = $"sandbox-guest-{Guid.NewGuid():N}";
        Check(await SendAsync(guest, AppleVirtualizationHelperOperation.ProcessStart, process, envelope => envelope with
        {
            ProcessStartRequest = new AppleVirtualizationProcessStartRequest
            {
                ProcessId = process,
                UnitId = Scope.Value,
                Command = new ProcessCommandSpec { FileName = program, Arguments = arguments, WorkingDirectory = "/" },
                Io = ProcessIoSpec.Default with { StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream } },
            },
        }, cancellationToken).ConfigureAwait(false));
        return process;
    }

    private async Task<AppleVirtualizationProcessStatusResponse> StatusAsync(
        AppleVirtualizationProcessHostRoute guest, string process, CancellationToken cancellationToken) =>
        Check(await SendAsync(guest, AppleVirtualizationHelperOperation.ProcessStatus, process, envelope => envelope with
        {
            ProcessLifecycleRequest = new AppleVirtualizationProcessLifecycleRequest { ProcessId = process },
        }, cancellationToken).ConfigureAwait(false)).ProcessStatusResponse
        ?? throw new InvalidOperationException("The guest did not say how a process of its sandboxes is.");

    private ValueTask<AppleVirtualizationHelperEnvelope> SendAsync(
        AppleVirtualizationProcessHostRoute guest, AppleVirtualizationHelperOperation operation, string process,
        Func<AppleVirtualizationHelperEnvelope, AppleVirtualizationHelperEnvelope> with, CancellationToken cancellationToken) =>
        helper.SendAsync(with(Envelope(operation, process, AppleVirtualizationHelperProtocol.ProcessRequestSchema) with
        {
            ResourceKind = new ResourceKind("process-invocation"),
            ProcessHost = guest,
        }), cancellationToken);

    private AppleVirtualizationHelperEnvelope Envelope(AppleVirtualizationHelperOperation operation, string resource, SchemaId schema)
    {
        long sequence = Interlocked.Increment(ref _sequence);
        return AppleVirtualizationHelperEnvelope.Request(
            operation, "apple-vz-sandbox-" + sequence.ToString(CultureInfo.InvariantCulture), sequence, schema) with
        {
            ResourceId = resource,
            ResourceScope = Scope,
            ResourceGeneration = new ResourceGeneration(1),
            ProviderGeneration = ledger.ProviderGeneration,
        };
    }

    private static AppleVirtualizationHelperEnvelope Check(AppleVirtualizationHelperEnvelope answer) =>
        answer.ResponseStatus == AppleVirtualizationHelperResponseStatus.Error
            ? throw new InvalidOperationException($"{answer.Error?.Code}: {answer.Error?.Message ?? "the Apple Virtualization helper gave no reason."}")
            : answer;
}
