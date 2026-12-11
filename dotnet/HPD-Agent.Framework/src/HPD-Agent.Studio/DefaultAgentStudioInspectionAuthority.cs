using System.Buffers;
using System.Security.Claims;
using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.ModelsDev;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Studio;

/// <summary>Reads current Agent hosting authority without introducing a second Agent, session, or thread store.</summary>
public sealed class DefaultAgentStudioInspectionAuthority(IServiceProvider services) : IAgentStudioInspectionAuthority
{
    private const int MaximumBytes = 8_388_608;

    public async ValueTask<StudioFrameworkSurfaceResponse?> ObserveAsync(
        string operationId, string relativePath, string query, string applicationId,
        ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string[] segments = relativePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        return operationId switch
        {
            "session.list" when segments is ["sessions"] => await SessionsAsync(applicationId, cancellationToken).ConfigureAwait(false),
            "session.get" when segments is ["sessions", var sessionId] => await SessionAsync(applicationId, sessionId, cancellationToken).ConfigureAwait(false),
            "thread.list" when segments is ["sessions", var sessionId, "threads"] =>
                await ThreadsAsync(applicationId, sessionId, cancellationToken).ConfigureAwait(false),
            "thread.get" when segments is ["sessions", var sessionId, "threads", var threadId] =>
                await ThreadAsync(applicationId, sessionId, threadId, cancellationToken).ConfigureAwait(false),
            "execution.list" when segments is ["sessions", var sessionId, "threads", var threadId, "executions"] =>
                await ExecutionsAsync(applicationId, sessionId, threadId, cancellationToken).ConfigureAwait(false),
            "execution.get" when segments is ["sessions", var sessionId, "threads", var threadId, "executions", var executionId] =>
                await ExecutionAsync(applicationId, sessionId, threadId, executionId, cancellationToken).ConfigureAwait(false),
            "observability.summary" when segments is ["observability", "summary"] =>
                await ObservabilityAsync(applicationId, cancellationToken).ConfigureAwait(false),
            "metrics.query" when segments is ["observability", "metrics"] =>
                await MetricsAsync(ParseMetricsFilter(query), cancellationToken).ConfigureAwait(false),
            "events.list" when segments is ["events"] =>
                await EventsAsync(ParseEventFilter(query), cancellationToken).ConfigureAwait(false),
            "event.get" when segments is ["events", var eventId] =>
                await EventPayloadAsync(eventId, principal, cancellationToken).ConfigureAwait(false),
            "trace.list" when segments is ["traces"] =>
                await TracesAsync(applicationId, null, ParseTraceFilter(query), cancellationToken).ConfigureAwait(false),
            "trace.get" when segments is ["traces", var traceId] =>
                await TracesAsync(applicationId, traceId, null, cancellationToken).ConfigureAwait(false),
            "provider.credentials.list" when segments is ["provider-credentials"] =>
                await ProviderCredentialsAsync(cancellationToken).ConfigureAwait(false),
            "provider.models.list" when segments is ["providers", var providerKey, "models"] =>
                await ProviderModelsAsync(providerKey, cancellationToken).ConfigureAwait(false),
            _ => null,
        };
    }

    public async ValueTask<bool> ExistsAsync(StudioResourceIdentity resource, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return resource switch
            {
                StudioAgentResource agent => await AgentExistsAsync(agent.AgentId, cancellationToken).ConfigureAwait(false),
                StudioAgentSessionResource session => await SessionExistsAsync(session.SessionId, cancellationToken).ConfigureAwait(false),
                StudioAgentThreadResource thread => await ThreadExistsAsync(thread.SessionId, thread.ThreadId, cancellationToken).ConfigureAwait(false),
                StudioAgentExecutionResource execution => await ExecutionExistsAsync(execution, cancellationToken).ConfigureAwait(false),
                StudioToolHarnessResource harness => HarnessExists(harness.HarnessId),
                StudioAIFunctionResource function => FunctionExists(function),
                StudioAgentTraceResource trace => await TraceExistsAsync(trace.TraceId, cancellationToken).ConfigureAwait(false),
                _ => false,
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> SessionsAsync(
        string applicationId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentSessionService>() is not { } sessions) return null;
        IReadOnlyList<SessionDto> values = await sessions.SearchSessionsAsync(null, cancellationToken).ConfigureAwait(false);
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteStartArray("items");
            foreach (SessionDto value in values.OrderByDescending(static item => item.LastActivity).ThenBy(static item => item.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", value.Id);
                WriteTimestamp(writer, "createdAt", value.CreatedAt);
                writer.WriteString("lastActivity", value.LastActivity);
                writer.WriteString("resourceToken", StudioResourceRouteToken.Encode(new StudioAgentSessionResource(applicationId, value.Id)));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    /// <summary>
    /// Where each provider's secrets come from (saved in Studio, environment, configuration, other, or missing), how
    /// each provider signs accounts in, and the accounts signed in; each provider's backends and how they
    /// authenticate; further keys saved beside a declared one; connection names; and the runtime default per backend.
    /// Never a key or token. Provider names and models come from the agent API's composition read.
    /// </summary>
    private async ValueTask<StudioFrameworkSurfaceResponse?> ProviderCredentialsAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<HPDAgentHost>() is not { IsStarted: true } host ||
            services.GetService<IAgentCompositionService>() is not { } composition) return null;
        IReadOnlyList<ProviderDescriptor> descriptors = host.Runtime.Composition.Providers;
        IReadOnlyList<string> saved = services.GetService<ISecretStore>() is { } secretStore
            ? await secretStore.ListAsync(cancellationToken).ConfigureAwait(false)
            : [];
        var providers = new List<(string Key, List<(string Name, string Source)> Secrets)>();
        foreach (ProviderDescriptorDto provider in composition.ListProviders().OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            var secrets = new List<(string, string)>();
            foreach (string name in provider.SecretNames.Order(StringComparer.Ordinal))
                secrets.Add((name, await composition.GetSecretSourceAsync(name, cancellationToken).ConfigureAwait(false) ?? "missing"));
            // Further keys saved under a declared name (openai:ApiKey_team_billing).
            foreach (string name in saved.Order(StringComparer.Ordinal))
                if (AgentStudioProviderConnections.KeyOwner([(provider.Key, provider.SecretNames)], name) is { } owner &&
                    !StringComparer.OrdinalIgnoreCase.Equals(owner.DeclaredName, name))
                    secrets.Add((owner.SecretName, await composition.GetSecretSourceAsync(name, cancellationToken).ConfigureAwait(false) ?? "missing"));
            providers.Add((provider.Key, secrets));
        }
        ProviderConnectionCatalogSnapshot? catalog = services.GetService<IProviderConnectionCatalog>() is { } connections
            ? await connections.ReadAsync(cancellationToken).ConfigureAwait(false)
            : null;
        bool canSave = services.GetService<ISecretStore>() is not null;
        IProviderAccountManagementService? signIn = services.GetService<IProviderAccountManagementService>();
        IReadOnlyList<ProviderSignInMethodDto> methods = signIn?.ListSignInMethods() ?? [];
        IReadOnlyList<ProviderAccountDto> accounts = signIn is null
            ? []
            : await signIn.ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteBoolean("canSave", canSave);
            writer.WriteBoolean("canManage", catalog is not null);
            writer.WriteStartArray("providers");
            foreach ((string key, List<(string Name, string Source)> secrets) in providers)
            {
                writer.WriteStartObject();
                writer.WriteString("key", key);
                writer.WriteStartArray("backends");
                foreach (ProviderBackendSummary backend in descriptors
                             .FirstOrDefault(value => StringComparer.Ordinal.Equals(value.Key, key))?.Backends ?? [])
                {
                    writer.WriteStartObject();
                    writer.WriteString("key", backend.Key);
                    writer.WriteBoolean("isDefault", backend.IsDefault);
                    writer.WriteStartArray("families");
                    foreach (ProviderClientFamily family in backend.Families) writer.WriteStringValue(family.ToString());
                    writer.WriteEndArray();
                    writer.WriteStartArray("authentication");
                    foreach (ProviderBackendAuthentication authentication in backend.Authentication)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("kind", authentication.Kind switch
                        {
                            ProviderAuthenticationKind.ApiKey => "apiKey",
                            ProviderAuthenticationKind.OAuth => "oauth",
                            ProviderAuthenticationKind.ExternalIdentity => "externalIdentity",
                            _ => "anonymous",
                        });
                        writer.WriteBoolean("isDefault", authentication.IsDefault);
                        WriteNullableString(writer, "secretName", authentication.DefaultSecretKey);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("secrets");
                foreach ((string name, string source) in secrets)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", name);
                    writer.WriteString("source", source);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("signIn");
                foreach (ProviderSignInMethodDto method in methods.Where(value => StringComparer.Ordinal.Equals(value.ProviderKey, key)))
                {
                    writer.WriteStartObject();
                    writer.WriteString("backendKey", method.BackendKey);
                    writer.WriteStartArray("flows");
                    foreach (string flow in method.Flows)
                        writer.WriteStringValue(flow switch
                        {
                            nameof(ProviderAuthorizationFlow.AuthorizationCodePkce) => "browser",
                            nameof(ProviderAuthorizationFlow.DeviceAuthorization) => "device",
                            _ => flow,
                        });
                    writer.WriteEndArray();
                    writer.WriteBoolean("revokesOnSignOut", method.SupportsRevocation);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("accounts");
            foreach (ProviderAccountDto account in accounts)
            {
                writer.WriteStartObject();
                writer.WriteString("accountId", account.AccountId);
                writer.WriteString("backendKey", account.BackendKey);
                WriteNullableString(writer, "expiresAt", account.ExpiresAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                writer.WriteString("providerKey", account.ProviderKey);
                writer.WriteString("status", account.Status);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("connections");
            foreach ((string id, ProviderConnectionMetadata metadata) in (catalog?.Connections ?? new Dictionary<string, ProviderConnectionMetadata>())
                         .OrderBy(static item => item.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("connectionId", id);
                writer.WriteString("createdAt", metadata.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                WriteNullableString(writer, "displayName", metadata.DisplayName);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("defaults");
            foreach ((string target, ProviderAuthentication authentication) in (catalog?.Defaults ?? new Dictionary<string, ProviderAuthentication>())
                         .OrderBy(static item => item.Key, StringComparer.Ordinal))
            {
                int separator = target.IndexOf('/');
                if (separator <= 0) continue;
                string providerKey = target[..separator], backendKey = target[(separator + 1)..];
                if (ProviderConnectionIds.For(providerKey, backendKey, authentication) is not { } connectionId) continue;
                writer.WriteStartObject();
                writer.WriteString("backendKey", backendKey);
                writer.WriteString("connectionId", connectionId);
                writer.WriteString("providerKey", providerKey);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static void WriteTimestamp(Utf8JsonWriter writer, string name, DateTime? value)
    {
        // Code-owned definitions have no stored timestamps.
        if (value is { } timestamp) writer.WriteString(name, timestamp);
        else writer.WriteNull(name);
    }

    private static void WritePendingRequest(Utf8JsonWriter writer, AgentEvent request)
    {
        writer.WriteStartObject();
        writer.WriteString("eventType", request.GetType().Name);
        switch (request)
        {
            case PermissionRequestEvent permission:
                writer.WriteString("kind", "permission");
                writer.WriteString("requestId", permission.RequestId);
                writer.WriteString("sourceName", permission.SourceName);
                writer.WriteString("functionName", permission.FunctionName ?? "");
                writer.WriteString("action", permission.Action ?? "");
                writer.WriteString("authority", permission.Authority ?? "");
                writer.WriteString("reason", permission.Reason ?? "");
                writer.WriteString("risk", permission.Risk?.ToString() ?? "");
                writer.WriteString("resource", permission.PermissionResource?.DisplayName ?? "");
                writer.WriteStartArray("choices");
                foreach (PermissionChoice choice in permission.Choices)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", choice.Id);
                    writer.WriteString("label", choice.Label);
                    writer.WriteString("kind", choice.Kind.ToString());
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                break;
            case UserQuestionRequestEvent question:
                writer.WriteString("kind", "question");
                writer.WriteString("requestId", question.RequestId);
                writer.WriteString("sourceName", question.SourceName);
                writer.WriteStartArray("questions");
                foreach (AgentQuestion item in question.Questions)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", item.Id);
                    writer.WriteString("text", item.Text);
                    writer.WriteString("header", item.Header ?? "");
                    writer.WriteBoolean("multiple", item.Multiple);
                    writer.WriteString("recommendedOptionId", item.RecommendedOptionId ?? "");
                    writer.WriteStartArray("options");
                    foreach (QuestionOption option in item.Options ?? [])
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", option.Id);
                        writer.WriteString("label", option.Label);
                        writer.WriteString("description", option.Description ?? "");
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                break;
            case ClientToolInvokeRequestEvent clientTool:
                writer.WriteString("kind", "clientTool");
                writer.WriteString("requestId", clientTool.RequestId);
                writer.WriteString("sourceName", clientTool.SourceName);
                writer.WriteString("toolName", clientTool.ToolName);
                writer.WriteString("callId", clientTool.CallId);
                writer.WriteString("description", clientTool.Description ?? "");
                writer.WriteString("argumentsJson", SerializeArguments(clientTool.Arguments));
                break;
            default:
                writer.WriteString("kind", "request");
                writer.WriteString("requestId", request is IAgentRequestEvent pending ? pending.RequestId : "");
                writer.WriteString("sourceName", "");
                break;
        }
        writer.WriteEndObject();
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> SessionAsync(
        string applicationId, string sessionId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentSessionService>() is not { } sessions) return null;
        SessionDto? value = await sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (value is null) return null;
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteString("id", value.Id);
            WriteTimestamp(writer, "createdAt", value.CreatedAt);
            writer.WriteString("lastActivity", value.LastActivity);
            writer.WriteString("resourceToken", StudioResourceRouteToken.Encode(new StudioAgentSessionResource(applicationId, value.Id)));
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> ThreadsAsync(
        string applicationId, string sessionId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadService>() is not { } threads) return null;
        AgentServiceResult<IReadOnlyList<ThreadDto>> result = await threads.ListThreadsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (result.Status != AgentServiceStatus.Success || result.Value is null) return null;
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteStartArray("items");
            foreach (ThreadDto value in result.Value.OrderByDescending(static item => item.LastActivity).ThenBy(static item => item.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                WriteThread(writer, applicationId, value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> ThreadAsync(
        string applicationId, string sessionId, string threadId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadService>() is not { } threads) return null;
        AgentServiceResult<ThreadDto> result = await threads.GetThreadAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false);
        if (result.Status != AgentServiceStatus.Success || result.Value is null) return null;
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            WriteThread(writer, applicationId, result.Value);
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> ExecutionsAsync(
        string applicationId, string sessionId, string threadId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadExecutionService>() is not { } executions) return null;
        // A thread is not bound to an agent: list the executions of every agent that ran on it.
        var listed = new List<ThreadExecutionDto>();
        foreach (string agentId in (await ExecutionStartsAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false))
                     .Select(static started => started.AgentId).Distinct(StringComparer.Ordinal))
        {
            AgentServiceResult<IReadOnlyList<ThreadExecutionDto>> result =
                await executions.ListExecutionsAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false);
            if (result.Status == AgentServiceStatus.Success && result.Value is not null) listed.AddRange(result.Value);
        }
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteStartArray("items");
            foreach (ThreadExecutionDto value in listed.OrderByDescending(static item => item.StartedAt).ThenBy(static item => item.ThreadExecutionId, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                WriteExecution(writer, applicationId, sessionId, threadId, value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> ExecutionAsync(
        string applicationId, string sessionId, string threadId, string executionId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadExecutionService>() is not { } executions) return null;
        if ((await ExecutionStartsAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(started => started.ThreadExecutionId == executionId)?.AgentId is not { } agentId) return null;
        AgentServiceResult<ThreadExecutionDto> result =
            await executions.GetExecutionAsync(sessionId, threadId, executionId, cancellationToken).ConfigureAwait(false);
        if (result.Status != AgentServiceStatus.Success || result.Value is null) return null;
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            WriteExecution(writer, applicationId, sessionId, threadId, result.Value);
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> ObservabilityAsync(
        string applicationId, CancellationToken cancellationToken)
    {
        IAgentDefinitionService? agents = services.GetService<IAgentDefinitionService>();
        IAgentSessionService? sessions = services.GetService<IAgentSessionService>();
        IAgentThreadService? threads = services.GetService<IAgentThreadService>();
        if (agents is null || sessions is null || threads is null) return null;
        IReadOnlyList<AgentDefinitionDto> agentValues = await agents.ListAgentsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SessionDto> sessionValues = await sessions.SearchSessionsAsync(null, cancellationToken).ConfigureAwait(false);
        int threadCount = 0;
        foreach (SessionDto session in sessionValues)
        {
            AgentServiceResult<IReadOnlyList<ThreadDto>> result =
                await threads.ListThreadsAsync(session.Id, cancellationToken).ConfigureAwait(false);
            if (result.Status == AgentServiceStatus.Success && result.Value is not null) threadCount += result.Value.Count;
        }
        TraceQueryResult? traceQuery = await QueryTracesAsync(cancellationToken).ConfigureAwait(false);
        IAgentStudioTelemetryStore? telemetryStore = services.GetService<IAgentStudioTelemetryStore>();
        TraceProjection[] traces = MergeTelemetryTraces(
            traceQuery?.Traces ?? [], telemetryStore);
        double[] durations = traces.Select(static trace => trace.DurationMilliseconds)
            .Where(static value => value >= 0)
            .Order()
            .ToArray();
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteString("capability", "durable-event-projection");
            writer.WriteNumber("agents", agentValues.Count);
            writer.WriteNumber("sessions", sessionValues.Count);
            writer.WriteNumber("threads", threadCount);
            writer.WriteNumber("traces", traces.Length);
            writer.WriteNumber("failedTraces", traces.Count(static trace => trace.State == "failed"));
            writer.WriteNumber("runningTraces", traces.Count(static trace => trace.State == "running"));
            writer.WriteNumber("events", traces.Sum(static trace => trace.SpanEventCount));
            writer.WriteNumber("inputTokens", traces.Sum(static trace => trace.InputTokens ?? 0));
            writer.WriteNumber("outputTokens", traces.Sum(static trace => trace.OutputTokens ?? 0));
            writer.WriteNumber("totalTokens", traces.Sum(static trace => trace.TotalTokens ?? 0));
            WriteNullableNumber(writer, "p50DurationMs", Percentile(durations, 0.50));
            WriteNullableNumber(writer, "p95DurationMs", Percentile(durations, 0.95));
            WriteNullableNumber(writer, "p99DurationMs", Percentile(durations, 0.99));
            writer.WriteString("traceQuery", "available");
            writer.WriteString("traceSource", traceQuery is null && telemetryStore is null
                ? "unavailable"
                : "canonical-thread-journal-and-studio-telemetry");
            writer.WriteString("metricsSource", traceQuery is null ? "unavailable" : "canonical-thread-journal");
            writer.WriteString("eventsSource", traceQuery is null ? "unavailable" : "canonical-thread-journal");
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> MetricsAsync(
        MetricsListFilter? filter, CancellationToken cancellationToken)
    {
        JournalQueryResult? journal = await QueryJournalAsync(cancellationToken).ConfigureAwait(false);
        if (journal is null) return null;
        IAgentStudioTelemetryStore? telemetryStore = services.GetService<IAgentStudioTelemetryStore>();
        TraceProjection[] traces = ApplyTraceFilter(
            MergeTelemetryTraces(journal.Traces.Traces, telemetryStore),
            filter is null
                ? null
                : new TraceListFilter(
                    filter.AgentId, filter.SessionId, filter.ThreadId, filter.State,
                    filter.After, filter.Before, 0, 200));
        var traceIds = traces.Select(static trace => trace.Id)
            .ToHashSet(StringComparer.Ordinal);
        double[] durations = traces.Select(static trace => trace.DurationMilliseconds)
            .Where(static value => value >= 0)
            .Order()
            .ToArray();
        ToolCallStartEvent[] toolCalls = journal.Events
            .Select(static item => item.Event)
            .OfType<ToolCallStartEvent>()
            .Where(value => value.TraceId is not null && traceIds.Contains(value.TraceId))
            .ToArray();
        var agentBreakdown = traces
            .GroupBy(static trace => trace.AgentId ?? "", StringComparer.Ordinal)
            .Select(group => new MetricBreakdownProjection(
                group.Key,
                group.Count(),
                group.Count(static trace => trace.State == "failed"),
                group.Average(static trace => trace.DurationMilliseconds),
                group.Sum(static trace => trace.TotalTokens ?? 0)))
            .OrderByDescending(static value => value.Count)
            .ThenBy(static value => value.Id, StringComparer.Ordinal)
            .ToArray();
        var functionBreakdown = toolCalls
            .GroupBy(static value => (
                Harness: value.ToolHarnessName ?? "",
                Function: value.Name))
            .Select(group => new FunctionMetricBreakdownProjection(
                group.Key.Harness,
                group.Key.Function,
                group.Count()))
            .OrderByDescending(static value => value.Calls)
            .ThenBy(static value => value.Harness, StringComparer.Ordinal)
            .ThenBy(static value => value.Function, StringComparer.Ordinal)
            .ToArray();
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteString("source", "canonical-thread-journal");
            writer.WriteStartArray("measures");
            WriteMeasure(writer, "traces", "Traces", traces.Length, "count");
            WriteMeasure(writer, "completed", "Completed", traces.Count(static trace => trace.State == "completed"), "count");
            WriteMeasure(writer, "failed", "Failed", traces.Count(static trace => trace.State == "failed"), "count");
            WriteMeasure(writer, "running", "Running", traces.Count(static trace => trace.State == "running"), "count");
            WriteMeasure(writer, "calls", "Function calls", toolCalls.Length, "count");
            WriteNullableMeasure(writer, "p50", "P50 latency", Percentile(durations, 0.50), "ms");
            WriteNullableMeasure(writer, "p95", "P95 latency", Percentile(durations, 0.95), "ms");
            WriteNullableMeasure(writer, "p99", "P99 latency", Percentile(durations, 0.99), "ms");
            WriteMeasure(writer, "inputTokens", "Input tokens",
                traces.Sum(static trace => trace.InputTokens ?? 0), "tokens");
            WriteMeasure(writer, "outputTokens", "Output tokens",
                traces.Sum(static trace => trace.OutputTokens ?? 0), "tokens");
            WriteMeasure(writer, "totalTokens", "Total tokens",
                traces.Sum(static trace => trace.TotalTokens ?? 0), "tokens");
            writer.WriteEndArray();
            writer.WriteStartArray("agents");
            foreach (MetricBreakdownProjection value in agentBreakdown)
            {
                writer.WriteStartObject();
                writer.WriteString("id", value.Id);
                writer.WriteNumber("traces", value.Count);
                writer.WriteNumber("failed", value.Failed);
                writer.WriteNumber("averageDurationMs", value.AverageDurationMilliseconds);
                writer.WriteNumber("totalTokens", value.TotalTokens);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("functions");
            foreach (FunctionMetricBreakdownProjection value in functionBreakdown)
            {
                writer.WriteStartObject();
                writer.WriteString("harness", value.Harness);
                writer.WriteString("function", value.Function);
                writer.WriteNumber("calls", value.Calls);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("capabilities");
            writer.WriteStartObject();
            writer.WriteBoolean("serverFiltering", true);
            writer.WriteBoolean("liveTail", false);
            writer.WriteBoolean("payloadInspection", false);
            writer.WriteBoolean("agentFilter", true);
            writer.WriteBoolean("sessionFilter", true);
            writer.WriteBoolean("threadFilter", true);
            writer.WriteBoolean("outcomeFilter", true);
            writer.WriteBoolean("timeFilter", true);
            writer.WriteString("timeRange", filter?.After is null && filter?.Before is null
                ? "all-retained-evidence"
                : "filtered-retained-evidence");
            writer.WriteBoolean("truncated", journal.Truncated);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static MetricsListFilter? ParseMetricsFilter(string query)
    {
        if (String.IsNullOrEmpty(query) || query == "?") return null;
        string[] pairs = query.TrimStart('?').Split('&', StringSplitOptions.None);
        string? agentId = null;
        string? sessionId = null;
        string? threadId = null;
        string? state = null;
        DateTimeOffset? after = null;
        DateTimeOffset? before = null;
        foreach (string pair in pairs)
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || separator == pair.Length - 1)
                throw new ArgumentException("Metrics query members must contain a name and value.", nameof(query));
            string name = Uri.UnescapeDataString(pair[..separator]);
            string value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            switch (name)
            {
                case "agentId" when agentId is null:
                    agentId = BoundedMetricsIdentity(value, name, query);
                    break;
                case "sessionId" when sessionId is null:
                    sessionId = BoundedMetricsIdentity(value, name, query);
                    break;
                case "threadId" when threadId is null:
                    threadId = BoundedMetricsIdentity(value, name, query);
                    break;
                case "state" when state is null:
                    state = value is "completed" or "failed" or "running" or "cancelled"
                        ? value
                        : throw new ArgumentException("Metrics state is not registered.", nameof(query));
                    break;
                case "after" when after is null:
                    after = MetricsUnixMilliseconds(value, name, query);
                    break;
                case "before" when before is null:
                    before = MetricsUnixMilliseconds(value, name, query);
                    break;
                default:
                    throw new ArgumentException("Metrics query contains an unknown or duplicate member.", nameof(query));
            }
        }
        if (after is not null && before is not null && after > before)
            throw new ArgumentException("Metrics time range is inverted.", nameof(query));
        return new MetricsListFilter(agentId, sessionId, threadId, state, after, before);

        static string BoundedMetricsIdentity(string value, string name, string query) =>
            value.Length is > 0 and <= 128 && value.All(static character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                ? value
                : throw new ArgumentException(
                    $"{name} is not a bounded identity.", nameof(query));

        static DateTimeOffset MetricsUnixMilliseconds(string value, string name, string query) =>
            Int64.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long parsed) &&
            parsed >= 0 && parsed <= 253_402_300_799_999
                ? DateTimeOffset.FromUnixTimeMilliseconds(parsed)
                : throw new ArgumentException(
                    $"{name} is not a valid Unix-millisecond timestamp.", nameof(query));
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> EventsAsync(
        EventListFilter? filter, CancellationToken cancellationToken)
    {
        JournalQueryResult? journal = await QueryJournalAsync(cancellationToken).ConfigureAwait(false);
        if (journal is null) return null;
        TraceEventProjection[] matching = ApplyEventFilter(journal.Events, filter);
        int offset = filter?.Offset ?? 0;
        int limit = filter?.Limit ?? 250;
        TraceEventProjection[] events = matching.Skip(offset).Take(limit).ToArray();
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteString("source", "canonical-thread-journal");
            writer.WriteNumber("count", events.Length);
            writer.WriteNumber("total", matching.Length);
            writer.WriteNumber("offset", offset);
            writer.WriteNumber("limit", limit);
            writer.WriteBoolean("hasMore", offset + events.Length < matching.Length);
            writer.WriteBoolean("truncated",
                journal.Truncated || offset + events.Length < matching.Length);
            writer.WritePropertyName("capabilities");
            writer.WriteStartObject();
            writer.WriteBoolean("liveTail", false);
            writer.WriteBoolean("payloadInspection", true);
            writer.WriteBoolean("serverFiltering", true);
            writer.WriteBoolean("offsetPagination", true);
            writer.WriteString("cursor", "retained-journal-head");
            writer.WriteEndObject();
            writer.WriteStartArray("items");
            foreach (TraceEventProjection item in events)
                WriteJournalEvent(writer, item);
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> EventPayloadAsync(
        string eventId, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        JournalQueryResult? journal = await QueryJournalAsync(cancellationToken).ConfigureAwait(false);
        TraceEventProjection? selected = journal?.Events.FirstOrDefault(value =>
            StringComparer.Ordinal.Equals(value.Event.EventId, eventId));
        if (selected is null) return null;
        IAgentStudioEventPayloadAuthority? authority =
            services.GetService<IAgentStudioEventPayloadAuthority>();
        if (authority is null ||
            !await authority.CanInspectAsync(principal, selected.Event, cancellationToken).ConfigureAwait(false))
            return Json(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("state", "denied");
                writer.WriteString("eventId", selected.Event.EventId);
                writer.WriteString("type", selected.Event.GetType().Name);
                writer.WriteString("payloadFormat", "unavailable");
                writer.WriteBoolean("redacted", true);
                writer.WriteNull("payload");
                writer.WriteEndObject();
            });

        AgentStudioPayloadOptions options =
            services.GetService<Microsoft.Extensions.Options.IOptions<AgentStudioPayloadOptions>>()?.Value
            ?? new AgentStudioPayloadOptions();
        var sanitizer = new SpanPayloadSanitizer(new SpanSanitizerOptions
        {
            EnableRedaction = true,
            MaxStringLength = Math.Clamp(options.MaximumLength, 256, 262_144)
        });
        (string? payload, string format) = ExtractEventPayload(selected.Event);
        string? sanitized = payload is null ? null : sanitizer.Sanitize(payload);
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", sanitized is null ? "unavailable" : "authorized");
            writer.WriteString("eventId", selected.Event.EventId);
            writer.WriteString("type", selected.Event.GetType().Name);
            writer.WriteString("payloadFormat", format);
            writer.WriteBoolean("redacted", true);
            WriteNullableString(writer, "payload", sanitized);
            writer.WriteEndObject();
        });
    }

    private static (string? Payload, string Format) ExtractEventPayload(AgentEvent evt) => evt switch
    {
        TextDeltaEvent value => (value.Text, "text"),
        UserMessageEvent value => (value.Text, "text"),
        UserAudioTranscriptDeltaEvent value => (value.Text, "text"),
        ToolCallArgsEvent value => (value.ArgsJson, "json"),
        ToolCallEndEvent value => (value.ArgsJson, "json"),
        ToolCallResultEvent value => (
            value.Result.Json?.GetRawText() ?? value.Result.Text ?? value.Result.ResultType,
            value.Result.Json is null ? "text" : "json"),
        PermissionRequestEvent value => (
            value.Arguments?.GetRawText() ?? value.Reason,
            value.Arguments is null ? "text" : "json"),
        PermissionResponseEvent value => (value.Feedback, "text"),
        UserQuestionRequestEvent value => (
            String.Join("\n", value.Questions.Select(static question => question.Text)),
            "text"),
        QuestionResponseEvent value => (
            String.Join("\n", value.Answers.Select(static answer =>
                answer.CustomText ?? answer.Notes ?? String.Join(",", answer.SelectedOptionIds))),
            "text"),
        ThreadMessageReplacedEvent value => (value.Replacement.Text, "text"),
        SubAgentInvocationCompletedEvent value => (value.Summary, "text"),
        _ => (null, "unavailable")
    };

    private static TraceEventProjection[] ApplyEventFilter(
        IReadOnlyList<TraceEventProjection> events, EventListFilter? filter)
    {
        if (filter is null) return events.Take(2_000).ToArray();
        IEnumerable<TraceEventProjection> values = events;
        if (filter.AgentId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(EventAgentId(value), filter.AgentId));
        if (filter.SessionId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.SessionId, filter.SessionId));
        if (filter.ThreadId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.ThreadId, filter.ThreadId));
        if (filter.TraceId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.Event.TraceId, filter.TraceId));
        if (filter.SpanId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.Event.SpanId, filter.SpanId));
        if (filter.Type is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.Event.GetType().Name, filter.Type));
        if (filter.ErrorsOnly)
            values = values.Where(value => value.Event is IErrorEvent);
        if (filter.After is not null)
            values = values.Where(value => value.Event.Timestamp >= filter.After);
        if (filter.Before is not null)
            values = values.Where(value => value.Event.Timestamp <= filter.Before);
        return values.ToArray();
    }

    private static string EventAgentId(TraceEventProjection item) =>
        item.Event switch
        {
            MessageTurnStartedEvent value => value.AgentId,
            MessageTurnFinishedEvent value => value.AgentId,
            MessageTurnErrorEvent value => value.AgentId ?? "",
            ThreadExecutionStartedEvent value => value.AgentId,
            ThreadExecutionFinishedEvent value => value.AgentId,
            _ => item.Event.Metadata?.AgentId ?? item.DefaultAgentId
        };

    private static EventListFilter? ParseEventFilter(string query)
    {
        if (String.IsNullOrEmpty(query) || query == "?") return null;
        string[] pairs = query.TrimStart('?').Split('&', StringSplitOptions.None);
        string? agentId = null;
        string? sessionId = null;
        string? threadId = null;
        string? traceId = null;
        string? spanId = null;
        string? type = null;
        bool errorsOnly = false;
        DateTimeOffset? after = null;
        DateTimeOffset? before = null;
        int? offset = null;
        int? limit = null;
        foreach (string pair in pairs)
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || separator == pair.Length - 1)
                throw new ArgumentException("Event query members must contain a name and value.", nameof(query));
            string name = Uri.UnescapeDataString(pair[..separator]);
            string value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            switch (name)
            {
                case "agentId" when agentId is null:
                    agentId = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "sessionId" when sessionId is null:
                    sessionId = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "threadId" when threadId is null:
                    threadId = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "traceId" when traceId is null:
                    traceId = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "spanId" when spanId is null:
                    spanId = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "type" when type is null:
                    type = BoundedEventQueryIdentity(value, name, query);
                    break;
                case "errors" when !errorsOnly:
                    errorsOnly = value == "true";
                    if (!errorsOnly) throw new ArgumentException("Event errors filter only accepts true.", nameof(query));
                    break;
                case "after" when after is null:
                    after = EventUnixMilliseconds(value, name, query);
                    break;
                case "before" when before is null:
                    before = EventUnixMilliseconds(value, name, query);
                    break;
                case "offset" when offset is null:
                    offset = BoundedEventInteger(value, name, 10_000, query);
                    break;
                case "limit" when limit is null:
                    limit = BoundedEventInteger(value, name, 2_000, query);
                    if (limit == 0) throw new ArgumentException("Event limit must be positive.", nameof(query));
                    break;
                default:
                    throw new ArgumentException("Event query contains an unknown or duplicate member.", nameof(query));
            }
        }
        if (after is not null && before is not null && after > before)
            throw new ArgumentException("Event time range is inverted.", nameof(query));
        return new EventListFilter(
            agentId, sessionId, threadId, traceId, spanId, type, errorsOnly,
            after, before, offset ?? 0, limit ?? 250);

        static string BoundedEventQueryIdentity(string value, string name, string query) =>
            value.Length is > 0 and <= 128 && value.All(static character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                ? value
                : throw new ArgumentException(
                    $"{name} is not a bounded identity.", nameof(query));

        static int BoundedEventInteger(string value, string name, int maximum, string query) =>
            Int32.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed) &&
            parsed >= 0 && parsed <= maximum
                ? parsed
                : throw new ArgumentException(
                    $"{name} is outside its permitted range.", nameof(query));

        static DateTimeOffset EventUnixMilliseconds(string value, string name, string query) =>
            Int64.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long parsed) &&
            parsed >= 0 && parsed <= 253_402_300_799_999
                ? DateTimeOffset.FromUnixTimeMilliseconds(parsed)
                : throw new ArgumentException(
                    $"{name} is not a valid Unix-millisecond timestamp.", nameof(query));
    }

    private async ValueTask<StudioFrameworkSurfaceResponse?> TracesAsync(
        string applicationId, string? traceId, TraceListFilter? filter,
        CancellationToken cancellationToken)
    {
        IAgentStudioTelemetryStore? telemetryStore = services.GetService<IAgentStudioTelemetryStore>();
        TraceQueryResult? journalQuery = await QueryTracesAsync(cancellationToken).ConfigureAwait(false);
        TraceProjection[] source = MergeTelemetryTraces(
            journalQuery?.Traces ?? [], telemetryStore);
        TraceProjection[] matching = traceId is null
            ? ApplyTraceFilter(source, filter)
            : source.Where(value => StringComparer.Ordinal.Equals(value.Id, traceId)).ToArray();
        if (traceId is not null && matching.Length == 0 && journalQuery is null) return null;
        if (traceId is not null && matching.Length == 0) return null;
        TraceProjection[] values = traceId is null
            ? matching.Skip(filter?.Offset ?? 0).Take(filter?.Limit ?? 100).ToArray()
            : matching;
        AgentStudioTelemetryTrace? telemetryTrace = null;
        if (traceId is not null &&
            telemetryStore?.TryGetTrace(traceId, out telemetryTrace) != true)
            telemetryTrace = null;
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", "current");
            writer.WriteString("source", "canonical-thread-journal");
            if (traceId is null)
            {
                writer.WriteNumber("total", matching.Length);
                writer.WriteNumber("count", values.Length);
                writer.WriteNumber("offset", filter?.Offset ?? 0);
                writer.WriteNumber("limit", filter?.Limit ?? 100);
                writer.WriteBoolean("hasMore", (filter?.Offset ?? 0) + values.Length < matching.Length);
                writer.WriteBoolean("truncated",
                    journalQuery?.Truncated == true ||
                    (filter?.Offset ?? 0) + values.Length < matching.Length);
                writer.WriteStartObject("capabilities");
                writer.WriteBoolean("agentFilter", true);
                writer.WriteBoolean("sessionFilter", true);
                writer.WriteBoolean("threadFilter", true);
                writer.WriteBoolean("outcomeFilter", true);
                writer.WriteBoolean("timeFilter", true);
                writer.WriteBoolean("offsetPagination", true);
                writer.WriteBoolean("keysetPagination", false);
                writer.WriteBoolean("serverFiltering", true);
                writer.WriteEndObject();
                writer.WriteStartArray("items");
            }
            foreach (TraceProjection value in values)
            {
                if (traceId is null) writer.WriteStartObject();
                WriteTrace(writer, applicationId, value, detail: traceId is not null, telemetryTrace);
                if (traceId is null) writer.WriteEndObject();
            }
            if (traceId is null) writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static TraceProjection[] MergeTelemetryTraces(
        IReadOnlyList<TraceProjection> journalTraces,
        IAgentStudioTelemetryStore? telemetryStore)
    {
        var values = new Dictionary<string, TraceProjection>(StringComparer.Ordinal);
        foreach (TraceProjection trace in journalTraces)
            values[trace.Id] = EnrichTraceWithTelemetry(trace, telemetryStore);
        if (telemetryStore is not null)
        {
            foreach (AgentStudioTelemetryTrace telemetry in telemetryStore.ListTraces(500))
            {
                if (values.ContainsKey(telemetry.TraceId)) continue;
                AgentStudioTelemetrySpan? root = telemetry.Spans
                    .FirstOrDefault(static span => span.ParentSpanId is null);
                if (root is null) continue;
                root.Attributes.TryGetValue("agent.name", out string? agentName);
                root.Attributes.TryGetValue("hpd.session_id", out string? sessionId);
                root.Attributes.TryGetValue("hpd.thread_id", out string? threadId);
                values.Add(telemetry.TraceId, new TraceProjection(
                    telemetry.TraceId,
                    String.IsNullOrWhiteSpace(agentName) ? "Agent turn" : $"{agentName} turn",
                    root.Status == "failed" ? "failed" : "completed",
                    root.StartedAt,
                    root.DurationMilliseconds,
                    root.Attributes.GetValueOrDefault("agent.id"),
                    sessionId ?? "",
                    threadId ?? "",
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    telemetry.Spans.Select(static span => new SpanProjection(
                        span.SpanId,
                        span.ParentSpanId,
                        span.Name,
                        span.Kind,
                        span.Status,
                        span.StartedAt,
                        span.DurationMilliseconds,
                        span.Attributes)).ToArray(),
                    []));
            }
        }
        return values.Values
            .OrderByDescending(static trace => trace.StartedAt)
            .ThenBy(static trace => trace.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static TraceProjection EnrichTraceWithTelemetry(
        TraceProjection trace, IAgentStudioTelemetryStore? telemetryStore)
    {
        if (telemetryStore is null ||
            !telemetryStore.TryGetTrace(trace.Id, out AgentStudioTelemetryTrace telemetry))
            return trace;
        AgentStudioTelemetrySpan? root = telemetry.Spans
            .FirstOrDefault(static span => span.ParentSpanId is null);
        return root is null
            ? trace
            : trace with
            {
                State = root.Status == "failed" ? "failed" : trace.State,
                DurationMilliseconds = root.DurationMilliseconds
            };
    }

    private static TraceProjection[] ApplyTraceFilter(
        IReadOnlyList<TraceProjection> traces, TraceListFilter? filter)
    {
        if (filter is null) return traces.ToArray();
        IEnumerable<TraceProjection> values = traces;
        if (filter.AgentId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.AgentId, filter.AgentId));
        if (filter.SessionId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.SessionId, filter.SessionId));
        if (filter.ThreadId is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.ThreadId, filter.ThreadId));
        if (filter.State is not null)
            values = values.Where(value =>
                StringComparer.Ordinal.Equals(value.State, filter.State));
        if (filter.After is not null)
            values = values.Where(value => value.StartedAt >= filter.After);
        if (filter.Before is not null)
            values = values.Where(value => value.StartedAt <= filter.Before);
        return values.ToArray();
    }

    private static TraceListFilter? ParseTraceFilter(string query)
    {
        if (String.IsNullOrEmpty(query) || query == "?") return null;
        string[] pairs = query.TrimStart('?').Split('&', StringSplitOptions.None);
        string? agentId = null;
        string? sessionId = null;
        string? threadId = null;
        string? state = null;
        DateTimeOffset? after = null;
        DateTimeOffset? before = null;
        int? offset = null;
        int? limit = null;
        foreach (string pair in pairs)
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || separator == pair.Length - 1)
                throw new ArgumentException("Trace query members must contain a name and value.", nameof(query));
            string name = Uri.UnescapeDataString(pair[..separator]);
            string value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            switch (name)
            {
                case "agentId" when agentId is null:
                    agentId = BoundedQueryIdentity(value, name, query);
                    break;
                case "sessionId" when sessionId is null:
                    sessionId = BoundedQueryIdentity(value, name, query);
                    break;
                case "threadId" when threadId is null:
                    threadId = BoundedQueryIdentity(value, name, query);
                    break;
                case "state" when state is null:
                    state = value is "completed" or "failed" or "running" or "cancelled"
                        ? value
                        : throw new ArgumentException("Trace state is not registered.", nameof(query));
                    break;
                case "after" when after is null:
                    after = UnixMilliseconds(value, name, query);
                    break;
                case "before" when before is null:
                    before = UnixMilliseconds(value, name, query);
                    break;
                case "offset" when offset is null:
                    offset = BoundedInteger(value, name, 10_000, query);
                    break;
                case "limit" when limit is null:
                    limit = BoundedInteger(value, name, 200, query);
                    if (limit == 0) throw new ArgumentException("Trace limit must be positive.", nameof(query));
                    break;
                default:
                    throw new ArgumentException("Trace query contains an unknown or duplicate member.", nameof(query));
            }
        }
        if (after is not null && before is not null && after > before)
            throw new ArgumentException("Trace time range is inverted.", nameof(query));
        return new TraceListFilter(
            agentId, sessionId, threadId, state, after, before, offset ?? 0, limit ?? 100);

        static string BoundedQueryIdentity(string value, string name, string query) =>
            value.Length is > 0 and <= 128 && value.All(static character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                ? value
                : throw new ArgumentException(
                    $"{name} is not a bounded identity.", nameof(query));

        static int BoundedInteger(string value, string name, int maximum, string query) =>
            Int32.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed) &&
            parsed >= 0 && parsed <= maximum
                ? parsed
                : throw new ArgumentException(
                    $"{name} is outside its permitted range.", nameof(query));

        static DateTimeOffset UnixMilliseconds(string value, string name, string query) =>
            Int64.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long parsed) &&
            parsed >= 0 && parsed <= 253_402_300_799_999
                ? DateTimeOffset.FromUnixTimeMilliseconds(parsed)
                : throw new ArgumentException(
                    $"{name} is not a valid Unix-millisecond timestamp.", nameof(query));
    }

    private async ValueTask<bool> TraceExistsAsync(string traceId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentStudioTelemetryStore>()
                ?.TryGetTrace(traceId, out _) == true)
            return true;
        TraceQueryResult? query = await QueryTracesAsync(cancellationToken).ConfigureAwait(false);
        return query?.Traces.Any(value => StringComparer.Ordinal.Equals(value.Id, traceId)) == true;
    }

    private async Task<TraceQueryResult?> QueryTracesAsync(CancellationToken cancellationToken)
    {
        JournalQueryResult? journal = await QueryJournalAsync(cancellationToken).ConfigureAwait(false);
        return journal?.Traces;
    }

    private async Task<JournalQueryResult?> QueryJournalAsync(CancellationToken cancellationToken)
    {
        HPDAgentHost? host = services.GetService<HPDAgentHost>();
        if (host is not { IsStarted: true }) return null;
        ISessionStore store = host.Store;
        IAgentThreadExecutionService? executionService =
            services.GetService<IAgentThreadExecutionService>();
        var projected = new Dictionary<string, List<TraceEventProjection>>(StringComparer.Ordinal);
        var allEvents = new List<TraceEventProjection>();
        var executionTimes = new Dictionary<string, ExecutionTimeProjection>(StringComparer.Ordinal);
        IReadOnlyList<string> sessionIds = await store.ListSessionIdsAsync(cancellationToken).ConfigureAwait(false);
        int threadBudget = 2_000;
        int eventBudget = 100_000;
        foreach (string sessionId in sessionIds.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await foreach (ThreadDescriptor descriptor in store.ListThreadsAsync(
                               sessionId, new ThreadListRequest(MaxCount: 500),
                               cancellationToken).ConfigureAwait(false))
            {
                if (threadBudget-- <= 0 || eventBudget <= 0) break;
                IReadOnlyList<AgentEvent> threadEvents =
                    await store.CollectThreadEventsAsync(descriptor.Key, cancellationToken).ConfigureAwait(false) ?? [];
                // Executions list every agent that ran on the thread.
                if (executionService is not null)
                {
                    AgentServiceResult<IReadOnlyList<ThreadExecutionDto>> executions =
                        await executionService!.ListExecutionsAsync(
                            descriptor.Key.SessionId,
                            descriptor.Key.ThreadId,
                            cancellationToken).ConfigureAwait(false);
                    if (executions.Status == AgentServiceStatus.Success && executions.Value is not null)
                    {
                        foreach (ThreadExecutionDto execution in executions.Value)
                        {
                            DateTimeOffset startedAt = execution.StartedAt;
                            DateTimeOffset? finishedAt = execution.FinishedAt;
                            executionTimes[execution.ThreadExecutionId] = new ExecutionTimeProjection(
                                execution.ThreadExecutionId,
                                descriptor.Key.SessionId,
                                descriptor.Key.ThreadId,
                                startedAt,
                                finishedAt);
                        }
                    }
                }
                string currentAgentId = string.Empty;
                await foreach (ThreadEventBatch batch in store.ReadThreadEventsAsync(
                                   descriptor.Key,
                                   new ThreadEventReadRequest(ThreadJournalCursor.Start),
                                   cancellationToken).ConfigureAwait(false))
                {
                    foreach (AgentEvent evt in batch.Events)
                    {
                        if (evt is ThreadExecutionStartedEvent startedBy)
                            currentAgentId = startedBy.AgentId;
                        if (evt is ThreadExecutionStartedEvent executionStarted &&
                            executionStarted.ThreadExecutionId is { Length: > 0 } startedId)
                            executionTimes[startedId] = new ExecutionTimeProjection(
                                startedId, descriptor.Key.SessionId, descriptor.Key.ThreadId,
                                executionStarted.StartedAt, null);
                        if (evt is ThreadExecutionFinishedEvent executionFinished &&
                            executionFinished.ThreadExecutionId is { Length: > 0 } finishedId)
                        {
                            DateTimeOffset startedAt = executionTimes.TryGetValue(
                                finishedId, out ExecutionTimeProjection? existing)
                                ? existing.StartedAt
                                : executionFinished.FinishedAt;
                            executionTimes[finishedId] = new ExecutionTimeProjection(
                                finishedId, descriptor.Key.SessionId, descriptor.Key.ThreadId,
                                startedAt, executionFinished.FinishedAt);
                        }
                        if (eventBudget-- <= 0) continue;
                        var projectedEvent = new TraceEventProjection(
                            evt,
                            descriptor.Key.SessionId,
                            descriptor.Key.ThreadId,
                            currentAgentId,
                            evt.ThreadSequenceNumber);
                        allEvents.Add(projectedEvent);
                        if (evt.TraceId is null) continue;
                        if (!projected.TryGetValue(evt.TraceId, out List<TraceEventProjection>? events))
                            projected.Add(evt.TraceId, events = []);
                        events.Add(projectedEvent);
                    }
                    if (eventBudget <= 0) break;
                }
            }
            if (threadBudget <= 0 || eventBudget <= 0) break;
        }

        TraceProjection[] traces = projected
            .Select(pair => ProjectTrace(pair.Key, pair.Value, executionTimes))
            .OrderByDescending(static trace => trace.StartedAt)
            .ThenBy(static trace => trace.Id, StringComparer.Ordinal)
            .Take(500)
            .ToArray();
        bool truncated = eventBudget <= 0 || threadBudget <= 0;
        return new JournalQueryResult(
            new TraceQueryResult(traces, truncated),
            allEvents.OrderByDescending(static item => item.Event.Timestamp)
                .ThenByDescending(static item => item.SequenceNumber)
                .Take(5_000)
                .ToArray(),
            truncated);
    }

    private static TraceProjection ProjectTrace(
        string traceId, List<TraceEventProjection> items,
        IReadOnlyDictionary<string, ExecutionTimeProjection> executionTimes)
    {
        TraceEventProjection[] events = items
            .OrderBy(static item => item.Event.Timestamp)
            .ThenBy(static item => item.SequenceNumber)
            .ToArray();
        TraceEventProjection? rootStart = events.FirstOrDefault(
            static item => item.Event is MessageTurnStartedEvent);
        MessageTurnFinishedEvent? finished = events
            .Select(static item => item.Event)
            .OfType<MessageTurnFinishedEvent>()
            .LastOrDefault();
        MessageTurnErrorEvent? error = events
            .Select(static item => item.Event)
            .OfType<MessageTurnErrorEvent>()
            .LastOrDefault();
        ThreadExecutionStartedEvent? executionStarted = events
            .Select(static item => item.Event)
            .OfType<ThreadExecutionStartedEvent>()
            .FirstOrDefault();
        ThreadExecutionFinishedEvent? executionFinished = events
            .Select(static item => item.Event)
            .OfType<ThreadExecutionFinishedEvent>()
            .LastOrDefault();
        DateTimeOffset startedAt = rootStart?.Event.Timestamp ?? events[0].Event.Timestamp;
        DateTimeOffset endedAt = events[^1].Event.Timestamp;
        double journalDuration = Math.Max(0, (endedAt - startedAt).TotalMilliseconds);
        double executionDuration = executionStarted is not null && executionFinished is not null
            ? Math.Max(0, (executionFinished.FinishedAt - executionStarted.StartedAt).TotalMilliseconds)
            : 0;
        string? executionId = events.Select(static item => item.Event.ThreadExecutionId)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
        ExecutionTimeProjection? scopedExecution = executionTimes.Values
            .Where(value =>
                StringComparer.Ordinal.Equals(value.SessionId, events[0].SessionId) &&
                StringComparer.Ordinal.Equals(value.ThreadId, events[0].ThreadId) &&
                value.StartedAt <= startedAt.AddSeconds(1))
            .OrderByDescending(static value => value.StartedAt)
            .FirstOrDefault();
        executionId ??= scopedExecution?.ExecutionId;
        if (executionDuration == 0 && executionId is not null &&
            executionTimes.TryGetValue(executionId, out ExecutionTimeProjection? executionTime) &&
            executionTime.FinishedAt is { } executionFinishedAt)
            executionDuration = Math.Max(0, (executionFinishedAt - executionTime.StartedAt).TotalMilliseconds);
        if (executionDuration == 0 && scopedExecution?.FinishedAt is { } scopedFinishedAt)
            executionDuration = Math.Max(0, (scopedFinishedAt - scopedExecution.StartedAt).TotalMilliseconds);
        double duration = finished is not null && finished.Duration > TimeSpan.Zero
            ? Math.Max(0, finished.Duration.TotalMilliseconds)
            : executionDuration > 0 ? executionDuration : journalDuration;
        string state = error is not null
            ? "failed"
            : finished is not null
                ? finished.TerminationReason?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true
                    ? "cancelled"
                    : "completed"
                : "running";
        string? agentId = (rootStart?.Event as MessageTurnStartedEvent)?.AgentId
            ?? events.Select(static item => item.Event.Metadata?.AgentId)
                .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))
            ?? events[0].DefaultAgentId;
        string name = (rootStart?.Event as MessageTurnStartedEvent)?.AgentName is { Length: > 0 } agentName
            ? $"{agentName} turn"
            : "Agent turn";
        UsageDetails? usage = finished?.Usage.AggregateCompatibleUsage();
        SpanProjection[] spans = ProjectSpans(events, duration);
        return new TraceProjection(
            traceId,
            name,
            state,
            startedAt,
            duration,
            agentId,
            events[0].SessionId,
            events[0].ThreadId,
            executionId,
            usage?.InputTokenCount,
            usage?.OutputTokenCount,
            usage?.TotalTokenCount,
            error?.ErrorMessage,
            events.Length,
            spans,
            events);
    }

    private static SpanProjection[] ProjectSpans(
        IReadOnlyList<TraceEventProjection> events, double traceDuration)
    {
        return events
            .Where(static item => item.Event.SpanId is { Length: > 0 })
            .GroupBy(static item => item.Event.SpanId!, StringComparer.Ordinal)
            .Select(group =>
            {
                TraceEventProjection[] spanEvents = group
                    .OrderBy(static item => item.Event.Timestamp)
                    .ThenBy(static item => item.SequenceNumber)
                    .ToArray();
                AgentEvent first = spanEvents[0].Event;
                AgentEvent defining = spanEvents
                    .Select(static item => item.Event)
                    .FirstOrDefault(static evt => evt is
                        MessageTurnStartedEvent or
                        AgentTurnStartedEvent or
                        ToolCallStartEvent)
                    ?? first;
                DateTimeOffset startedAt = spanEvents[0].Event.Timestamp;
                DateTimeOffset endedAt = spanEvents[^1].Event.Timestamp;
                double duration = first is MessageTurnStartedEvent
                    ? traceDuration
                    : Math.Max(0, (endedAt - startedAt).TotalMilliseconds);
                string status = spanEvents.Any(static item => item.Event is MessageTurnErrorEvent or IErrorEvent)
                    ? "failed"
                    : "completed";
                var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["event.count"] = spanEvents.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["session.id"] = spanEvents[0].SessionId,
                    ["thread.id"] = spanEvents[0].ThreadId
                };
                if (spanEvents[0].Event.ThreadExecutionId is { Length: > 0 } execution)
                    attributes["thread.execution.id"] = execution;
                switch (defining)
                {
                    case MessageTurnStartedEvent turn:
                        attributes["agent.id"] = turn.AgentId;
                        attributes["agent.name"] = turn.AgentName;
                        attributes["message.turn.id"] = turn.MessageTurnId;
                        break;
                    case AgentTurnStartedEvent iteration:
                        attributes["iteration"] = iteration.Iteration.ToString(
                            System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case ToolCallStartEvent tool:
                        attributes["tool.call_id"] = tool.CallId;
                        attributes["tool.name"] = tool.Name;
                        if (tool.ToolHarnessName is { Length: > 0 } harness)
                            attributes["tool.harness"] = harness;
                        break;
                    case AgentTurnFinishedEvent model:
                        attributes["provider"] = model.ProviderKey ?? "";
                        attributes["model"] = model.ModelId ?? "";
                        attributes["outcome"] = model.Outcome.ToString();
                        break;
                }
                return new SpanProjection(
                    group.Key,
                    first.ParentSpanId,
                    SpanName(defining),
                    defining is ToolCallStartEvent ? "client" : "internal",
                    status,
                    startedAt,
                    duration,
                    attributes);
            })
            .OrderBy(static span => span.StartedAt)
            .ThenBy(static span => span.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static string SpanName(AgentEvent evt) => evt switch
    {
        MessageTurnStartedEvent => "agent.turn",
        AgentTurnStartedEvent => "agent.iteration",
        ToolCallStartEvent => "agent.function",
        ThreadExecutionStartedEvent => "agent.execution",
        SubAgentInvocationStartedEvent => "agent.subagent",
        _ => evt.GetType().Name.EndsWith("Event", StringComparison.Ordinal)
            ? evt.GetType().Name[..^5]
            : evt.GetType().Name
    };

    private static void WriteTrace(
        Utf8JsonWriter writer, string applicationId, TraceProjection value, bool detail,
        AgentStudioTelemetryTrace? telemetryTrace = null)
    {
        writer.WriteString("id", value.Id);
        writer.WriteString("traceId", value.Id);
        writer.WriteString("name", value.Name);
        writer.WriteString("state", value.State);
        writer.WriteString("startedAt", value.StartedAt);
        writer.WriteNumber("durationMs", value.DurationMilliseconds);
        writer.WriteString("agentId", value.AgentId ?? "");
        writer.WriteString("sessionId", value.SessionId);
        writer.WriteString("threadId", value.ThreadId);
        writer.WriteString("executionId", value.ExecutionId ?? "");
        writer.WriteNumber("spanCount", value.Spans.Count);
        writer.WriteNumber("eventCount", value.SpanEventCount);
        WriteNullableNumber(writer, "inputTokens", value.InputTokens);
        WriteNullableNumber(writer, "outputTokens", value.OutputTokens);
        WriteNullableNumber(writer, "totalTokens", value.TotalTokens);
        WriteNullableString(writer, "error", value.Error);
        writer.WriteString("resourceToken", StudioResourceRouteToken.Encode(
            new StudioAgentTraceResource(applicationId, value.Id)));
        if (!detail) return;
        writer.WriteString("spanSource", telemetryTrace is { Spans.Count: > 0 }
            ? "otel-activity-projection"
            : "canonical-thread-journal");
        writer.WriteStartArray("spans");
        if (telemetryTrace is { Spans.Count: > 0 })
        {
            foreach (AgentStudioTelemetrySpan span in telemetryTrace.Spans)
                WriteTelemetrySpan(writer, span);
        }
        else
        {
            foreach (SpanProjection span in value.Spans)
            {
                writer.WriteStartObject();
                writer.WriteString("id", span.Id);
                WriteNullableString(writer, "parentSpanId", span.ParentSpanId);
                writer.WriteString("name", span.Name);
                writer.WriteString("kind", span.Kind);
                writer.WriteString("status", span.Status);
                writer.WriteString("startedAt", span.StartedAt);
                writer.WriteNumber("durationMs", span.DurationMilliseconds);
                writer.WritePropertyName("attributes");
                WriteStringMap(writer, span.Attributes);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
        writer.WriteStartArray("events");
        foreach (TraceEventProjection item in value.Events)
            WriteTraceEvent(writer, item);
        writer.WriteEndArray();
    }

    private static void WriteTelemetrySpan(Utf8JsonWriter writer, AgentStudioTelemetrySpan span)
    {
        writer.WriteStartObject();
        writer.WriteString("id", span.SpanId);
        WriteNullableString(writer, "parentSpanId", span.ParentSpanId);
        writer.WriteString("name", span.Name);
        writer.WriteString("kind", span.Kind);
        writer.WriteString("status", span.Status);
        writer.WriteString("startedAt", span.StartedAt);
        writer.WriteNumber("durationMs", span.DurationMilliseconds);
        writer.WriteString("source", span.SourceName);
        writer.WriteString("activityTraceId", span.ActivityTraceId);
        writer.WriteString("activitySpanId", span.ActivitySpanId);
        writer.WritePropertyName("attributes");
        WriteStringMap(writer, span.Attributes);
        writer.WriteStartArray("spanEvents");
        foreach (AgentStudioTelemetrySpanEvent spanEvent in span.Events)
        {
            writer.WriteStartObject();
            writer.WriteString("name", spanEvent.Name);
            writer.WriteString("timestamp", spanEvent.Timestamp);
            writer.WritePropertyName("attributes");
            WriteStringMap(writer, spanEvent.Attributes);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteStringMap(
        Utf8JsonWriter writer, IReadOnlyDictionary<string, string> values)
    {
        writer.WriteStartObject();
        foreach ((string key, string value) in values)
            writer.WriteString(key, value);
        writer.WriteEndObject();
    }

    private static void WriteTraceEvent(Utf8JsonWriter writer, TraceEventProjection item)
    {
        writer.WriteStartObject();
        writer.WriteString("id", item.Event.EventId);
        writer.WriteString("type", item.Event.GetType().Name);
        writer.WriteString("kind", item.Event.Kind.ToString());
        writer.WriteString("channel", item.Event.Channel.ToString());
        writer.WriteNumber("sequenceNumber", item.SequenceNumber);
        writer.WriteString("occurredAt", item.Event.Timestamp);
        writer.WriteString("threadExecutionId", item.Event.ThreadExecutionId ?? "");
        writer.WriteString("sessionId", item.SessionId);
        writer.WriteString("threadId", item.ThreadId);
        writer.WriteString("traceId", item.Event.TraceId ?? "");
        writer.WriteString("spanId", item.Event.SpanId ?? "");
        writer.WriteString("parentSpanId", item.Event.ParentSpanId ?? "");
        writer.WriteEndObject();
    }

    private static void WriteJournalEvent(
        Utf8JsonWriter writer, TraceEventProjection item)
    {
        AgentEvent evt = item.Event;
        writer.WriteStartObject();
        writer.WriteString("id", evt.EventId);
        writer.WriteString("type", evt.GetType().Name);
        writer.WriteString("kind", evt.Kind.ToString());
        writer.WriteString("channel", evt.Channel.ToString());
        writer.WriteString("occurredAt", evt.Timestamp);
        writer.WriteNumber("sequenceNumber", item.SequenceNumber);
        writer.WriteString("agentId",
            evt switch
            {
                MessageTurnStartedEvent value => value.AgentId,
                MessageTurnFinishedEvent value => value.AgentId,
                MessageTurnErrorEvent value => value.AgentId ?? "",
                ThreadExecutionStartedEvent value => value.AgentId,
                ThreadExecutionFinishedEvent value => value.AgentId,
                _ => evt.Metadata?.AgentId ?? item.DefaultAgentId
            });
        writer.WriteString("source",
            evt is IAgentRequestEvent sourceRequest
                ? sourceRequest.SourceName
                : evt.Metadata?.AgentName ?? "HPD.Agent");
        writer.WriteString("sessionId", item.SessionId);
        writer.WriteString("threadId", item.ThreadId);
        writer.WriteString("threadExecutionId", evt.ThreadExecutionId ?? "");
        writer.WriteString("traceId", evt.TraceId ?? "");
        writer.WriteString("spanId", evt.SpanId ?? "");
        writer.WriteString("parentSpanId", evt.ParentSpanId ?? "");
        writer.WriteBoolean("isError", evt is IErrorEvent);
        writer.WriteString("payloadState", "metadata-only");
        writer.WritePropertyName("attributes");
        writer.WriteStartObject();
        switch (evt)
        {
            case MessageTurnStartedEvent value:
                writer.WriteString("agent.name", value.AgentName);
                writer.WriteString("message.turn.id", value.MessageTurnId);
                break;
            case MessageTurnFinishedEvent value:
                writer.WriteString("agent.name", value.AgentName);
                writer.WriteString("message.turn.id", value.MessageTurnId);
                writer.WriteNumber("duration.ms", value.Duration.TotalMilliseconds);
                if (value.TerminationReason is { Length: > 0 } reason)
                    writer.WriteString("termination.reason", BoundDiagnostic(reason));
                break;
            case MessageTurnErrorEvent value:
                writer.WriteString("message.turn.id", value.MessageTurnId);
                writer.WriteString("error.type", value.ErrorType ?? "");
                writer.WriteString("error.message", BoundDiagnostic(value.ErrorMessage));
                break;
            case AgentTurnStartedEvent value:
                writer.WriteNumber("iteration", value.Iteration);
                break;
            case AgentTurnFinishedEvent value:
                writer.WriteNumber("iteration", value.Iteration);
                writer.WriteString("provider.attempt.id", value.ProviderAttemptId);
                writer.WriteString("provider", value.ProviderKey ?? "");
                writer.WriteString("model", value.ModelId ?? "");
                writer.WriteString("outcome", value.Outcome.ToString());
                break;
            case ToolCallStartEvent value:
                writer.WriteString("tool.name", value.Name);
                writer.WriteString("tool.call_id", value.CallId);
                if (value.ToolHarnessName is { Length: > 0 } harness)
                    writer.WriteString("tool.harness", harness);
                break;
            case ToolCallEndEvent value:
                writer.WriteString("tool.name", value.Name);
                writer.WriteString("tool.call_id", value.CallId);
                break;
            case ToolCallResultEvent value:
                writer.WriteString("tool.call_id", value.CallId);
                if (value.Name is { Length: > 0 } name) writer.WriteString("tool.name", name);
                if (value.ToolHarnessName is { Length: > 0 } resultHarness)
                    writer.WriteString("tool.harness", resultHarness);
                writer.WriteString("tool.disposition", value.Disposition.ToString());
                break;
            case ThreadExecutionStartedEvent value:
                writer.WriteString("execution.id", value.ThreadExecutionId);
                break;
            case ThreadExecutionFinishedEvent value:
                writer.WriteString("execution.id", value.ThreadExecutionId);
                writer.WriteString("execution.outcome", value.Outcome.ToString());
                if (value.Error is { } executionError)
                    writer.WriteString("error.message", BoundDiagnostic(executionError.Message));
                break;
            case IAgentRequestEvent requestEvent:
                writer.WriteString("request.id", requestEvent.RequestId);
                break;
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteMeasure(
        Utf8JsonWriter writer, string id, string label, double value, string unit)
    {
        writer.WriteStartObject();
        writer.WriteString("id", id);
        writer.WriteString("label", label);
        writer.WriteNumber("value", value);
        writer.WriteString("unit", unit);
        writer.WriteBoolean("available", true);
        writer.WriteEndObject();
    }

    private static void WriteNullableMeasure(
        Utf8JsonWriter writer, string id, string label, double? value, string unit)
    {
        writer.WriteStartObject();
        writer.WriteString("id", id);
        writer.WriteString("label", label);
        if (value is null) writer.WriteNull("value");
        else writer.WriteNumber("value", value.Value);
        writer.WriteString("unit", unit);
        writer.WriteBoolean("available", value is not null);
        writer.WriteEndObject();
    }

    private async ValueTask<bool> AgentExistsAsync(string agentId, CancellationToken cancellationToken) =>
        services.GetService<IAgentDefinitionService>() is { } agents &&
        await agents.GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false) is not null;

    private async ValueTask<bool> SessionExistsAsync(string sessionId, CancellationToken cancellationToken) =>
        services.GetService<IAgentSessionService>() is { } sessions &&
        await sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not null;

    private async ValueTask<bool> ThreadExistsAsync(string sessionId, string threadId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadService>() is not { } threads) return false;
        AgentServiceResult<ThreadDto> result =
            await threads.GetThreadAsync(sessionId, threadId, cancellationToken).ConfigureAwait(false);
        return result.Status == AgentServiceStatus.Success && result.Value is not null;
    }

    private async ValueTask<bool> ExecutionExistsAsync(StudioAgentExecutionResource execution, CancellationToken cancellationToken)
    {
        if (services.GetService<IAgentThreadService>() is not { } threads ||
            services.GetService<IAgentThreadExecutionService>() is not { } executions) return false;
        AgentServiceResult<ThreadDto> thread = await threads.GetThreadAsync(execution.SessionId, execution.ThreadId, cancellationToken).ConfigureAwait(false);
        if (thread.Status != AgentServiceStatus.Success || thread.Value is null) return false;
        string? executingAgent = (await ExecutionStartsAsync(execution.SessionId, execution.ThreadId, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(started => started.ThreadExecutionId == execution.ThreadExecutionId)?.AgentId;
        if (executingAgent is null) return false;
        AgentServiceResult<ThreadExecutionDto> value = await executions.GetExecutionAsync(
            execution.SessionId, execution.ThreadId, execution.ThreadExecutionId, cancellationToken).ConfigureAwait(false);
        return value.Status == AgentServiceStatus.Success && value.Value is not null;
    }

    /// <summary>The thread's execution starts, which record the agent each execution ran.</summary>
    private async ValueTask<IReadOnlyList<ThreadExecutionStartedEvent>> ExecutionStartsAsync(
        string sessionId, string threadId, CancellationToken cancellationToken)
    {
        if (services.GetService<HPDAgentHost>() is not { IsStarted: true } host) return [];
        IReadOnlyList<AgentEvent>? events = await host.Store.CollectThreadEventsAsync(
            new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false);
        return events?.OfType<ThreadExecutionStartedEvent>().ToList() ?? [];
    }

    private ToolHarnessDescriptorDto? ComposedHarness(string harnessId) =>
        services.GetService<HPDAgentHost>() is { IsStarted: true } &&
        services.GetService<IAgentCompositionService>() is { } composition
            ? composition.ListHarnesses().FirstOrDefault(value => StringComparer.Ordinal.Equals(value.Identity, harnessId))
            : null;

    private bool HarnessExists(string harnessId) => ComposedHarness(harnessId) is not null;

    private bool FunctionExists(StudioAIFunctionResource resource) =>
        ComposedHarness(resource.HarnessId)?.Functions.Any(value =>
            StringComparer.Ordinal.Equals(value.Name, resource.FunctionId)) == true;

    /// <summary>
    /// The models.dev models of one provider in the runtime's composition, with what each supports, its limits and
    /// its price per million tokens. <c>state</c> is <c>unmapped</c> when models.dev has no such provider and
    /// <c>unavailable</c> when the catalog can't be read (no network and no cache).
    /// </summary>
    private async ValueTask<StudioFrameworkSurfaceResponse?> ProviderModelsAsync(string providerKey, CancellationToken cancellationToken)
    {
        if (services.GetService<HPDAgentHost>() is not { IsStarted: true } ||
            services.GetService<IAgentCompositionService>() is not { } composition ||
            composition.ListProviders().FirstOrDefault(value => StringComparer.Ordinal.Equals(value.Key, providerKey)) is null ||
            services.GetService<IModelsDevCatalog>() is not { } catalog) return null;
        string? catalogProviderId = ModelsDevProviderMappings.Default.ToModelsDevProviderId(providerKey);
        ModelsDevCatalogSnapshot? snapshot = null;
        if (catalogProviderId is not null)
        {
            try { snapshot = await catalog.GetSnapshotAsync(cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException or IOException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested) { }
        }
        ModelsDevProvider? provider = null;
        if (snapshot is not null && catalogProviderId is not null) snapshot.Database.Providers.TryGetValue(catalogProviderId, out provider);
        return Json(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("state", catalogProviderId is null || (snapshot is not null && provider is null) ? "unmapped"
                : snapshot is null ? "unavailable" : "current");
            writer.WriteString("providerKey", providerKey);
            WriteNullableString(writer, "catalogProviderId", catalogProviderId);
            WriteNullableString(writer, "retrievedAt", snapshot?.RetrievedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            WriteNullableString(writer, "origin", snapshot?.Origin.ToString());
            writer.WriteStartArray("models");
            foreach ((string id, ModelsDevModel model) in (provider?.Models ?? []).OrderBy(static value => value.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", id);
                WriteNullableString(writer, "name", model.Name);
                WriteNullableString(writer, "family", model.Family);
                WriteNullableNumber(writer, "contextWindow", model.Limit?.Context);
                WriteNullableNumber(writer, "maxOutputTokens", model.Limit?.Output);
                writer.WriteBoolean("toolCalls", model.ToolCall);
                writer.WriteBoolean("reasoning", model.Reasoning);
                writer.WriteBoolean("temperature", model.Temperature);
                writer.WriteBoolean("attachments", model.Attachment);
                writer.WriteBoolean("openWeights", model.OpenWeights);
                writer.WriteStartArray("inputModalities");
                foreach (string modality in model.Modalities?.Input ?? []) writer.WriteStringValue(modality);
                writer.WriteEndArray();
                if (model.Cost is { } cost)
                {
                    writer.WriteStartObject("cost");
                    writer.WriteNumber("input", cost.Input);
                    writer.WriteNumber("output", cost.Output);
                    WriteNullableDecimal(writer, "cacheRead", cost.CacheRead);
                    writer.WriteEndObject();
                }
                else writer.WriteNull("cost");
                WriteNullableString(writer, "releaseDate", model.ReleaseDate);
                WriteNullableString(writer, "status", model.Status);
                WriteNullableString(writer, "type", model.Type);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static void WriteNullableDecimal(Utf8JsonWriter writer, string name, decimal? value)
    {
        if (value is { } number) writer.WriteNumber(name, number);
        else writer.WriteNull(name);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteNumber(name, value.Value);
    }

    private static double? Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0) return null;
        int index = Math.Clamp((int)Math.Ceiling(percentile * values.Count) - 1, 0, values.Count - 1);
        return values[index];
    }

    private static string BoundDiagnostic(string value)
    {
        string bounded = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return bounded.Length <= 240 ? bounded : bounded[..240];
    }

    private static string SerializeArguments(IReadOnlyDictionary<string, object?> arguments)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                JsonSerializer.Serialize(writer, pair.Value, HPDJsonContext.Default.Object);
            }
            writer.WriteEndObject();
            writer.Flush();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteThread(Utf8JsonWriter writer, string applicationId, ThreadDto value)
    {
        writer.WriteString("id", value.Id);
        writer.WriteString("sessionId", value.SessionId);
        writer.WriteString("name", value.Name);
        WriteTimestamp(writer, "createdAt", value.CreatedAt);
        writer.WriteString("lastActivity", value.LastActivity);
        writer.WriteNumber("messageCount", value.MessageCount);
        writer.WriteNumber("totalForks", value.TotalForks);
        if (value.ParentThread is { } parent)
        {
            writer.WriteStartObject("parentThread");
            writer.WriteString("sessionId", parent.SessionId);
            writer.WriteString("threadId", parent.ThreadId);
            writer.WriteEndObject();
        }
        writer.WriteString("resourceToken", StudioResourceRouteToken.Encode(
            new StudioAgentThreadResource(applicationId, value.SessionId, value.Id)));
    }

    private static void WriteExecution(
        Utf8JsonWriter writer, string applicationId, string sessionId, string threadId, ThreadExecutionDto value)
    {
        writer.WriteString("id", value.ThreadExecutionId);
        writer.WriteString("agentId", value.AgentId);
        writer.WriteString("state", value.Status);
        writer.WriteString("startedAt", value.StartedAt);
        if (value.FinishedAt is not null) writer.WriteString("finishedAt", value.FinishedAt.Value);
        writer.WriteString("resourceToken", StudioResourceRouteToken.Encode(
            new StudioAgentExecutionResource(applicationId, sessionId, threadId, value.ThreadExecutionId)));
    }

    private static StudioFrameworkSurfaceResponse Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
            writer.Flush();
        }
        return StudioFrameworkSurfaceResponse.Create(200, "application/json", buffer.WrittenSpan, MaximumBytes);
    }

    private static StudioFrameworkSurfaceResponse Unsupported(string code) => Json(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("state", "unsupported");
        writer.WriteString("code", code);
        writer.WriteEndObject();
    });

    private sealed record TraceQueryResult(
        IReadOnlyList<TraceProjection> Traces,
        bool Truncated);

    private sealed record TraceListFilter(
        string? AgentId,
        string? SessionId,
        string? ThreadId,
        string? State,
        DateTimeOffset? After,
        DateTimeOffset? Before,
        int Offset,
        int Limit);

    private sealed record EventListFilter(
        string? AgentId,
        string? SessionId,
        string? ThreadId,
        string? TraceId,
        string? SpanId,
        string? Type,
        bool ErrorsOnly,
        DateTimeOffset? After,
        DateTimeOffset? Before,
        int Offset,
        int Limit);

    private sealed record MetricsListFilter(
        string? AgentId,
        string? SessionId,
        string? ThreadId,
        string? State,
        DateTimeOffset? After,
        DateTimeOffset? Before);

    private sealed record JournalQueryResult(
        TraceQueryResult Traces,
        IReadOnlyList<TraceEventProjection> Events,
        bool Truncated);

    private sealed record MetricBreakdownProjection(
        string Id,
        int Count,
        int Failed,
        double AverageDurationMilliseconds,
        long TotalTokens);

    private sealed record FunctionMetricBreakdownProjection(
        string Harness,
        string Function,
        int Calls);

    private sealed record TraceEventProjection(
        AgentEvent Event,
        string SessionId,
        string ThreadId,
        string DefaultAgentId,
        long SequenceNumber);

    private sealed record ExecutionTimeProjection(
        string ExecutionId,
        string SessionId,
        string ThreadId,
        DateTimeOffset StartedAt,
        DateTimeOffset? FinishedAt);

    private sealed record TraceProjection(
        string Id,
        string Name,
        string State,
        DateTimeOffset StartedAt,
        double DurationMilliseconds,
        string? AgentId,
        string SessionId,
        string ThreadId,
        string? ExecutionId,
        long? InputTokens,
        long? OutputTokens,
        long? TotalTokens,
        string? Error,
        int SpanEventCount,
        IReadOnlyList<SpanProjection> Spans,
        IReadOnlyList<TraceEventProjection> Events);

    private sealed record SpanProjection(
        string Id,
        string? ParentSpanId,
        string Name,
        string Kind,
        string Status,
        DateTimeOffset StartedAt,
        double DurationMilliseconds,
        IReadOnlyDictionary<string, string> Attributes);
}
