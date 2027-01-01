namespace HPD.Environment.Virtualization.Apple.Tests.TestDoubles;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Environment.Contracts;
using HPD.Environment.Virtualization.Apple;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.GuestAgent;

/// <summary>
/// A container in the place of a guest: the real guest agent and the real sandbox programs run in it. What the Mac helper would do is done
/// here, with its frame limits and one request at a time. Only the shared folders differ: a bind mount stands for a virtiofs one.
/// </summary>
internal sealed class ContainerGuest(string image) : IAppleVirtualizationHelperClient, IDisposable
{
    private const string Agent =
        """
        import importlib.util, sys
        spec = importlib.util.spec_from_file_location("hpd_guest_agent", "/hpd/hpd_guest_agent.py")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        tags = {}
        find = module.GuestAgent.projection_mount_at
        def command(self, tag, path, read_only):
            tags[path] = tag
            return ["mount", "--bind", "-o", ("ro" if read_only else "rw") + ",nosuid,nodev", "/hpd-shares/" + tag, path]
        def mount_at(self, path):
            found = find(self, path)
            return found and dict(found, type="virtiofs", source=tags.get(path))
        module.GuestAgent.projection_mount_command = command
        module.GuestAgent.projection_mount_at = mount_at
        sys.argv = ["hpd_guest_agent.py", "--stdio"]
        module.main()
        """;

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly string _name = "hpd-guest-test-" + Guid.NewGuid().ToString("N");
    private IReadOnlyList<AppleVirtualizationVmConfigurationSharedDirectory> _shares = [];
    private Process? _agent;

    /// <summary>How many processes the guest was asked to start.</summary>
    public int Started { get; private set; }

    public async ValueTask<AppleVirtualizationHelperEnvelope> SendAsync(
        AppleVirtualizationHelperEnvelope request, CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            string line = JsonSerializer.Serialize(request, AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperEnvelope);
            if (Encoding.UTF8.GetByteCount(line) >= 128 * 1024)
                throw new InvalidOperationException("The Mac helper reads no line this long.");
            var answer = await AnswerAsync(request, JsonNode.Parse(line)!.AsObject());
            if (Encoding.UTF8.GetByteCount(answer) >= 64 * 1024)
                throw new InvalidOperationException("The Mac helper writes no line this long.");
            return JsonSerializer.Deserialize(answer, AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperEnvelope)!;
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose()
    {
        if (_agent is null)
            return;
        using (var remove = Process.Start(new ProcessStartInfo("docker", ["rm", "-f", _name]) { RedirectStandardOutput = true, RedirectStandardError = true })!)
            remove.WaitForExit();
        _agent.WaitForExit();
        _agent.Dispose();
        _agent = null;
    }

    private async Task<string> AnswerAsync(AppleVirtualizationHelperEnvelope request, JsonObject raw)
    {
        switch (request.Operation)
        {
            case AppleVirtualizationHelperOperation.HostEnsure:
                return Write(Host(RuntimeHostPhase.Preparing));
            case AppleVirtualizationHelperOperation.HostStart:
                _shares = request.HostLifecycleRequest!.VmConfigurationValidationRequest!.SharedDirectories;
                Start();
                return Write(Host(RuntimeHostPhase.Running));
            case AppleVirtualizationHelperOperation.HostStatus:
                return Write(Host(_agent is null ? RuntimeHostPhase.Stopped : RuntimeHostPhase.Running));
            case AppleVirtualizationHelperOperation.HostRequestStop or AppleVirtualizationHelperOperation.HostStop:
                Dispose();
                return Write(Host(RuntimeHostPhase.Stopped));
            case AppleVirtualizationHelperOperation.HostDelete:
                Dispose();
                return Write(Host(RuntimeHostPhase.Deleted));
            case AppleVirtualizationHelperOperation.GuestAgentReadinessProbe:
                return Write(await ProbeAsync(request));
            case AppleVirtualizationHelperOperation.UnitEnsure or AppleVirtualizationHelperOperation.UnitStatus or
                AppleVirtualizationHelperOperation.UnitStop or AppleVirtualizationHelperOperation.UnitDelete:
                return Write(Reply(AppleVirtualizationHelperProtocol.UnitResponseSchema) with
                {
                    UnitStatusResponse = new AppleVirtualizationUnitStatusResponse
                    {
                        UnitId = request.ResourceId!,
                        UnitPhase = request.Operation switch
                        {
                            AppleVirtualizationHelperOperation.UnitStop => ExecutionUnitPhase.Stopped,
                            AppleVirtualizationHelperOperation.UnitDelete => ExecutionUnitPhase.Deleted,
                            _ => ExecutionUnitPhase.Ready,
                        },
                        WorkingDirectory = "/hpd/units/" + request.ResourceId,
                    },
                });
            case AppleVirtualizationHelperOperation.ProjectionMount or AppleVirtualizationHelperOperation.ProjectionStatus or
                AppleVirtualizationHelperOperation.ProjectionUnmount:
                return await ProjectionAsync(request, raw);
            case AppleVirtualizationHelperOperation.ProcessStart or AppleVirtualizationHelperOperation.ProcessStatus or
                AppleVirtualizationHelperOperation.ProcessWait or AppleVirtualizationHelperOperation.ProcessReadOutput or
                AppleVirtualizationHelperOperation.ProcessStdin or AppleVirtualizationHelperOperation.ProcessCloseStdin or
                AppleVirtualizationHelperOperation.ProcessSignal or AppleVirtualizationHelperOperation.ProcessStop:
                return await ProcessAsync(request, raw);
            default:
                throw new NotSupportedException($"This guest does not do {request.Operation}.");
        }

        AppleVirtualizationHelperEnvelope Reply(SchemaId schema) =>
            request.ToResponse(request.SequenceNumber) with { PayloadSchema = schema, ProviderGeneration = request.ProviderGeneration };

        AppleVirtualizationHelperEnvelope Host(RuntimeHostPhase phase) => Reply(AppleVirtualizationHelperProtocol.HostResponseSchema) with
        {
            HostStatusResponse = new AppleVirtualizationHostStatusResponse
            {
                HostId = request.ResourceId!,
                HostPhase = phase,
                Phase = phase is RuntimeHostPhase.Stopped or RuntimeHostPhase.Deleted ? ResourcePhase.Ready : ResourcePhase.Reconciling,
            },
        };
    }

    private static string Write(AppleVirtualizationHelperEnvelope envelope) =>
        JsonSerializer.Serialize(envelope, AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperEnvelope);

    private void Start()
    {
        if (_agent is not null)
            return;
        string agent = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../src/HPD-Environment.Virtualization/HPD-Environment.Virtualization.Apple/hpd-guest-agent/src/hpd_guest_agent.py"));
        List<string> arguments =
        [
            "run", "--rm", "-i",
            // A disk, as a virtual machine has one.
            "--volume", "/var/tmp",
            "--name", _name, "--privileged", "--user", "0", "--env", "HPD_GUEST_AGENT_STATE_DIR=/run/hpd-guest-agent",
            "--mount", $"type=bind,source={agent},target=/hpd/hpd_guest_agent.py,readonly",
        ];
        foreach (var share in _shares)
            arguments.AddRange(["--mount", $"type=bind,source={share.HostPath},target=/hpd-shares/{share.Tag}" + (share.ReadOnly ? ",readonly" : "")]);
        arguments.AddRange(["--entrypoint", "python3", image, "-c", Agent]);
        _agent = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
    }

    private async Task<JsonObject> AskAsync(JsonObject payload)
    {
        var agent = _agent ?? throw new InvalidOperationException("The guest does not run.");
        await agent.StandardInput.WriteLineAsync(payload.ToJsonString());
        await agent.StandardInput.FlushAsync();
        string line = await agent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
            ?? throw new InvalidOperationException("The guest agent has ended.");
        if (Encoding.UTF8.GetByteCount(line) >= 64 * 1024)
            throw new InvalidOperationException("The Mac helper reads no answer this long.");
        return JsonNode.Parse(line)!.AsObject();
    }

    private static JsonObject Payload(int operation, ulong provider, ulong hostStart, string host) => new()
    {
        ["ProtocolVersion"] = "1.0",
        ["MessageType"] = 0,
        ["Operation"] = operation,
        ["RequestId"] = "guest-" + Guid.NewGuid().ToString("N"),
        ["SequenceNumber"] = 1,
        ["HostId"] = host,
        ["ProviderGeneration"] = provider,
        ["HostStartGeneration"] = hostStart,
    };

    private async Task<AppleVirtualizationHelperEnvelope> ProbeAsync(AppleVirtualizationHelperEnvelope request)
    {
        var hello = (await AskAsync(Payload(0, 0, 0, request.ResourceId!)))["Hello"]!;
        return request.ToResponse(request.SequenceNumber) with
        {
            PayloadSchema = AppleVirtualizationHelperProtocol.GuestAgentReadinessResponseSchema,
            GuestAgentReadinessProbeResponse = new AppleVirtualizationGuestAgentReadinessProbeResponse
            {
                HostId = request.ResourceId!,
                State = VirtualizationGuestAgentReadinessState.Ready,
                TransportState = VirtualizationGuestAgentTransportState.Connected,
                VmRunning = true,
                TransportConnected = true,
                VerifiedReady = true,
                ProtocolVersion = "1.0",
                AgentVersion = (string?)hello["AgentVersion"],
                GuestBootId = (string?)hello["GuestBootId"],
                GuestBootGeneration = (ulong)hello["GuestBootGeneration"]!,
                GuestAgentGeneration = (ulong)hello["GuestAgentGeneration"]!,
            },
        };
    }

    private async Task<string> ProjectionAsync(AppleVirtualizationHelperEnvelope request, JsonObject raw)
    {
        string name = request.Operation + "Request";
        var asked = raw[name]!.AsObject();
        ulong Of(string field) => (ulong?)asked["Generation"]?[field] ?? 0;
        var payload = Payload(
            request.Operation switch
            {
                AppleVirtualizationHelperOperation.ProjectionMount => 4,
                AppleVirtualizationHelperOperation.ProjectionStatus => 5,
                _ => 6,
            }, Of("ProviderGeneration"), Of("HostStartGeneration"), (string?)asked["HostId"] ?? "");
        payload[name] = new JsonObject
        {
            ["ProjectionId"] = asked["ProjectionId"]!.DeepClone(),
            ["Tag"] = asked["Tag"]?.DeepClone(),
            ["GuestPath"] = asked["GuestPath"]?.DeepClone(),
            ["ExpectedGuestPath"] = asked["ExpectedGuestPath"]?.DeepClone(),
            ["AccessMode"] = asked["AccessMode"]?.DeepClone(),
        };
        var answer = await AskAsync(payload);
        var status = answer["ProjectionStatusResponse"];
        var error = answer["Error"];
        var reply = JsonNode.Parse(Write(request.ToResponse(request.SequenceNumber) with
        {
            PayloadSchema = AppleVirtualizationHelperProtocol.ProjectionResponseSchema,
        }))!;
        reply["ProjectionStatusResponse"] = new JsonObject
        {
            ["ProjectionId"] = asked["ProjectionId"]!.DeepClone(),
            ["ProjectionPhase"] = status?["ProjectionPhase"]?.DeepClone() ?? (error is null ? 8 : 9),
            ["EffectiveRealization"] = status?["EffectiveRealization"]?.DeepClone() ?? 1,
            ["EffectiveWriteEffect"] = status?["EffectiveWriteEffect"]?.DeepClone() ?? 0,
            ["EffectiveCoherence"] = status?["EffectiveCoherence"]?.DeepClone() ?? 0,
            ["GuestAgentReady"] = true,
            ["HostShareConfigured"] = true,
            ["FrameworkShareAccepted"] = true,
            ["VerifiedByGuestAgent"] = status?["GuestMountVerified"]?.DeepClone() ?? false,
            ["Conditions"] = new JsonArray(),
            ["Diagnostics"] = error is null ? [] : new JsonArray(new JsonObject
            {
                ["Code"] = new JsonObject { ["Value"] = error["Code"]!.DeepClone() },
                ["Severity"] = 3,
                ["Message"] = error["Message"]!.DeepClone(),
            }),
            ["GuestProjectionStatus"] = status?.DeepClone(),
        };
        return reply.ToJsonString();
    }

    private async Task<string> ProcessAsync(AppleVirtualizationHelperEnvelope request, JsonObject raw)
    {
        var host = request.ProcessHost ?? throw new InvalidOperationException("The Mac helper refuses a process request without its host.");
        var payload = Payload((int)request.Operation, request.ProviderGeneration, host.HostStartGeneration, host.HostId);
        payload["GuestBootId"] = host.GuestBootId;
        payload["GuestBootGeneration"] = host.GuestBootGeneration;
        payload["GuestAgentGeneration"] = host.GuestAgentGeneration;
        switch (request.Operation)
        {
            case AppleVirtualizationHelperOperation.ProcessStart:
                Started++;
                var start = raw["ProcessStartRequest"]!;
                payload["ProcessStartRequest"] = new JsonObject
                {
                    ["ProcessId"] = start["ProcessId"]!.DeepClone(),
                    ["UnitId"] = start["UnitId"]!.DeepClone(),
                    ["Command"] = start["Command"]!.DeepClone(),
                    ["Io"] = start["Io"]?.DeepClone(),
                    ["Policy"] = start["Policy"]?.DeepClone(),
                    ["Isolation"] = start["Isolation"]?.DeepClone(),
                    ["HoldOutput"] = start["HoldOutput"]?.DeepClone() ?? false,
                };
                break;
            case AppleVirtualizationHelperOperation.ProcessStatus:
                payload["Operation"] = 23;
                payload["ProcessStatusRequest"] = new JsonObject { ["ProcessId"] = request.ProcessLifecycleRequest!.ProcessId, ["IncludeResult"] = true };
                break;
            case AppleVirtualizationHelperOperation.ProcessWait or AppleVirtualizationHelperOperation.ProcessReadOutput:
                var lifecycle = new JsonObject { ["ProcessId"] = request.ProcessLifecycleRequest!.ProcessId };
                if (request.ProcessLifecycleRequest.Timeout is { } timeout)
                    lifecycle["TimeoutMilliseconds"] = (long)timeout.TotalMilliseconds;
                if (request.ProcessLifecycleRequest.AfterOutputSequence is { } after)
                    lifecycle["AfterOutputSequence"] = after;
                payload["ProcessLifecycleRequest"] = lifecycle;
                break;
            case AppleVirtualizationHelperOperation.ProcessStdin or AppleVirtualizationHelperOperation.ProcessCloseStdin:
                payload["Operation"] = 24;
                payload["ProcessStdinRequest"] = new JsonObject
                {
                    ["ProcessId"] = request.ProcessStdinRequest!.ProcessId,
                    ["Bytes"] = Convert.ToBase64String(request.ProcessStdinRequest.Bytes.Span),
                    ["Sequence"] = request.ProcessStdinRequest.Sequence,
                    ["CloseAfterWrite"] =
                        request.ProcessStdinRequest.CloseAfterWrite || request.Operation == AppleVirtualizationHelperOperation.ProcessCloseStdin,
                };
                break;
            case AppleVirtualizationHelperOperation.ProcessSignal:
                payload["ProcessSignalRequest"] = raw["ProcessSignalRequest"]!.DeepClone();
                break;
            default:
                var stop = request.ProcessStopRequest!;
                payload["ProcessStopRequest"] = new JsonObject
                {
                    ["ProcessId"] = stop.ProcessId,
                    ["Kind"] = (int)stop.Kind,
                    ["Reason"] = stop.Reason ?? "",
                    ["GraceMilliseconds"] = (long?)stop.GracePeriod?.TotalMilliseconds,
                };
                break;
        }

        payload["Operation"] ??= (int)request.Operation;
        var answer = await AskAsync(payload);
        if ((string?)answer["GuestBootId"] != host.GuestBootId || (string?)answer["HostId"] != host.HostId)
            throw new InvalidOperationException("The answer is from another start of the guest.");
        var error = answer["Error"];
        var reply = JsonNode.Parse(Write(request.ToResponse(request.SequenceNumber) with
        {
            PayloadSchema = AppleVirtualizationHelperProtocol.ProcessResponseSchema,
            ProcessStdinRequest = null,
            ResponseStatus = error is null ? AppleVirtualizationHelperResponseStatus.Ok : AppleVirtualizationHelperResponseStatus.Error,
        }))!;
        var status = answer["ProcessStatusResponse"];
        reply["Error"] = error?.DeepClone();
        reply["ProcessStatusResponse"] = new JsonObject
        {
            ["ProcessId"] = status?["ProcessId"]?.DeepClone() ?? raw["ResourceId"]!.DeepClone(),
            ["ProcessPhase"] = status?["ProcessPhase"]?.DeepClone() ?? 7,
            ["IoState"] = status?["IoState"]?.DeepClone() ?? 0,
            ["ProviderProcessId"] = status?["ProviderProcessId"]?.DeepClone(),
            ["SystemProcessId"] = status?["SystemProcessId"]?.DeepClone(),
            ["Result"] = status?["Result"]?.DeepClone(),
        };
        reply["ProcessOutputEvent"] = answer["ProcessOutputEvent"]?.DeepClone();
        return reply.ToJsonString();
    }
}
