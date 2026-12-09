using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>
/// Saving and deleting a provider key from the Providers page: reviewed, acknowledged, limited to names a provider
/// reads, and never echoing the key.
/// </summary>
public sealed partial class AgentStudioLifecycleCommandTests
{
    private const string SaveMethod = "agent.studio.command.agent.provider.key.save";
    private const string DeleteMethod = "agent.studio.command.agent.provider.key.delete";
    private const string Key = "sk-studio-test-123";

    [Fact]
    public async Task Saving_a_key_stores_it_under_the_providers_spelling_and_never_echoes_it()
    {
        var store = new MemorySecretStore();
        (LifecycleHarness harness, AgentStudioProviderKeyCommandProducer producer) = await KeyHarnessAsync(
            store, AgentStudioExperimentContracts.SaveProviderKey);

        StudioCanonicalJson preview = await PreviewKeyAsync(harness, producer, SaveMethod,
            "agent.provider.key.save", new { displayName = (string?)null, secretName = "openai:apikey", value = Key });
        StudioCanonicalJson? executed = await producer.ExecuteAsync(harness.Invocation(SaveMethod + ".execute",
            KeyExecuteRequest(harness, preview, "agent.provider.key.save", "confirm.provider-key.save",
                "impact.provider-key.save")), CancellationToken.None);

        Assert.NotNull(executed);
        Assert.Equal(Key, store.Values["OpenAI:ApiKey"]);
        Assert.DoesNotContain(Key, Encoding.UTF8.GetString(preview.ToArray()));
        Assert.DoesNotContain(Key, Encoding.UTF8.GetString(executed.ToArray()));
        StudioL41JsonValidator.Require(executed, harness.Runtime.Endpoints
            .Single(value => value.EndpointId == SaveMethod + ".execute").ResultNodeId, harness.Runtime.Types);
    }

    [Fact]
    public async Task Saving_refuses_a_name_no_provider_reads()
    {
        var store = new MemorySecretStore();
        (LifecycleHarness harness, AgentStudioProviderKeyCommandProducer producer) = await KeyHarnessAsync(
            store, AgentStudioExperimentContracts.SaveProviderKey);

        StudioCanonicalJson? preview = await producer.PreviewAsync(harness.Invocation(SaveMethod + ".preview",
            KeyPreviewRequest(harness, "agent.provider.key.save", new { displayName = (string?)null, secretName = "Other:Secret", value = Key })),
            CancellationToken.None);

        Assert.Null(preview);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task Saving_with_the_wrong_acknowledgement_fails_before_influence()
    {
        var store = new MemorySecretStore();
        (LifecycleHarness harness, AgentStudioProviderKeyCommandProducer producer) = await KeyHarnessAsync(
            store, AgentStudioExperimentContracts.SaveProviderKey);
        StudioCanonicalJson preview = await PreviewKeyAsync(harness, producer, SaveMethod,
            "agent.provider.key.save", new { displayName = (string?)null, secretName = "OpenAI:ApiKey", value = Key });

        await Assert.ThrowsAsync<StudioCommandFailedBeforeInfluenceException>(async () =>
            await producer.ExecuteAsync(harness.Invocation(SaveMethod + ".execute",
                KeyExecuteRequest(harness, preview, "agent.provider.key.save", "confirm.provider-key.delete",
                    "impact.provider-key.save")), CancellationToken.None));

        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task Deleting_removes_a_saved_key_and_refuses_one_that_is_not_saved()
    {
        var store = new MemorySecretStore();
        store.Values["OpenAI:ApiKey"] = Key;
        (LifecycleHarness harness, AgentStudioProviderKeyCommandProducer producer) = await KeyHarnessAsync(
            store, AgentStudioExperimentContracts.DeleteProviderKey);

        Assert.Null(await producer.PreviewAsync(harness.Invocation(DeleteMethod + ".preview",
            KeyPreviewRequest(harness, "agent.provider.key.delete", new { secretName = "Anthropic:ApiKey" })),
            CancellationToken.None));

        StudioCanonicalJson preview = await PreviewKeyAsync(harness, producer, DeleteMethod,
            "agent.provider.key.delete", new { secretName = "openai:apikey" });
        Assert.NotNull(await producer.ExecuteAsync(harness.Invocation(DeleteMethod + ".execute",
            KeyExecuteRequest(harness, preview, "agent.provider.key.delete", "confirm.provider-key.delete",
                "impact.provider-key.delete")), CancellationToken.None));

        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task Provider_credentials_report_each_secrets_source_and_never_its_value()
    {
        var store = new MemorySecretStore();
        store.Values["OpenAI:ApiKey"] = Key;
        AgentRuntime runtime = await new AgentRuntimeBuilder()
            .AddSecretResolver(store)
            .AddAgent("assistant", new AgentConfig { Name = "assistant" })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        var services = new ServiceCollection();
        services.AddSingleton(host);
        services.AddSingleton<ISecretStore>(store);
        services.AddSingleton<IAgentCompositionService>(new KeyedComposition(new AgentCompositionService(host)));
        await using ServiceProvider provider = services.BuildServiceProvider();

        StudioFrameworkSurfaceResponse response = Assert.IsType<StudioFrameworkSurfaceResponse>(
            await new DefaultAgentStudioInspectionAuthority(provider).ObserveAsync(
                "provider.credentials.list", "provider-credentials", "", ApplicationId,
                new ClaimsPrincipal(new ClaimsIdentity()), CancellationToken.None));

        string json = Encoding.UTF8.GetString(response.GetBody());
        Assert.DoesNotContain(Key, json);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("canSave").GetBoolean());
        JsonElement secrets = document.RootElement.GetProperty("providers")[0].GetProperty("secrets");
        Assert.Equal(["Missing:Secret", "OpenAI:ApiKey"],
            secrets.EnumerateArray().Select(static value => value.GetProperty("name").GetString()));
        Assert.Equal(["missing", "saved"],
            secrets.EnumerateArray().Select(static value => value.GetProperty("source").GetString()));
    }

    private static async Task<(LifecycleHarness, AgentStudioProviderKeyCommandProducer)> KeyHarnessAsync(
        MemorySecretStore store, string commandId)
    {
        AgentRuntime runtime = await new AgentRuntimeBuilder()
            .AddAgent("assistant", new AgentConfig { Name = "assistant" })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        LifecycleHarness harness = Harness(configure: services =>
        {
            services.AddSingleton(host);
            services.AddSingleton<ISecretStore>(store);
            services.AddSingleton<IAgentCompositionService>(new KeyedComposition(new AgentCompositionService(host)));
        });
        return (harness, new AgentStudioProviderKeyCommandProducer(harness.Services, commandId));
    }

    private static async Task<StudioCanonicalJson> PreviewKeyAsync(LifecycleHarness harness,
        AgentStudioProviderKeyCommandProducer producer, string method, string commandId, object input)
    {
        StudioCanonicalJson preview = Assert.IsType<StudioCanonicalJson>(await producer.PreviewAsync(
            harness.Invocation(method + ".preview", KeyPreviewRequest(harness, commandId, input)),
            CancellationToken.None));
        StudioL41JsonValidator.Require(preview, harness.Runtime.Endpoints
            .Single(value => value.EndpointId == method + ".preview").ResultNodeId, harness.Runtime.Types);
        return preview;
    }

    private static object ApplicationTarget() => new
    {
        applicationId = ApplicationId,
        authorityChecksum = Hex(new StudioApplicationResource(ApplicationId).AuthorityChecksum),
        kind = "application",
    };

    private static StudioCanonicalJson KeyPreviewRequest(LifecycleHarness harness, string commandId, object input) =>
        Json(new
        {
            commandId,
            input,
            pageId = "provider.catalog",
            responseAuthorityChecksum = Hex(harness.Authority.Checksum),
            target = ApplicationTarget(),
        });

    private static StudioCanonicalJson KeyExecuteRequest(LifecycleHarness harness, StudioCanonicalJson preview,
        string commandId, string purposeId, string impactId)
    {
        using JsonDocument document = JsonDocument.Parse(preview.ToArray());
        return Json(new
        {
            acknowledgements = new[]
            {
                new { purposeId, impactId, previewChecksum = PreviewChecksum(preview) },
            },
            commandId,
            // The shell sends fresh authentication only for destructive commands.
            freshAuthentication = commandId == "agent.provider.key.delete" ? "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" : null,
            pageId = "provider.catalog",
            preview = document.RootElement.Clone(),
            requestIdentity = "provider-key-1",
            responseAuthorityChecksum = Hex(harness.Authority.Checksum),
            target = ApplicationTarget(),
        });
    }

    /// <summary>The real composition service with one provider reading two secrets.</summary>
    private sealed class KeyedComposition(IAgentCompositionService inner) : IAgentCompositionService
    {
        public IReadOnlyList<ProviderDescriptorDto> ListProviders() =>
            [new("openai", "OpenAI", [], ["Chat"], null, ["OpenAI:ApiKey", "Missing:Secret"], [])];
        public IReadOnlyList<ToolHarnessDescriptorDto> ListHarnesses() => inner.ListHarnesses();
        public IReadOnlyList<MiddlewareDescriptorDto> ListMiddleware() => inner.ListMiddleware();
        public EventCatalogDto GetEvents() => inner.GetEvents();
        public InputCatalogDto GetInputs() => inner.GetInputs();
        public ValueTask<string?> GetSecretSourceAsync(string secretName, CancellationToken cancellationToken = default) =>
            inner.GetSecretSourceAsync(secretName, cancellationToken);
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ValueTask<ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ResolvedSecret?>(Values.TryGetValue(key, out string? value)
                ? new ResolvedSecret { Value = value, Source = "secret-store:" + key }
                : null);

        public ValueTask SaveAsync(string key, ReadOnlyMemory<char> value, CancellationToken cancellationToken = default)
        {
            Values.Remove(key);
            Values[key] = new string(value.Span);
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Values.Remove(key));

        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>>([.. Values.Keys]);
    }
}
