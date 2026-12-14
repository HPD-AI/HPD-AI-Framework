using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Agent.Providers.GoogleAI;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// What a live run needs, read from the environment when it runs (never from a file, never written out): the evaluation is
/// switched on by <c>HPD_TOOLGRAPH_EVAL_LIVE=1</c>, the model is <c>HPD_TOOLGRAPH_EVAL_MODEL</c>, the key is <c>GOOGLE_API_KEY</c>
/// the output directory is <c>HPD_TOOLGRAPH_EVAL_OUT</c> (default: the current directory) and the pace is <c>HPD_TOOLGRAPH_EVAL_MAX_RPM</c>
/// (requests per minute to the model, default 25).
/// </summary>
internal sealed record LiveEvalSettings(string Model, string ApiKey, string OutputDirectory, int MaxRequestsPerMinute = EvalRequestPacer.DefaultMaxPerMinute)
{
    public const string LiveVariable = "HPD_TOOLGRAPH_EVAL_LIVE";
    public const string ModelVariable = "HPD_TOOLGRAPH_EVAL_MODEL";
    public const string KeyVariable = "GOOGLE_API_KEY";
    public const string OutputVariable = "HPD_TOOLGRAPH_EVAL_OUT";

    /// <summary>The settings, or null with the reason the live run is skipped (it names the variables, never a value).</summary>
    public static LiveEvalSettings? TryRead(Func<string, string?> environment, out string? skipReason)
    {
        var missing = new List<string>();
        if (environment(LiveVariable) != "1")
            missing.Add(LiveVariable + "=1");
        if (string.IsNullOrWhiteSpace(environment(ModelVariable)))
            missing.Add(ModelVariable);
        if (string.IsNullOrWhiteSpace(environment(KeyVariable)))
            missing.Add(KeyVariable);
        if (missing.Count != 0)
        {
            skipReason = "Live ToolGraph evaluation needs " + string.Join(", ", missing) + " (see ToolGraphEval/README.md).";
            return null;
        }
        skipReason = null;
        var directory = environment(OutputVariable);
        return new LiveEvalSettings(environment(ModelVariable)!.Trim(), environment(KeyVariable)!.Trim(), string.IsNullOrWhiteSpace(directory) ? Directory.GetCurrentDirectory() : directory, EvalRequestPacer.ReadMaxPerMinute(environment));
    }
}

/// <summary>The files of a run: the model is in the name, so two models never overwrite each other.</summary>
internal static class EvalFiles
{
    public static string Report(string model) => $"toolgraph-eval-{Safe(model)}.md";

    public static string Recording(string model) => $"toolgraph-eval-recorded-{Safe(model)}.json";

    private static string Safe(string model) => new([.. model.Select(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-')]);
}

/// <summary>The live run: every task under every configuration (both graph schemas and the no-graph baseline), once, against one model, and the files it writes.</summary>
internal static class EvalLive
{
    /// <summary>Creates the client of the model under test (the key is passed in, not stored).</summary>
    internal delegate ValueTask<IChatClient> CreateClient(string model, string apiKey, CancellationToken cancellationToken);

    /// <param name="createClient">The real Google AI provider path in a live run (<see cref="GoogleAiClient"/>); a fake in the harness's tests.</param>
    /// <param name="guard">Retry policy and secrets; the API key is added to the secrets here.</param>
    public static async Task<IReadOnlyList<EvalTaskResult>> RunAsync(
        LiveEvalSettings settings, CreateClient createClient, EvalGuardOptions? guard = null,
        IReadOnlyList<EvalTask>? tasks = null, CancellationToken cancellationToken = default)
    {
        var options = (guard ?? new EvalGuardOptions()) with { Secrets = [settings.ApiKey, .. guard?.Secrets ?? []] };
        // One pacer for the whole run: every request of every task and retry to this model counts against the same minute.
        options = options with { Pacer = options.Pacer ?? new EvalRequestPacer(settings.MaxRequestsPerMinute, options.Clock, options.Delay) };
        var client = await createClient(settings.Model, settings.ApiKey, cancellationToken).ConfigureAwait(false);
        try
        {
            var results = await ToolGraphEvalRunner.RunAsync(
                tasks ?? EvalTasks.All, EvalConfig.All,
                (_, _) => new ProviderGuardChatClient(client, options),
                cancellationToken, new EvalRunOptions(settings.Model)).ConfigureAwait(false);
            await WriteAsync(settings, results, cancellationToken).ConfigureAwait(false);
            return results;
        }
        finally
        {
            if (client is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else
                client.Dispose();
        }
    }

    /// <summary>Writes the report and the recorded turns (which replay offline). No key, header or credential is ever written.</summary>
    public static async Task WriteAsync(LiveEvalSettings settings, IReadOnlyList<EvalTaskResult> results, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> secrets = [settings.ApiKey];
        Directory.CreateDirectory(settings.OutputDirectory);
        await File.WriteAllTextAsync(Path.Combine(settings.OutputDirectory, EvalFiles.Report(settings.Model)), EvalReport.ToMarkdown(results, secrets), cancellationToken).ConfigureAwait(false);
        var recording = JsonSerializer.Serialize(results.Select(static r => new
        {
            r.TaskId, r.Config, r.Model, Status = r.Status.ToString(), r.Turns
        }), new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(settings.OutputDirectory, EvalFiles.Recording(settings.Model)), EvalRedaction.Scrub(recording, secrets), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The chat client of HPD's own <c>google-ai</c> provider, built the way an agent's provider configuration builds it.</summary>
internal static class GoogleAiClient
{
    public static async ValueTask<IChatClient> CreateAsync(string model, string apiKey, CancellationToken cancellationToken = default)
    {
        // WithGoogleAI loads the provider assembly, whose module initializer registers its manifest with the composition host. The key
        // is offered to the provider as the secret the provider reads (google-ai:ApiKey) and goes nowhere else.
        var agent = new AgentConfig { Name = "eval-live" }.WithGoogleAI(model);
        var composition = ProviderCompositionHost.Current
            ?? throw new InvalidOperationException("The google-ai provider is not registered: the test project must reference HPD-Agent.Providers.GoogleAI.");
        var services = new CredentialServices(new ProviderAuthenticationCoordinator(new KeySecretResolver("google-ai:ApiKey", apiKey)));
        var resolver = new AgentChatClientResolver(new ProviderRegistry(composition), services);
        var lease = await resolver.ResolveAsync(new AgentChatClientResolutionRequest { AgentConfig = agent }, cancellationToken).ConfigureAwait(false);
        return new OwnedClient(lease.Client, lease, resolver);
    }

    private sealed class KeySecretResolver(string name, string value) : HPD.Agent.Secrets.ISecretResolver
    {
        public ValueTask<HPD.Agent.Secrets.ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<HPD.Agent.Secrets.ResolvedSecret?>(key == name ? new HPD.Agent.Secrets.ResolvedSecret { Value = value, Source = "environment" } : null);
    }

    private sealed class CredentialServices(IProviderCredentialSource source) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IProviderCredentialSource) ? source : null;
    }

    /// <summary>Keeps the lease and the resolver alive for as long as the client is used.</summary>
    private sealed class OwnedClient(IChatClient inner, AgentChatClientLease lease, AgentChatClientResolver resolver) : DelegatingChatClient(inner), IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            await resolver.DisposeAsync().ConfigureAwait(false);
        }
    }
}
