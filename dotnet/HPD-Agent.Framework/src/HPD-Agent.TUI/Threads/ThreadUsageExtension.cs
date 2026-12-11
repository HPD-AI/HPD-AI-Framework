using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Threads;

/// <summary>Adds and prices token usage.</summary>
public static class ThreadUsage
{
    /// <summary>
    /// Adds two usages field by field; a field neither has stays null rather than becoming 0. Additional counts are
    /// added by key.
    /// </summary>
    /// <param name="left">The first usage, or null.</param>
    /// <param name="right">The second usage.</param>
    public static UsageDetails Add(UsageDetails? left, UsageDetails right)
    {
        ArgumentNullException.ThrowIfNull(right);
        var result = new UsageDetails
        {
            InputTokenCount = Sum(left?.InputTokenCount, right.InputTokenCount),
            OutputTokenCount = Sum(left?.OutputTokenCount, right.OutputTokenCount),
            TotalTokenCount = Sum(left?.TotalTokenCount, right.TotalTokenCount),
            CachedInputTokenCount = Sum(left?.CachedInputTokenCount, right.CachedInputTokenCount),
            ReasoningTokenCount = Sum(left?.ReasoningTokenCount, right.ReasoningTokenCount)
        };
        if (left?.AdditionalCounts is { Count: > 0 } || right.AdditionalCounts is { Count: > 0 })
        {
            var counts = new AdditionalPropertiesDictionary<long>();
            foreach (var source in new[] { left?.AdditionalCounts, right.AdditionalCounts })
            {
                if (source is null)
                    continue;
                foreach (var (key, value) in source)
                    counts[key] = counts.TryGetValue(key, out var current) ? current + value : value;
            }
            result.AdditionalCounts = counts;
        }
        return result;
    }

    /// <summary>The tokens a usage stands for: its total, else input plus output.</summary>
    /// <param name="usage">The usage.</param>
    public static long Tokens(UsageDetails usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
    }

    /// <summary>
    /// Prices usage with per-million rates the app supplies. Cached input is priced at the cache rate when there is one;
    /// reasoning tokens are taken to be counted in output, as providers report them. Null when no model had a price.
    /// </summary>
    /// <param name="models">Each model's usage.</param>
    /// <param name="price">The rates for a provider and model, or null when not known.</param>
    public static UsageCost? EstimateCost(IEnumerable<ThreadModelUsage> models, Func<string?, string?, ModelTokenPrice?> price)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(price);
        decimal usd = 0;
        var priced = 0;
        var count = 0;
        foreach (var model in models)
        {
            count++;
            if (price(model.ProviderKey, model.ModelId) is not { } rate)
                continue;
            priced++;
            var input = model.Usage.InputTokenCount ?? 0;
            var cached = Math.Min(model.Usage.CachedInputTokenCount ?? 0, input);
            var cacheRate = rate.CacheRead ?? rate.Input;
            usd += ((input - cached) * rate.Input + cached * cacheRate + (model.Usage.OutputTokenCount ?? 0) * rate.Output) / 1_000_000m;
        }
        return priced == 0 ? null : new UsageCost(usd, priced == count);
    }

    private static long? Sum(long? left, long? right) => left is null && right is null ? null : (left ?? 0) + (right ?? 0);
}

/// <summary>US dollars per million tokens.</summary>
/// <param name="Input">Input tokens.</param>
/// <param name="Output">Output tokens.</param>
/// <param name="CacheRead">Cached input tokens; null prices them as input.</param>
public sealed record ModelTokenPrice(decimal Input, decimal Output, decimal? CacheRead = null);

/// <summary>What usage cost.</summary>
/// <param name="Usd">US dollars.</param>
/// <param name="Complete">False when some model had no price, so <paramref name="Usd"/> covers only the priced ones.</param>
public sealed record UsageCost(decimal Usd, bool Complete);

/// <summary>One model's share of a turn or thread: every call made to it, added up.</summary>
/// <param name="ProviderKey">The provider.</param>
/// <param name="ModelId">The model.</param>
/// <param name="Calls">Model calls counted, retries included.</param>
/// <param name="Usage">The tokens.</param>
public sealed record ThreadModelUsage(string? ProviderKey, string? ModelId, int Calls, UsageDetails Usage);

/// <summary>A turn's last model call: its input is the whole context the model was sent last.</summary>
/// <param name="ProviderKey">The provider.</param>
/// <param name="ModelId">The model.</param>
/// <param name="Usage">The tokens.</param>
public sealed record ThreadModelCall(string? ProviderKey, string? ModelId, UsageDetails Usage);

/// <summary>How a turn ended.</summary>
public enum ThreadTurnOutcome
{
    /// <summary>It finished.</summary>
    Finished,

    /// <summary>It failed or was stopped.</summary>
    Error
}

/// <summary>What one turn used, from its finished or failed event.</summary>
/// <param name="TurnId">The turn.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Usage">The tokens, added up.</param>
/// <param name="Models">Each model's share.</param>
/// <param name="Calls">Model calls, retries included.</param>
/// <param name="LastCall">
/// The turn's last model call: the best measure of how full the context window is after the turn.
/// </param>
public sealed record ThreadTurnUsage(
    string TurnId,
    ThreadTurnOutcome Outcome,
    UsageDetails Usage,
    IReadOnlyList<ThreadModelUsage> Models,
    int Calls,
    ThreadModelCall LastCall);

/// <summary>Every turn's usage, kept by <see cref="ThreadUsageExtension"/>.</summary>
/// <param name="Turns">By turn id. A turn read again after a reload replaces itself, so totals never count it twice.</param>
/// <param name="Order">Turn ids in the order they finished.</param>
public sealed record ThreadUsageState(IReadOnlyDictionary<string, ThreadTurnUsage> Turns, IReadOnlyList<string> Order)
{
    /// <summary>No turns.</summary>
    public static ThreadUsageState Empty { get; } = new(new Dictionary<string, ThreadTurnUsage>(StringComparer.Ordinal), []);

    /// <summary>A turn's usage, if it finished.</summary>
    /// <param name="turnId">The turn.</param>
    public ThreadTurnUsage? GetTurn(string? turnId)
        => turnId is not null && Turns.TryGetValue(turnId, out var turn) ? turn : null;

    /// <summary>Every turn's usage added up, with each model's share; null before any turn finished.</summary>
    public ThreadUsageTotal? Total
    {
        get
        {
            if (Order.Count == 0)
                return null;
            UsageDetails? usage = null;
            var models = new List<ThreadModelUsage>();
            foreach (var turnId in Order)
            {
                if (!Turns.TryGetValue(turnId, out var turn))
                    continue;
                usage = ThreadUsage.Add(usage, turn.Usage);
                foreach (var model in turn.Models)
                    ThreadUsageExtension.AddModel(models, model.ProviderKey, model.ModelId, model.Usage, model.Calls);
            }
            return new ThreadUsageTotal(Order.Count, usage ?? new UsageDetails(), models);
        }
    }
}

/// <summary>Every turn's usage added up.</summary>
/// <param name="Turns">The turns counted.</param>
/// <param name="Usage">The tokens.</param>
/// <param name="Models">Each model's share.</param>
public sealed record ThreadUsageTotal(int Turns, UsageDetails Usage, IReadOnlyList<ThreadModelUsage> Models);

/// <summary>
/// Keeps what each turn used, by model, from the turn's finished or failed event. Read it with
/// <see cref="ThreadProjection.GetExtensionState{TState}(ThreadEventExtension{TState})"/>. It keeps counts only:
/// pricing (<see cref="ThreadUsage.EstimateCost"/>) and display are the app's. Subagents' turns are counted too.
/// </summary>
public sealed class ThreadUsageExtension : ThreadEventExtension<ThreadUsageState>
{
    /// <summary>The key the state is kept under.</summary>
    public const string DefaultKey = "usage";

    /// <summary>Creates the extension.</summary>
    /// <param name="key">The key the state is kept under.</param>
    public ThreadUsageExtension(string key = DefaultKey) : base(key, ThreadUsageState.Empty)
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event) => @event is MessageTurnFinishedEvent or MessageTurnErrorEvent;

    /// <inheritdoc />
    public override ThreadUsageState Reduce(ThreadUsageState state, AgentEvent @event, ThreadEventContext context)
    {
        var turn = @event switch
        {
            MessageTurnFinishedEvent finished => Read(finished.MessageTurnId, ThreadTurnOutcome.Finished, finished.Usage),
            MessageTurnErrorEvent error => Read(error.MessageTurnId, ThreadTurnOutcome.Error, error.Usage),
            _ => null
        };
        if (turn is null)
            return state;
        var turns = new Dictionary<string, ThreadTurnUsage>(state.Turns, StringComparer.Ordinal) { [turn.TurnId] = turn };
        var order = state.Turns.ContainsKey(turn.TurnId) ? state.Order : [.. state.Order, turn.TurnId];
        return new ThreadUsageState(turns, order);
    }

    internal static void AddModel(List<ThreadModelUsage> models, string? providerKey, string? modelId, UsageDetails usage, int calls)
    {
        var index = models.FindIndex(item => item.ProviderKey == providerKey && item.ModelId == modelId);
        if (index >= 0)
            models[index] = models[index] with { Usage = ThreadUsage.Add(models[index].Usage, usage), Calls = models[index].Calls + calls };
        else
            models.Add(new ThreadModelUsage(providerKey, modelId, calls, ThreadUsage.Add(null, usage)));
    }

    private static ThreadTurnUsage? Read(string? turnId, ThreadTurnOutcome outcome, MessageTurnUsageSummary? summary)
    {
        if (string.IsNullOrEmpty(turnId))
            return null;
        var models = new List<ThreadModelUsage>();
        UsageDetails? total = null;
        var calls = 0;
        ProviderUsageMeasurement? last = null;
        foreach (var operation in summary?.Operations ?? [])
        {
            if (operation.Usage is not { } usage)
                continue;
            total = ThreadUsage.Add(total, usage);
            AddModel(models, operation.ProviderKey, operation.ModelId, usage, 1);
            calls++;
            last = operation;
        }
        if (last?.Usage is not { } lastUsage || total is null)
            return null;
        return new ThreadTurnUsage(turnId, outcome, total, models, calls,
            new ThreadModelCall(last.ProviderKey, last.ModelId, ThreadUsage.Add(null, lastUsage)));
    }
}
