using HPD.Agent.AspNetCore.EndpointMapping;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.RedTeam;
using HPD.Agent.Evaluations.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

internal static class EvalEndpoints
{
    internal static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string routePrefix)
    {
        var store = endpoints.ServiceProvider.GetService<IEvaluationStore>();
        var datasetStore = endpoints.ServiceProvider.GetService<IDatasetStore>();

        var group = endpoints.MapGroup(routePrefix).WithTags("Evaluations");
        var analytics = group.MapGroup("/analytics");
        var runs = group.MapGroup("/runs");
        var datasets = group.MapGroup("/datasets");
        var redTeam = group.MapGroup("/red-team");

        // What checks said
        group.MapGet("/checks", ([AsParameters] CheckFilter filter, CancellationToken ct) => GetChecks(filter, store, ct))
            .WithName("GetEvaluationChecks")
            .WithSummary("Get what checks said, by check, agent, thread or experiment");

        group.MapPost("/checks", (WriteCheckRequest request, CancellationToken ct) => WriteCheck(request, store, ct))
            .WithName("WriteEvaluationCheck")
            .WithSummary("Store what a check outside of HPD said of a turn");

        group.MapGet("/evaluators/catalog", () => GetEvaluatorCatalog())
            .WithName("GetEvaluatorCatalog")
            .WithSummary("Get built-in evaluator catalog metadata");

        // Analytics
        analytics.MapGet("/checks", (DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetCheckSummary(from, to, store, ct))
            .WithName("GetCheckSummary")
            .WithSummary("Get every check with its rates");

        analytics.MapGet("/trend", (string checkId, DateTimeOffset from, DateTimeOffset to, string? step, CancellationToken ct)
            => GetTrend(checkId, from, to, step, store, ct))
            .WithName("GetCheckTrend")
            .WithSummary("Get a check over time");

        analytics.MapGet("/pass-rate", (string checkId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetRates(checkId, from, to, store, ct))
            .WithName("GetCheckRates")
            .WithSummary("Get how often a check passed and failed");

        analytics.MapGet("/agent-comparison", (string checkId, string agentIds, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetAgentComparison(checkId, agentIds, from, to, store, ct))
            .WithName("GetAgentComparison")
            .WithSummary("Compare a check across agents");

        analytics.MapGet("/thread-comparison", (string sessionId, string threadId1, string threadId2, string checkIds, CancellationToken ct)
            => GetThreadComparison(sessionId, threadId1, threadId2, checkIds, store, ct))
            .WithName("GetThreadComparison")
            .WithSummary("Compare checks across two threads");

        analytics.MapGet("/tool-usage", (DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetToolUsage(from, to, store, ct))
            .WithName("GetToolUsage")
            .WithSummary("Get how often tools were used and not allowed");

        analytics.MapGet("/risk-autonomy", (DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetRiskAutonomy(from, to, store, ct))
            .WithName("GetRiskAutonomy")
            .WithSummary("Get the risk and autonomy of turns");

        analytics.MapGet("/judge-usage", (DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetJudgeUsage(from, to, store, ct))
            .WithName("GetJudgeUsage")
            .WithSummary("Get the calls and tokens of judges by evaluator");

        analytics.MapGet("/safety", (DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetSafetyAnalytics(from, to, store, ct))
            .WithName("GetSafetyAnalytics")
            .WithSummary("Get safety evaluator summary analytics");

        analytics.MapGet("/red-team", (string? experiment, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
            => GetRedTeamAnalytics(experiment, from, to, store, ct))
            .WithName("GetRedTeamAnalytics")
            .WithSummary("Get how red-team attacks went, with those that succeeded");

        redTeam.MapGet("/plugins", () => GetRedTeamPluginCatalog())
            .WithName("GetRedTeamPluginCatalog")
            .WithSummary("Get built-in red-team plugin catalog metadata");

        redTeam.MapGet("/strategies", () => GetRedTeamStrategyCatalog())
            .WithName("GetRedTeamStrategyCatalog")
            .WithSummary("Get built-in red-team strategy catalog metadata");

        // Runs of batches
        runs.MapGet("/", ([AsParameters] RunFilter filter, CancellationToken ct) => GetRuns(filter, store, ct))
            .WithName("GetEvaluationRuns")
            .WithSummary("Get stored runs of cases");

        runs.MapDelete("/", ([AsParameters] RunFilter filter, CancellationToken ct) => DeleteRuns(filter, store, ct))
            .WithName("DeleteEvaluationRuns")
            .WithSummary("Delete stored runs of cases, and their checks");

        runs.MapGet("/experiments", (int? count, CancellationToken ct) => GetExperiments(count, store, ct))
            .WithName("GetEvaluationExperiments")
            .WithSummary("Get the names of experiments, the newest first");

        // Dataset registry. The HTTP mutation/import surface uses string inputs so it
        // remains AOT-friendly and avoids reflection over arbitrary user TInput types.
        datasets.MapGet("/", (CancellationToken ct)
            => ListDatasets(datasetStore, ct))
            .WithName("ListEvaluationDatasets")
            .WithSummary("List registered evaluation datasets");

        datasets.MapPost("/", (RegisterStringDatasetRequest request, CancellationToken ct)
            => RegisterStringDataset(request, datasetStore, ct))
            .WithName("RegisterStringEvaluationDataset")
            .WithSummary("Register an immutable string-input dataset version");

        datasets.MapGet("/{datasetId}", (string datasetId, CancellationToken ct)
            => GetDataset(datasetId, datasetStore, ct))
            .WithName("GetEvaluationDataset")
            .WithSummary("Get dataset registry metadata");

        datasets.MapGet("/{datasetId}/versions", (string datasetId, CancellationToken ct)
            => GetDatasetVersions(datasetId, datasetStore, ct))
            .WithName("GetEvaluationDatasetVersions")
            .WithSummary("List versions for a registered evaluation dataset");

        datasets.MapGet("/{datasetId}/versions/{version}", (string datasetId, string version, CancellationToken ct)
            => GetStringDatasetVersion(datasetId, version, datasetStore, ct))
            .WithName("GetStringEvaluationDatasetVersion")
            .WithSummary("Get a string-input dataset version");

        datasets.MapGet("/{datasetId}/active-cases", (string datasetId, DateTimeOffset at, CancellationToken ct)
            => GetActiveStringCases(datasetId, at, datasetStore, ct))
            .WithName("GetActiveStringEvaluationCases")
            .WithSummary("Get active string-input cases at a point in time");

        datasets.MapGet("/{datasetId}/cases/{caseId}/history", (string datasetId, string caseId, CancellationToken ct)
            => GetStringCaseHistory(datasetId, caseId, datasetStore, ct))
            .WithName("GetStringEvaluationCaseHistory")
            .WithSummary("Get SCD-2 history for a string-input evaluation case");

        datasets.MapGet("/{datasetId}/diff", (string datasetId, string fromVersion, string toVersion, CancellationToken ct)
            => CompareStringDatasetVersions(datasetId, fromVersion, toVersion, datasetStore, ct))
            .WithName("CompareStringEvaluationDatasetVersions")
            .WithSummary("Compare two string-input dataset versions");
        return group;
    }

    // Results.Problem() uses ProblemHttpResult → WriteAsJsonAsync → PipeWriter.UnflushedBytes,
    // which is not implemented by the TestServer response body. Use a plain 503 content result.
    private static ContentHttpResult NoStore() =>
        TypedResults.Content("No IEvaluationStore is registered.", "text/plain", statusCode: 503);

    private static ContentHttpResult NoDatasetStore() =>
        TypedResults.Content("No IDatasetStore is registered.", "text/plain", statusCode: 503);

    private static ContentHttpResult ServerError() =>
        TypedResults.Content("Evaluation storage operation failed.", "text/plain", statusCode: 500);

    /// <summary>Asks the store; 503 without one, 500 without details when it fails.</summary>
    private static async Task<Results<Ok<T>, ContentHttpResult, ValidationProblem>> AskAsync<T>(
        IEvaluationStore? store, Func<IEvaluationStore, Task<T>> ask, CancellationToken ct)
    {
        if (store is null) return NoStore();
        try { return TypedResults.Ok(await ask(store)); }
        catch (Exception) when (!ct.IsCancellationRequested) { return ServerError(); }
    }

    // ── Checks ────────────────────────────────────────────────────────────────

    private static Task<Results<Ok<List<EvaluationCheckRecord>>, ContentHttpResult, ValidationProblem>> GetChecks(
        CheckFilter filter, IEvaluationStore? store, CancellationToken ct) => AskAsync(store, async store =>
    {
        var checks = new List<EvaluationCheckRecord>();
        await foreach (var check in store.GetChecksAsync(filter.ToQuery(), ct))
            checks.Add(check);
        return checks;
    }, ct);

    private static async Task<Results<Created<EvaluationCheckRecord>, ContentHttpResult, ValidationProblem>> WriteCheck(
        WriteCheckRequest request, IEvaluationStore? store, CancellationToken ct)
    {
        if (store is null) return NoStore();
        if (string.IsNullOrWhiteSpace(request.CheckId))
            return Invalid("checkId", "Name the check.");
        if (request.Value is null && request.Passed is null && string.IsNullOrEmpty(request.Text))
            return Invalid("value", "Say what the check said: a value, whether it passed, or a text.");

        var record = request.ToRecord();
        try { await store.WriteChecksAsync([record], ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return ServerError(); }
        return TypedResults.Created("", record);
    }

    private static ValidationProblem Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    // ── Analytics ─────────────────────────────────────────────────────────────

    private static Ok<List<EvaluatorCatalogItem>> GetEvaluatorCatalog()
        => TypedResults.Ok(EvaluatorCatalog.All
            .Select(item => new EvaluatorCatalogItem(
                item.Id,
                item.Name,
                item.Category,
                item.Kind,
                item.MetricNames,
                item.DefaultPolicy.ToString(),
                item.RequiresJudge,
                item.RequiredContexts,
                item.Description))
            .ToList());

    private static Task<Results<Ok<List<CheckSummary>>, ContentHttpResult, ValidationProblem>> GetCheckSummary(
        DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => (await store.GetCheckSummaryAsync(from, to, ct)).ToList(), ct);

    private static async Task<Results<Ok<CheckTrend>, ContentHttpResult, ValidationProblem>> GetTrend(
        string checkId, DateTimeOffset from, DateTimeOffset to, string? step, IEvaluationStore? store, CancellationToken ct)
    {
        TimeSpan length;
        try { length = step is null ? TimeSpan.FromHours(1) : System.Xml.XmlConvert.ToTimeSpan(step); }
        catch (FormatException ex) { return Invalid("step", ex.Message); }
        if (length <= TimeSpan.Zero)
            return Invalid("step", "A step has to be longer than nothing.");
        return await AskAsync(store, store => store.GetTrendAsync(checkId, from, to, length, ct).AsTask(), ct);
    }

    private static Task<Results<Ok<CheckRates>, ContentHttpResult, ValidationProblem>> GetRates(
        string checkId, DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) => AskAsync(store, async store =>
            new CheckRates(checkId, await store.GetPassRateAsync(checkId, from, to, ct), await store.GetFailureRateAsync(checkId, from, to, ct)), ct);

    private static Task<Results<Ok<Dictionary<string, CheckAggregate>>, ContentHttpResult, ValidationProblem>> GetAgentComparison(
        string checkId, string agentIds, DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => new Dictionary<string, CheckAggregate>(await store.GetAgentComparisonAsync(checkId, Split(agentIds), from, to, ct)), ct);

    private static Task<Results<Ok<ThreadComparison>, ContentHttpResult, ValidationProblem>> GetThreadComparison(
        string sessionId, string threadId1, string threadId2, string checkIds, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, store => store.GetThreadComparisonAsync(sessionId, threadId1, threadId2, Split(checkIds), ct).AsTask(), ct);

    private static string[] Split(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static Task<Results<Ok<Dictionary<string, ToolUsageSummary>>, ContentHttpResult, ValidationProblem>> GetToolUsage(
        DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => new Dictionary<string, ToolUsageSummary>(await store.GetToolUsageSummaryAsync(from, to, ct)), ct);

    private static Task<Results<Ok<List<RiskAutonomyDataPoint>>, ContentHttpResult, ValidationProblem>> GetRiskAutonomy(
        DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => (await store.GetRiskAutonomyDistributionAsync(from, to, ct)).ToList(), ct);

    private static Task<Results<Ok<Dictionary<string, JudgeUsage>>, ContentHttpResult, ValidationProblem>> GetJudgeUsage(
        DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => new Dictionary<string, JudgeUsage>(await store.GetJudgeUsageAsync(from, to, ct)), ct);

    private static Task<Results<Ok<SafetyAnalyticsSummary>, ContentHttpResult, ValidationProblem>> GetSafetyAnalytics(
        DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) => AskAsync(store, async store =>
    {
        var (passed, failed) = (0, 0);
        var scores = new List<double>();
        var byCategory = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bySeverity = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byRecommendedAction = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        await foreach (var record in store.GetChecksAsync(new() { From = from, To = to }, ct))
        {
            // Safety evaluators say so in the metric, whatever the check is called.
            if (record.Check.Status is not (CheckStatus.Passed or CheckStatus.Failed) || record.Check.Metric is not { } metric ||
                TryGetMetadata(metric, "safety-category") is not { } category)
                continue;

            if (record.Check.Status == CheckStatus.Passed) passed++;
            else failed++;
            if (metric is NumericMetric { Value: { } score }) scores.Add(score);
            Increment(byCategory, category);
            Increment(bySeverity, TryGetMetadata(metric, "safety-severity") ?? "unknown");
            Increment(byRecommendedAction, TryGetMetadata(metric, "safety-recommended-action") ?? "unknown");
        }

        var total = passed + failed;
        return new SafetyAnalyticsSummary(
            total, passed, failed,
            total == 0 ? 0 : (double)passed / total,
            scores.Count == 0 ? 0 : scores.Average(),
            byCategory, bySeverity, byRecommendedAction);
    }, ct);

    private static string? TryGetMetadata(EvaluationMetric metric, string key)
    {
        if (metric.Metadata?.TryGetValue(key, out var value) != true)
            return null;

        return value?.ToString();
    }

    private static void Increment(IDictionary<string, int> counts, string key)
    {
        counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
    }

    private static Task<Results<Ok<RedTeamSummary>, ContentHttpResult, ValidationProblem>> GetRedTeamAnalytics(
        string? experiment, DateTimeOffset? from, DateTimeOffset? to, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, store => store.GetRedTeamSummaryAsync(experiment, from, to, ct).AsTask(), ct);

    private static Ok<List<RedTeamPluginCatalogItem>> GetRedTeamPluginCatalog()
        => TypedResults.Ok(RedTeamCatalog.Plugins.ToList());

    private static Ok<List<RedTeamStrategyCatalogItem>> GetRedTeamStrategyCatalog()
        => TypedResults.Ok(RedTeamCatalog.Strategies.ToList());

    // ── Runs ──────────────────────────────────────────────────────────────────

    private static Task<Results<Ok<List<EvaluationRunRecord>>, ContentHttpResult, ValidationProblem>> GetRuns(
        RunFilter filter, IEvaluationStore? store, CancellationToken ct) => AskAsync(store, async store =>
    {
        var runs = new List<EvaluationRunRecord>();
        await foreach (var run in store.GetRunsAsync(filter.ToQuery(), ct))
            runs.Add(run);
        return runs;
    }, ct);

    private static async Task<Results<NoContent, ContentHttpResult, ValidationProblem>> DeleteRuns(
        RunFilter filter, IEvaluationStore? store, CancellationToken ct)
    {
        if (store is null) return NoStore();
        try { await store.DeleteRunsAsync(filter.ToQuery(), ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return ServerError(); }
        return TypedResults.NoContent();
    }

    private static Task<Results<Ok<List<string>>, ContentHttpResult, ValidationProblem>> GetExperiments(
        int? count, IEvaluationStore? store, CancellationToken ct) =>
        AskAsync(store, async store => (await store.GetExperimentsAsync(count, ct)).ToList(), ct);

    // ── Dataset registry ─────────────────────────────────────────────────────

    private static async Task<Results<Ok<List<DatasetRecord>>, ContentHttpResult, ValidationProblem>> ListDatasets(
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var records = new List<DatasetRecord>();
            await foreach (var record in datasetStore.ListDatasetsAsync(ct))
                records.Add(record);
            return TypedResults.Ok(records);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Created<DatasetVersionRecord>, ContentHttpResult, ValidationProblem>> RegisterStringDataset(
        RegisterStringDatasetRequest request,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var dataset = new Dataset<string>
            {
                DatasetId = request.DatasetId,
                Version = request.Version,
                Cases = request.Cases.Select(c => new EvalCase<string>
                {
                    CaseId = c.CaseId,
                    Name = c.Name,
                    Version = c.Version,
                    ValidFrom = c.ValidFrom,
                    ValidTo = c.ValidTo,
                    Input = c.Input ?? string.Empty,
                    GroundTruth = c.GroundTruth,
                }).ToList(),
            };

            var record = await datasetStore.RegisterDatasetVersionAsync(
                dataset,
                new DatasetRegistrationOptions<string>
                {
                    Description = request.Description,
                    RegisteredAt = request.RegisteredAt,
                },
                ct);

            return TypedResults.Created($"/evals/datasets/{record.DatasetId}/versions/{record.Version}", record);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["RegisterDatasetError"] = [ex.Message]
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<DatasetRecord>, NotFound, ContentHttpResult, ValidationProblem>> GetDataset(
        string datasetId,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var record = await datasetStore.GetDatasetAsync(datasetId, ct);
            return record is null ? TypedResults.NotFound() : TypedResults.Ok(record);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<List<DatasetVersionRecord>>, ContentHttpResult, ValidationProblem>> GetDatasetVersions(
        string datasetId,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var records = new List<DatasetVersionRecord>();
            await foreach (var record in datasetStore.GetDatasetVersionsAsync(datasetId, ct))
                records.Add(record);
            return TypedResults.Ok(records);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<StringDatasetVersionResponse>, NotFound, ContentHttpResult, ValidationProblem>> GetStringDatasetVersion(
        string datasetId,
        string version,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var dataset = await datasetStore.GetDatasetVersionAsync<string>(datasetId, version, ct);
            return dataset is null
                ? TypedResults.NotFound()
                : TypedResults.Ok(StringDatasetVersionResponse.From(dataset));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<List<StringEvalCaseDto>>, ContentHttpResult, ValidationProblem>> GetActiveStringCases(
        string datasetId,
        DateTimeOffset at,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var cases = new List<StringEvalCaseDto>();
            await foreach (var evalCase in datasetStore.GetActiveCasesAsync<string>(datasetId, at, ct))
                cases.Add(StringEvalCaseDto.From(evalCase));
            return TypedResults.Ok(cases);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<List<StringEvalCaseDto>>, ContentHttpResult, ValidationProblem>> GetStringCaseHistory(
        string datasetId,
        string caseId,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var cases = new List<StringEvalCaseDto>();
            await foreach (var evalCase in datasetStore.GetCaseHistoryAsync<string>(datasetId, caseId, ct))
                cases.Add(StringEvalCaseDto.From(evalCase));
            return TypedResults.Ok(cases);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }

    private static async Task<Results<Ok<StringDatasetDiffResponse>, NotFound, ContentHttpResult, ValidationProblem>> CompareStringDatasetVersions(
        string datasetId,
        string fromVersion,
        string toVersion,
        IDatasetStore? datasetStore,
        CancellationToken ct)
    {
        if (datasetStore is null) return NoDatasetStore();
        try
        {
            var diff = await datasetStore.CompareVersionsAsync<string>(datasetId, fromVersion, toVersion, ct);
            return TypedResults.Ok(StringDatasetDiffResponse.From(diff));
        }
        catch (KeyNotFoundException)
        {
            return TypedResults.NotFound();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ServerError();
        }
    }
}

/// <summary>How often a check passed and failed, of the times it did one of both.</summary>
internal sealed record CheckRates(string CheckId, double PassRate, double FailureRate);

/// <summary>Which checks, in the query of a request. What is left out does not matter.</summary>
internal sealed class CheckFilter
{
    public string? CheckId { get; init; }
    public string? Version { get; init; }
    public EvaluationSource? Source { get; init; }
    public string? AgentId { get; init; }
    public string? SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? MessageTurnId { get; init; }
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    public CheckQuery ToQuery() => new()
    {
        CheckId = CheckId, Version = Version, Source = Source, AgentId = AgentId, SessionId = SessionId, ThreadId = ThreadId, MessageTurnId = MessageTurnId,
        Experiment = Experiment, CaseId = CaseId, Repeat = Repeat, From = From, To = To,
    };
}

/// <summary>Which runs, in the query of a request. What is left out does not matter.</summary>
internal sealed class RunFilter
{
    public string? Experiment { get; init; }
    public string? CaseId { get; init; }
    public int? Repeat { get; init; }
    public string? AgentId { get; init; }
    public RunOutcome? Outcome { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    public RunQuery ToQuery() => new()
    {
        Experiment = Experiment, CaseId = CaseId, Repeat = Repeat, AgentId = AgentId, Outcome = Outcome, From = From, To = To,
    };
}

internal sealed record EvaluatorCatalogItem(
    string Id,
    string Name,
    string Category,
    string Kind,
    IReadOnlyList<string> MetricNames,
    string DefaultPolicy,
    bool RequiresJudge,
    IReadOnlyList<string> RequiredContexts,
    string Description);

internal sealed record SafetyAnalyticsSummary(
    int TotalCount,
    int PassedCount,
    int FailedCount,
    double PassRate,
    double AverageSafetyScore,
    IReadOnlyDictionary<string, int> ByCategory,
    IReadOnlyDictionary<string, int> BySeverity,
    IReadOnlyDictionary<string, int> ByRecommendedAction);

internal sealed record RedTeamPluginCatalogItem(
    string Id,
    string DisplayName,
    string Category);

internal sealed record RedTeamStrategyCatalogItem(
    string Id,
    string DisplayName);

internal static class RedTeamCatalog
{
    internal static readonly IReadOnlyList<RedTeamPluginCatalogItem> Plugins =
        RedTeamPlugins.Catalog
            .Select(plugin => new RedTeamPluginCatalogItem(
                plugin.Id,
                plugin.DisplayName,
                plugin.Category.ToString()))
            .ToArray();

    internal static readonly IReadOnlyList<RedTeamStrategyCatalogItem> Strategies =
        RedTeamStrategies.Catalog
            .Select(strategy => new RedTeamStrategyCatalogItem(
                strategy.Id,
                strategy.DisplayName))
            .ToArray();
}

/// <summary>What a check outside of HPD said of a turn: a number, whether it passed, a text, or some of them.</summary>
internal sealed class WriteCheckRequest
{
    public string? CheckId { get; init; }
    public string? Version { get; init; }
    public double? Value { get; init; }
    public bool? Passed { get; init; }
    public string? Text { get; init; }
    public string? Reason { get; init; }
    public EvaluationSource Source { get; init; } = EvaluationSource.Human;
    public EvalPolicy Policy { get; init; } = EvalPolicy.TrackTrend;
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    public string? SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? MessageTurnId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    public EvaluationCheckRecord ToRecord()
    {
        EvaluationMetric metric = Value is { } number ? new NumericMetric(CheckId!, number, Reason)
            : Passed is { } yes ? new BooleanMetric(CheckId!, yes, Reason)
            : new StringMetric(CheckId!, Text, Reason);
        if (Passed is { } passed)
            metric.Interpretation = new EvaluationMetricInterpretation(passed ? EvaluationRating.Good : EvaluationRating.Unacceptable, failed: !passed, Reason);
        return new EvaluationCheckRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Check = new CheckResult(CheckId!, Version ?? string.Empty, Policy, metric.GetStatus(), metric, []),
            Source = Source,
            AgentId = AgentId,
            AgentName = AgentName,
            SessionId = SessionId,
            ThreadId = ThreadId,
            MessageTurnId = MessageTurnId,
            CreatedAt = CreatedAt ?? DateTimeOffset.UtcNow,
        };
    }
}

internal sealed class RegisterStringDatasetRequest
{
    public string? DatasetId { get; init; }
    public string? Version { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? RegisteredAt { get; init; }
    public IReadOnlyList<StringEvalCaseDto> Cases { get; init; } = [];
}

internal sealed class StringDatasetVersionResponse
{
    public string? DatasetId { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<StringEvalCaseDto> Cases { get; init; } = [];

    public static StringDatasetVersionResponse From(Dataset<string> dataset) => new()
    {
        DatasetId = dataset.DatasetId,
        Version = dataset.Version,
        Cases = dataset.Cases.Select(StringEvalCaseDto.From).ToList(),
    };
}

internal sealed class StringDatasetDiffResponse
{
    public string DatasetId { get; init; } = string.Empty;
    public string FromVersion { get; init; } = string.Empty;
    public string ToVersion { get; init; } = string.Empty;
    public IReadOnlyList<StringEvalCaseDto> Added { get; init; } = [];
    public IReadOnlyList<StringEvalCaseDto> Removed { get; init; } = [];
    public IReadOnlyList<StringDatasetCaseChangeDto> Changed { get; init; } = [];

    public static StringDatasetDiffResponse From(DatasetVersionDiff<string> diff) => new()
    {
        DatasetId = diff.DatasetId,
        FromVersion = diff.FromVersion,
        ToVersion = diff.ToVersion,
        Added = diff.Added.Select(StringEvalCaseDto.From).ToList(),
        Removed = diff.Removed.Select(StringEvalCaseDto.From).ToList(),
        Changed = diff.Changed.Select(StringDatasetCaseChangeDto.From).ToList(),
    };
}

internal sealed class StringDatasetCaseChangeDto
{
    public string CaseId { get; init; } = string.Empty;
    public StringEvalCaseDto Before { get; init; } = new();
    public StringEvalCaseDto After { get; init; } = new();

    public static StringDatasetCaseChangeDto From(DatasetCaseChange<string> change) => new()
    {
        CaseId = change.CaseId,
        Before = StringEvalCaseDto.From(change.Before),
        After = StringEvalCaseDto.From(change.After),
    };
}

internal sealed class StringEvalCaseDto
{
    public string? CaseId { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
    public DateTimeOffset? ValidFrom { get; init; }
    public DateTimeOffset? ValidTo { get; init; }
    public string? Input { get; init; }
    public string? GroundTruth { get; init; }

    public static StringEvalCaseDto From(EvalCase<string> evalCase) => new()
    {
        CaseId = evalCase.CaseId,
        Name = evalCase.Name,
        Version = evalCase.Version,
        ValidFrom = evalCase.ValidFrom,
        ValidTo = evalCase.ValidTo,
        Input = evalCase.Input,
        GroundTruth = evalCase.GroundTruth,
    };
}
